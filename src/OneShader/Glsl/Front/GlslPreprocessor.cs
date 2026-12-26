using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace OneShader.Glsl;

internal sealed record GlslPreprocessed(
    List<GlslToken> Tokens, int Version, Dictionary<string, string> Extensions, bool InvariantAll);

/// <summary>The GLSL ES preprocessor: directives, conditional inclusion and macros.</summary>
internal sealed class GlslPreprocessor
{
    private const int MaxSourceLength = 1 << 20;
    private const int MaxTokens = 1 << 20;
    private const int MaxExpansionSteps = 1 << 21;
    private const int MaxDepth = 64;

    private static readonly Dictionary<string, string> KnownExtensions = new(StringComparer.Ordinal)
    {
        ["OES_standard_derivatives"] = "GL_OES_standard_derivatives",
        ["EXT_frag_depth"] = "GL_EXT_frag_depth",
        ["EXT_shader_texture_lod"] = "GL_EXT_shader_texture_lod",
        ["WEBGL_draw_buffers"] = "GL_EXT_draw_buffers",
    };

    private sealed record Macro(List<string>? Parameters, List<GlslToken> Body);

    /// <summary>The names a token came out of, which may not expand in it again.</summary>
    private sealed record Hidden(string Name, Hidden? Next)
    {
        public int Length { get; } = 1 + (Next?.Length ?? 0);
    }

    private readonly record struct Token(GlslToken Value, Hidden? Hidden);

    private readonly record struct Condition(bool ParentActive, bool Active, bool Taken, bool SeenElse);

    private readonly GlslLog _log;
    private readonly CancellationToken _cancellationToken;
    private readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extensions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _available = new(StringComparer.Ordinal);
    private readonly Stack<Condition> _conditions = new();
    private readonly List<GlslToken> _output = [];
    private List<GlslToken> _source = [];
    private int _position;
    private int _lineOffset;
    private int _steps;
    private int _version = 100;
    private bool _invariantAll;

    private GlslPreprocessor(GlslFrontOptions options, GlslLog log, CancellationToken cancellationToken)
    {
        _log = log;
        _cancellationToken = cancellationToken;
        foreach (string name in options.Extensions)
        {
            if (KnownExtensions.TryGetValue(name.StartsWith("GL_", StringComparison.Ordinal) ? name[3..] : name, out string? glsl))
            {
                _available.Add(glsl);
            }
            else if (name == "GL_EXT_draw_buffers")
            {
                _available.Add(name);
            }
        }
    }

    private bool Active => _conditions.Count == 0 || _conditions.Peek().Active;

    public static GlslPreprocessed Run(
        string source, GlslFrontOptions options, GlslLog log, CancellationToken cancellationToken)
    {
        if (source.Length > MaxSourceLength)
        {
            throw log.Fatal(1, "", "shader source is too long");
        }

        var preprocessor = new GlslPreprocessor(options, log, cancellationToken);
        preprocessor.Process(source, options);
        return new GlslPreprocessed(
            preprocessor._output, preprocessor._version, preprocessor._extensions, preprocessor._invariantAll);
    }

    private void Process(string source, GlslFrontOptions options)
    {
        _version = FindVersion(source, options);
        _source = GlslLexer.Tokenize(source, options.WebGl2 ? 1024 : 256, _log);
        Define("GL_ES", "1");
        Define("GL_FRAGMENT_PRECISION_HIGH", "1");
        Define("__VERSION__", _version.ToString(CultureInfo.InvariantCulture));
        if (_version == 100)
        {
            foreach (string name in KnownExtensions.Values)
            {
                if (_available.Contains(name))
                {
                    Define(name, "1");
                }
            }
        }

        // The version directive has been read.
        if (_source[0].Is("#") && _source[1].Text == "version" && !_source[1].StartsLine)
        {
            _position = 1;
            ReadLine();
        }

        var pending = new Stack<Token>();
        while (true)
        {
            if (pending.Count == 0)
            {
                GlslToken next = _source[_position];
                if (next.Kind == GlslTokenKind.End)
                {
                    break;
                }

                if (next.StartsLine && next.Is("#"))
                {
                    _position++;
                    Directive(ReadLine(), next.Line + _lineOffset);
                    continue;
                }

                _position++;
                if (!Active)
                {
                    continue;
                }

                pending.Push(new Token(next with { Line = next.Line + _lineOffset }, null));
            }

            Token token = pending.Pop();
            if (token.Value.Kind != GlslTokenKind.Identifier || !TryExpand(token, pending, fromSource: true))
            {
                Emit(token.Value);
            }
        }

        if (_conditions.Count > 0)
        {
            throw _log.Fatal(_source[^1].Line + _lineOffset, "#if", "conditional block is not closed");
        }

        _output.Add(new GlslToken(GlslTokenKind.End, "", _source[^1].Line + _lineOffset, false, true));
    }

    private void Emit(GlslToken token)
    {
        if (token.Kind == GlslTokenKind.Invalid)
        {
            throw _log.Fatal(token.Line, token.Text, "invalid character");
        }

        if (_output.Count >= MaxTokens)
        {
            throw _log.Fatal(token.Line, token.Text, "shader is too long after macro expansion");
        }

        _output.Add(token);
    }

    private int FindVersion(string source, GlslFrontOptions options)
    {
        // The version decides what the directives and names mean, so it is read first.
        List<GlslToken> tokens = GlslLexer.Tokenize(source, MaxSourceLength, _log);
        int version = 100;
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (!(tokens[i].StartsLine && tokens[i].Is("#") && tokens[i + 1].Text == "version" && !tokens[i + 1].StartsLine))
            {
                continue;
            }

            int line = tokens[i].Line;
            if (i != 0)
            {
                throw _log.Fatal(line, "#version", "must come before everything else in the shader");
            }

            var rest = new List<string>();
            for (int j = i + 2; j < tokens.Count && !tokens[j].StartsLine; j++)
            {
                rest.Add(tokens[j].Text);
            }

            if (rest is ["100"])
            {
                version = 100;
            }
            else if (rest is ["300", "es"] && options.WebGl2)
            {
                version = 300;
                if (!source.AsSpan().TrimStart(" \t").StartsWith("#"))
                {
                    throw _log.Fatal(line, "#version", "must be on the first line of an ESSL 3.00 shader");
                }
            }
            else
            {
                throw _log.Fatal(line, rest.Count > 0 ? rest[0] : "#version", "unsupported shader version");
            }
        }

        return version;
    }

    private void Define(string name, string value) =>
        _macros[name] = new Macro(null, [new GlslToken(GlslTokenKind.Number, value, 0, false, false)]);

    /// <summary>The tokens up to the end of the current line.</summary>
    private List<GlslToken> ReadLine()
    {
        var line = new List<GlslToken>();
        while (!_source[_position].StartsLine)
        {
            line.Add(_source[_position++]);
        }

        return line;
    }

    private void Directive(List<GlslToken> line, int number)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (line.Count == 0)
        {
            return;
        }

        string name = line[0].Text;
        switch (name)
        {
            case "if":
            case "ifdef":
            case "ifndef":
                {
                    if (_conditions.Count >= MaxDepth)
                    {
                        throw _log.Fatal(number, "#" + name, "conditionals are nested too deeply");
                    }

                    bool parent = Active;
                    bool value = false;
                    if (parent)
                    {
                        if (name == "if")
                        {
                            value = Evaluate(line, number) != 0;
                        }
                        else if (line.Count < 2 || line[1].Kind != GlslTokenKind.Identifier)
                        {
                            _log.Error(number, "#" + name, "expected a macro name");
                        }
                        else
                        {
                            value = IsDefined(line[1].Text) == (name == "ifdef");
                        }
                    }

                    _conditions.Push(new Condition(parent, parent && value, value, false));
                    return;
                }

            case "elif":
            case "else":
                {
                    if (_conditions.Count == 0)
                    {
                        throw _log.Fatal(number, "#" + name, "no matching #if");
                    }

                    Condition top = _conditions.Pop();
                    if (top.SeenElse)
                    {
                        throw _log.Fatal(number, "#" + name, "#else was already seen");
                    }

                    bool value = top.ParentActive && !top.Taken && (name == "else" || Evaluate(line, number) != 0);
                    _conditions.Push(new Condition(top.ParentActive, value, top.Taken || value, name == "else"));
                    return;
                }

            case "endif":
                if (_conditions.Count == 0)
                {
                    throw _log.Fatal(number, "#endif", "no matching #if");
                }

                _conditions.Pop();
                return;
        }

        if (!Active)
        {
            return;
        }

        switch (name)
        {
            case "define":
                DefineDirective(line, number);
                break;
            case "undef":
                if (line.Count != 2 || line[1].Kind != GlslTokenKind.Identifier)
                {
                    _log.Error(number, "#undef", "expected one macro name");
                }
                else if (line[1].Text.StartsWith("GL_", StringComparison.Ordinal) || line[1].Text is "__LINE__" or "__FILE__" or "__VERSION__")
                {
                    _log.Error(number, line[1].Text, "a predefined macro cannot be undefined");
                }
                else
                {
                    _macros.Remove(line[1].Text);
                }

                break;
            case "error":
                _log.Error(number, "#error", JoinRest(line));
                break;
            case "pragma":
                if (line.Count == 6 && line[1].Text == "STDGL" && line[2].Text == "invariant" && line[3].Text == "(" &&
                    line[4].Text == "all" && line[5].Text == ")")
                {
                    _invariantAll = true;
                }

                break;
            case "extension":
                ExtensionDirective(line, number);
                break;
            case "line":
                {
                    List<GlslToken> expanded = Expand(line.GetRange(1, line.Count - 1), number, 0);
                    if (expanded.Count is < 1 or > 2 || !TryParseInteger(expanded[0].Text, out long value) || value is < 0 or > 100_000_000)
                    {
                        _log.Error(number, "#line", "expected a line number");
                    }
                    else
                    {
                        // The next line of the file gets the number.
                        _lineOffset = (int)value - (number - _lineOffset + 1);
                    }

                    break;
                }

            case "version":
                _log.Error(number, "#version", "must come before everything else in the shader");
                break;
            default:
                _log.Error(number, name, "unknown preprocessor directive");
                break;
        }
    }

    private static string JoinRest(List<GlslToken> line)
    {
        var parts = new List<string>();
        for (int i = 1; i < line.Count && i < 64; i++)
        {
            parts.Add(line[i].Text);
        }

        return string.Join(' ', parts);
    }

    private bool IsDefined(string name) => _macros.ContainsKey(name) || name is "__LINE__" or "__FILE__";

    private void DefineDirective(List<GlslToken> line, int number)
    {
        if (line.Count < 2 || line[1].Kind != GlslTokenKind.Identifier)
        {
            _log.Error(number, "#define", "expected a macro name");
            return;
        }

        string name = line[1].Text;
        if (name.StartsWith("GL_", StringComparison.Ordinal) || name is "__LINE__" or "__FILE__" or "__VERSION__" or "defined")
        {
            _log.Error(number, name, "this name is reserved and cannot be defined");
            return;
        }

        List<string>? parameters = null;
        int i = 2;
        if (line.Count > 2 && line[2].Is("(") && !line[2].SpaceBefore)
        {
            parameters = [];
            i = 3;
            if (i < line.Count && line[i].Is(")"))
            {
                i++;
            }
            else
            {
                while (true)
                {
                    if (i + 1 >= line.Count || line[i].Kind != GlslTokenKind.Identifier || parameters.Count >= 128 ||
                        parameters.Contains(line[i].Text) || !(line[i + 1].Is(",") || line[i + 1].Is(")")))
                    {
                        _log.Error(number, name, "bad macro parameter list");
                        return;
                    }

                    parameters.Add(line[i].Text);
                    i += 2;
                    if (line[i - 1].Is(")"))
                    {
                        break;
                    }
                }
            }
        }

        var body = line.GetRange(i, line.Count - i);
        if (body.Count > 0 && (body[0].Is("##") || body[^1].Is("##")))
        {
            _log.Error(number, "##", "cannot be at the start or end of a macro");
            return;
        }

        var macro = new Macro(parameters, body);
        if (_macros.TryGetValue(name, out Macro? previous) && !Same(previous, macro))
        {
            _log.Error(number, name, "macro redefined differently");
            return;
        }

        _macros[name] = macro;
    }

    private static bool Same(Macro a, Macro b)
    {
        if (a.Body.Count != b.Body.Count || (a.Parameters is null) != (b.Parameters is null) || a.Parameters?.Count != b.Parameters?.Count)
        {
            return false;
        }

        for (int i = 0; i < (a.Parameters?.Count ?? 0); i++)
        {
            if (a.Parameters![i] != b.Parameters![i])
            {
                return false;
            }
        }

        for (int i = 0; i < a.Body.Count; i++)
        {
            if (a.Body[i].Text != b.Body[i].Text || (i > 0 && a.Body[i].SpaceBefore != b.Body[i].SpaceBefore))
            {
                return false;
            }
        }

        return true;
    }

    private void ExtensionDirective(List<GlslToken> line, int number)
    {
        if (line.Count != 4 || line[1].Kind != GlslTokenKind.Identifier || !line[2].Is(":") ||
            line[3].Text is not ("require" or "enable" or "warn" or "disable"))
        {
            _log.Error(number, "#extension", "expected 'name : behavior'");
            return;
        }

        if (_output.Count > 0)
        {
            if (_version >= 300)
            {
                _log.Error(number, "#extension", "must come before any non-preprocessor token");
            }
            else
            {
                _log.Warning(number, "#extension", "should come before any non-preprocessor token");
            }
        }

        string name = line[1].Text;
        string behavior = line[3].Text;
        if (name == "all")
        {
            if (behavior is "require" or "enable")
            {
                _log.Error(number, behavior, "'all' can only be warned about or disabled");
            }
            else
            {
                _extensions.Clear();
            }

            return;
        }

        // The extensions known here all belong to GLSL ES 1.00; 3.00 has them built in.
        if (_version != 100 || !_available.Contains(name))
        {
            if (behavior == "require")
            {
                _log.Error(number, name, "extension is not supported");
            }
            else
            {
                _log.Warning(number, name, "extension is not supported");
            }

            return;
        }

        if (behavior == "disable")
        {
            _extensions.Remove(name);
        }
        else
        {
            _extensions[name] = behavior;
        }
    }

    /// <summary>
    /// Expands the macro a token names, pushing the replacement onto <paramref name="pending"/>.
    /// </summary>
    private bool TryExpand(Token token, Stack<Token> pending, bool fromSource, int depth = 0)
    {
        string name = token.Value.Text;
        int line = token.Value.Line;
        if (name is "__LINE__" or "__FILE__")
        {
            string value = name == "__LINE__" ? line.ToString(CultureInfo.InvariantCulture) : "0";
            pending.Push(new Token(new GlslToken(GlslTokenKind.Number, value, line, true, false), null));
            return true;
        }

        if (!_macros.TryGetValue(name, out Macro? macro))
        {
            return false;
        }

        for (Hidden? h = token.Hidden; h is not null; h = h.Next)
        {
            if (h.Name == name)
            {
                return false;
            }
        }

        var arguments = new List<List<Token>>();
        if (macro.Parameters is not null)
        {
            if (!Peek(pending, fromSource, out GlslToken open) || !open.Is("("))
            {
                return false;
            }

            Take(pending, line);
            var current = new List<Token>();
            int parentheses = 0;
            while (true)
            {
                if (!Peek(pending, fromSource, out GlslToken next))
                {
                    throw _log.Fatal(line, name, "macro call is not closed");
                }

                if (next.StartsLine && next.Is("#") && pending.Count == 0)
                {
                    throw _log.Fatal(line, name, "a directive cannot be inside macro arguments");
                }

                Token t = Take(pending, line);
                Step(line, name);
                if (t.Value.Is("("))
                {
                    parentheses++;
                }
                else if (t.Value.Is(")"))
                {
                    if (parentheses == 0)
                    {
                        break;
                    }

                    parentheses--;
                }
                else if (t.Value.Is(",") && parentheses == 0)
                {
                    arguments.Add(current);
                    current = [];
                    continue;
                }

                current.Add(t);
            }

            arguments.Add(current);
            if (macro.Parameters.Count == 0 && arguments.Count == 1 && arguments[0].Count == 0)
            {
                arguments.Clear();
            }

            if (arguments.Count != macro.Parameters.Count)
            {
                throw _log.Fatal(line, name, "wrong number of macro arguments");
            }
        }

        // Bounds the walks over these lists; real shaders chain a handful of macros.
        if (token.Hidden?.Length >= MaxDepth)
        {
            throw _log.Fatal(line, name, "macro expansions are nested too deeply");
        }

        var hidden = new Hidden(name, token.Hidden);
        var expanded = new List<Token>?[arguments.Count];
        var result = new List<Token>();
        bool paste = false;
        for (int i = 0; i < macro.Body.Count; i++)
        {
            Step(line, name);
            GlslToken body = macro.Body[i];
            if (body.Is("##"))
            {
                paste = true;
                continue;
            }

            int parameter = body.Kind == GlslTokenKind.Identifier && macro.Parameters is not null
                ? macro.Parameters.IndexOf(body.Text)
                : -1;
            int before = result.Count;
            if (parameter < 0)
            {
                result.Add(new Token(body with { Line = line, StartsLine = false }, hidden));
            }
            else
            {
                bool raw = paste || (i + 1 < macro.Body.Count && macro.Body[i + 1].Is("##"));
                List<Token> value = raw
                    ? arguments[parameter]
                    : expanded[parameter] ??= ExpandTokens(arguments[parameter], line, depth + 1);
                foreach (Token t in value)
                {
                    Step(line, name);
                    result.Add(new Token(t.Value with { Line = line, StartsLine = false }, Union(t.Hidden, hidden)));
                }
            }

            if (paste)
            {
                paste = false;
                if (before > 0 && result.Count > before)
                {
                    result[before - 1] = Paste(result[before - 1], result[before].Value.Text, line);
                    result.RemoveAt(before);
                }
            }
        }

        for (int i = result.Count - 1; i >= 0; i--)
        {
            pending.Push(result[i]);
        }

        return true;
    }

    private Token Paste(Token left, string right, int line)
    {
        string text = left.Value.Text + right;
        if (text.Length > 1024)
        {
            throw _log.Fatal(line, "##", "token is too long");
        }

        var scratch = new GlslLog();
        List<GlslToken> tokens = GlslLexer.Tokenize(text, 1024, scratch);
        if (tokens.Count != 2)
        {
            throw _log.Fatal(line, text, "'##' does not form one token");
        }

        return left with { Value = tokens[0] with { Line = line, StartsLine = false } };
    }

    private static Hidden? Union(Hidden? own, Hidden added)
    {
        // Each hide set has at most one entry per macro, so it stays as short as the macro count.
        Hidden result = added;
        for (Hidden? h = own; h is not null; h = h.Next)
        {
            bool present = false;
            for (Hidden? a = added; a is not null && !present; a = a.Next)
            {
                present = a.Name == h.Name;
            }

            if (!present)
            {
                result = new Hidden(h.Name, result);
            }
        }

        return result;
    }

    private void Step(int line, string name)
    {
        if (++_steps > MaxExpansionSteps)
        {
            throw _log.Fatal(line, name, "macro expansion is too long");
        }

        if ((_steps & 4095) == 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private bool Peek(Stack<Token> pending, bool fromSource, out GlslToken token)
    {
        if (pending.Count > 0)
        {
            token = pending.Peek().Value;
            return true;
        }

        token = fromSource ? _source[_position] : default;
        return token.Kind != GlslTokenKind.End;
    }

    private Token Take(Stack<Token> pending, int line)
    {
        if (pending.Count > 0)
        {
            return pending.Pop();
        }

        return new Token(_source[_position++] with { Line = line }, null);
    }

    /// <summary>Fully expands a token list on its own, as macro arguments and directive lines are.</summary>
    private List<Token> ExpandTokens(List<Token> tokens, int line, int depth)
    {
        if (depth > MaxDepth)
        {
            throw _log.Fatal(line, "", "macro calls are nested too deeply");
        }

        var pending = new Stack<Token>();
        for (int i = tokens.Count - 1; i >= 0; i--)
        {
            pending.Push(tokens[i]);
        }

        var result = new List<Token>();
        while (pending.Count > 0)
        {
            Token token = pending.Pop();
            Step(line, token.Value.Text);
            if (token.Value.Kind != GlslTokenKind.Identifier || !TryExpand(token, pending, fromSource: false, depth))
            {
                result.Add(token);
            }
        }

        return result;
    }

    private List<GlslToken> Expand(List<GlslToken> tokens, int line, int depth)
    {
        var input = new List<Token>(tokens.Count);
        foreach (GlslToken token in tokens)
        {
            input.Add(new Token(token with { Line = line }, null));
        }

        var result = new List<GlslToken>();
        foreach (Token token in ExpandTokens(input, line, depth))
        {
            result.Add(token.Value);
        }

        return result;
    }

    private long Evaluate(List<GlslToken> line, int number)
    {
        // 'defined' is resolved before macros expand.
        var resolved = new List<GlslToken>();
        for (int i = 1; i < line.Count; i++)
        {
            if (line[i].Text != "defined")
            {
                resolved.Add(line[i]);
                continue;
            }

            bool parenthesis = i + 1 < line.Count && line[i + 1].Is("(");
            int at = i + (parenthesis ? 2 : 1);
            if (at >= line.Count || line[at].Kind != GlslTokenKind.Identifier ||
                (parenthesis && (at + 1 >= line.Count || !line[at + 1].Is(")"))))
            {
                _log.Error(number, "defined", "expected a macro name");
                return 0;
            }

            resolved.Add(line[at] with { Kind = GlslTokenKind.Number, Text = IsDefined(line[at].Text) ? "1" : "0" });
            i = at + (parenthesis ? 1 : 0);
        }

        List<GlslToken> tokens = Expand(resolved, number, 0);
        int position = 0;
        long value = Binary(tokens, ref position, 0, number, 0, true);
        if (position < tokens.Count)
        {
            _log.Error(number, tokens[position].Text, "unexpected token in preprocessor expression");
        }

        return value;
    }

    private static int Precedence(string op) => op switch
    {
        "||" => 1,
        "&&" => 2,
        "|" => 3,
        "^" => 4,
        "&" => 5,
        "==" or "!=" => 6,
        "<" or ">" or "<=" or ">=" => 7,
        "<<" or ">>" => 8,
        "+" or "-" => 9,
        "*" or "/" or "%" => 10,
        _ => 0,
    };

    // used: false on the side of && or || that does not decide anything.
    private long Binary(List<GlslToken> tokens, ref int position, int minimum, int line, int depth, bool used)
    {
        long left = Unary(tokens, ref position, line, depth + 1, used);
        while (position < tokens.Count && tokens[position].Kind == GlslTokenKind.Punctuator)
        {
            string op = tokens[position].Text;
            int precedence = Precedence(op);
            if (precedence == 0 || precedence <= minimum)
            {
                break;
            }

            position++;
            bool rightUsed = used && !(op == "&&" && left == 0) && !(op == "||" && left != 0);
            long right = Binary(tokens, ref position, precedence, line, depth + 1, rightUsed);
            if (op is "/" or "%" && right == 0)
            {
                if (rightUsed)
                {
                    _log.Error(line, op, "division by zero in preprocessor expression");
                }

                left = 0;
                continue;
            }

            int a = unchecked((int)left);
            int b = unchecked((int)right);
            left = op switch
            {
                "||" => a != 0 || b != 0 ? 1 : 0,
                "&&" => a != 0 && b != 0 ? 1 : 0,
                "|" => a | b,
                "^" => a ^ b,
                "&" => a & b,
                "==" => a == b ? 1 : 0,
                "!=" => a != b ? 1 : 0,
                "<" => a < b ? 1 : 0,
                ">" => a > b ? 1 : 0,
                "<=" => a <= b ? 1 : 0,
                ">=" => a >= b ? 1 : 0,
                "<<" => a << b,
                ">>" => a >> b,
                "+" => unchecked(a + b),
                "-" => unchecked(a - b),
                "*" => unchecked(a * b),
                "/" => unchecked((int)((long)a / b)),
                _ => unchecked((int)((long)a % b)),
            };
        }

        return left;
    }

    private long Unary(List<GlslToken> tokens, ref int position, int line, int depth, bool used)
    {
        if (depth > MaxDepth * 2)
        {
            throw _log.Fatal(line, "#if", "expression is nested too deeply");
        }

        if (position >= tokens.Count)
        {
            throw _log.Fatal(line, "#if", "incomplete preprocessor expression");
        }

        GlslToken token = tokens[position++];
        switch (token.Text)
        {
            case "+":
                return Unary(tokens, ref position, line, depth + 1, used);
            case "-":
                return unchecked(-(int)Unary(tokens, ref position, line, depth + 1, used));
            case "~":
                return ~(int)Unary(tokens, ref position, line, depth + 1, used);
            case "!":
                return Unary(tokens, ref position, line, depth + 1, used) == 0 ? 1 : 0;
            case "(":
                {
                    long value = Binary(tokens, ref position, 0, line, depth + 1, used);
                    if (position >= tokens.Count || !tokens[position].Is(")"))
                    {
                        throw _log.Fatal(line, "#if", "expected ')'");
                    }

                    position++;
                    return value;
                }
        }

        if (token.Kind == GlslTokenKind.Number && TryParseInteger(token.Text, out long number) && number <= uint.MaxValue)
        {
            return unchecked((int)number);
        }

        if (token.Kind == GlslTokenKind.Identifier)
        {
            if (used)
            {
                _log.Error(line, token.Text, "undefined macro in preprocessor expression");
            }

            return 0;
        }

        throw _log.Fatal(line, token.Text, "invalid preprocessor expression");
    }

    internal static bool TryParseInteger(string text, out long value)
    {
        value = 0;
        int radix = 10;
        int i = 0;
        if (text.Length > 2 && text[0] == '0' && text[1] is 'x' or 'X')
        {
            radix = 16;
            i = 2;
        }
        else if (text.Length > 1 && text[0] == '0')
        {
            radix = 8;
            i = 1;
        }

        if (i >= text.Length)
        {
            return false;
        }

        for (; i < text.Length; i++)
        {
            int digit = char.IsAsciiDigit(text[i]) ? text[i] - '0'
                : char.IsAsciiHexDigit(text[i]) ? (text[i] | 0x20) - 'a' + 10
                : radix;
            if (digit >= radix)
            {
                return false;
            }

            // Saturates: every caller has a limit far below.
            value = Math.Min((value * radix) + digit, 1L << 40);
        }

        return true;
    }
}
