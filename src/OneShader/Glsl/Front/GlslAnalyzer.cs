using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OneShader.Glsl;

/// <summary>
/// Parses and checks in one pass, producing the typed tree. GLSL ES requires names to be declared
/// before use, so one pass is enough. A syntax error ends the analysis; a semantic error is
/// reported and checking goes on with the error type, which silences what follows from it.
/// </summary>
internal sealed partial class GlslAnalyzer
{
    private const int MaxNesting = 256;
    private const int MaxStructNesting = 4;
    private const int MaxTypeComponents = 1 << 16;
    private const int MaxDeclaredComponents = 1 << 20;
    private const int MaxSymbols = 1 << 16;

    private readonly GlslLog _log;
    private readonly GlslFrontOptions _options;
    private readonly ShaderStage _stage;
    private readonly GlslPreprocessed _input;
    private readonly List<GlslToken> _tokens;
    private readonly CancellationToken _cancellationToken;
    private readonly int _version;
    private readonly List<Dictionary<string, object>> _scopes = [];
    private readonly List<Dictionary<GlslTypeKey, GlslPrecision>> _precisions = [];
    private readonly List<GlslGlobal> _globals = [];
    private readonly List<GlslVariable> _builtIns = [];
    private readonly List<GlslBlock> _blocks = [];
    private readonly Dictionary<string, List<GlslFunction>> _functions = new(StringComparer.Ordinal);
    private readonly HashSet<GlslFunction> _called = [];
    private readonly Dictionary<GlslFunction, int> _callLines = [];
    private int _position;
    private int _nesting;
    private long _declaredComponents;
    private int _declaredSymbols;
    private bool _usesDiscard;

    /// <summary>Calls of the shader's own functions seen so far.</summary>
    private int _userCalls;

    private enum GlslTypeKey
    {
        Float,
        Int,
        Sampler2D,
        SamplerCube,
        Sampler3D,
        SamplerCubeShadow,
        Sampler2DShadow,
        Sampler2DArray,
        Sampler2DArrayShadow,
        ISampler2D,
        ISampler3D,
        ISamplerCube,
        ISampler2DArray,
        USampler2D,
        USampler3D,
        USamplerCube,
        USampler2DArray,
    }

    /// <summary>A name in a scope that stands for a block member without an instance name.</summary>
    private sealed record BlockMemberSymbol(GlslBlock Block, int Member);

    private sealed record BlockSymbol(GlslBlock Block);

    private GlslAnalyzer(
        GlslPreprocessed input, ShaderStage stage, GlslFrontOptions options, GlslLog log, CancellationToken cancellationToken)
    {
        _input = input;
        _tokens = input.Tokens;
        _version = input.Version;
        _stage = stage;
        _options = options;
        _log = log;
        _cancellationToken = cancellationToken;
        PushScope();
        var defaults = _precisions[0];
        defaults[GlslTypeKey.Sampler2D] = GlslPrecision.Low;
        defaults[GlslTypeKey.SamplerCube] = GlslPrecision.Low;
        if (stage == ShaderStage.Vertex)
        {
            defaults[GlslTypeKey.Float] = GlslPrecision.High;
            defaults[GlslTypeKey.Int] = GlslPrecision.High;
        }
        else
        {
            defaults[GlslTypeKey.Int] = GlslPrecision.Medium;
        }
    }

    private bool IsVertex => _stage == ShaderStage.Vertex;

    private GlslToken Current => _tokens[_position];

    private int Line => _tokens[_position].Line;

    public static GlslUnit? Analyze(
        GlslPreprocessed input, ShaderStage stage, GlslFrontOptions options, GlslLog log, CancellationToken cancellationToken)
    {
        var analyzer = new GlslAnalyzer(input, stage, options, log, cancellationToken);
        return analyzer.TranslationUnit();
    }

    private GlslToken Next()
    {
        GlslToken token = _tokens[_position];
        if (token.Kind != GlslTokenKind.End)
        {
            _position++;
        }

        return token;
    }

    private GlslToken Peek(int ahead) => _tokens[Math.Min(_position + ahead, _tokens.Count - 1)];

    private bool Accept(string text)
    {
        GlslToken token = Current;
        if (token.Kind is GlslTokenKind.Punctuator or GlslTokenKind.Identifier && token.Text == text)
        {
            _position++;
            return true;
        }

        return false;
    }

    private bool At(string punctuator) => Current.Is(punctuator);

    private void Expect(string text)
    {
        if (!Accept(text))
        {
            throw SyntaxError("expected '" + text + "'");
        }
    }

    private GlslAbortException SyntaxError(string message) =>
        _log.Fatal(Line, Current.Kind == GlslTokenKind.End ? "end of file" : Current.Text, "syntax error, " + message);

    private void Error(int line, string token, string message) => _log.Error(line, token, message);

    private void Enter()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (++_nesting > MaxNesting || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw _log.Fatal(Line, Current.Text, "statements or expressions are nested too deeply");
        }
    }

    private void Leave() => _nesting--;

    private void PushScope()
    {
        _scopes.Add(new Dictionary<string, object>(StringComparer.Ordinal));
        _precisions.Add([]);
    }

    private void PopScope()
    {
        _scopes.RemoveAt(_scopes.Count - 1);
        _precisions.RemoveAt(_precisions.Count - 1);
    }

    private object? Lookup(string name)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out object? symbol))
            {
                return symbol;
            }
        }

        return null;
    }

    private void Declare(string name, object symbol, int line)
    {
        if (++_declaredSymbols > MaxSymbols)
        {
            throw _log.Fatal(line, name, "too many declarations");
        }

        CheckName(name, line);
        if (!_scopes[^1].TryAdd(name, symbol))
        {
            Error(line, name, "redefinition");
        }
    }

    private void CheckName(string name, int line)
    {
        if (name.Length == 0)
        {
            return;
        }

        if (name.StartsWith("gl_", StringComparison.Ordinal))
        {
            Error(line, name, "identifiers starting with 'gl_' are reserved");
        }
        else if (name.StartsWith("webgl_", StringComparison.Ordinal) || name.StartsWith("_webgl_", StringComparison.Ordinal))
        {
            Error(line, name, "identifiers starting with 'webgl_' or '_webgl_' are reserved by WebGL");
        }
    }

    private void CheckStorageSize(GlslType type, int line, string name)
    {
        _declaredComponents += type.ComponentCount;
        if (_declaredComponents > MaxDeclaredComponents)
        {
            throw _log.Fatal(line, name, "the variables of this shader are too large together");
        }
    }

    private GlslUnit? TranslationUnit()
    {
        while (Current.Kind != GlslTokenKind.End)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            ExternalDeclaration();
        }

        GlslFunction? main = null;
        if (_functions.TryGetValue("main", out List<GlslFunction>? mains) && mains[0].Body is not null)
        {
            main = mains[0];
        }
        else
        {
            Error(Line, "main", "the shader has no main function");
        }

        foreach (GlslFunction function in _called)
        {
            if (function.Body is null)
            {
                Error(_callLines[function], function.Name, "function is called but never defined");
            }
        }

        CheckOutputs();
        List<GlslFunction> order = OrderFunctions(main);
        if (_log.Errors > 0 || main is null)
        {
            return null;
        }

        var extensions = new List<string>(_input.Extensions.Keys);
        extensions.Sort(StringComparer.Ordinal);
        return new GlslUnit
        {
            Version = _version,
            Stage = _stage,
            Globals = _globals,
            BuiltIns = _builtIns,
            Blocks = _blocks,
            Functions = order,
            Main = main,
            Extensions = extensions,
            InvariantAll = _input.InvariantAll,
            UsesDiscard = _usesDiscard,
        };
    }

    /// <summary>Reports recursion and returns the functions main reaches, callees first.</summary>
    private List<GlslFunction> OrderFunctions(GlslFunction? main)
    {
        var order = new List<GlslFunction>();
        var state = new Dictionary<GlslFunction, bool>();
        var stack = new Stack<(GlslFunction Function, int Next)>();
        var reachable = new HashSet<GlslFunction>();

        // Every function is walked, in the order of first declaration, because recursion is an error
        // wherever it is. The walk uses its own stack: a call chain can be long.
        var roots = new List<GlslFunction>();
        if (main is not null)
        {
            roots.Add(main);
        }

        foreach (GlslFunction function in _allFunctions)
        {
            roots.Add(function);
        }

        for (int r = 0; r < roots.Count; r++)
        {
            GlslFunction root = roots[r];
            if (state.ContainsKey(root))
            {
                continue;
            }

            state[root] = false;
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                (GlslFunction function, int next) = stack.Pop();
                if (next < function.Callees.Count)
                {
                    stack.Push((function, next + 1));
                    GlslFunction callee = function.Callees[next];
                    if (!state.TryGetValue(callee, out bool done))
                    {
                        state[callee] = false;
                        stack.Push((callee, 0));
                        if (stack.Count > MaxNesting)
                        {
                            throw _log.Fatal(callee.Line, callee.Name, "function calls are nested too deeply");
                        }
                    }
                    else if (!done)
                    {
                        throw _log.Fatal(callee.Line, callee.Name, "recursion is not allowed");
                    }

                    continue;
                }

                state[function] = true;
                if (r == 0 && main is not null && function.Body is not null)
                {
                    order.Add(function);
                }
            }
        }

        return order;
    }

    private void CheckOutputs()
    {
        if (IsVertex)
        {
            return;
        }

        bool color = false;
        bool data = false;
        int line = 1;
        foreach (GlslVariable variable in _builtIns)
        {
            // Declaring one invariant is not a use of it.
            color |= variable.BuiltIn == GlslBuiltInVariable.FragColor && variable.IsUsed;
            data |= variable.BuiltIn == GlslBuiltInVariable.FragData && variable.IsUsed;
            line = variable.IsUsed ? variable.Line : line;
        }

        if (color && data)
        {
            Error(line, "gl_FragData", "a shader cannot use both gl_FragColor and gl_FragData");
        }

        var outputs = new List<GlslVariable>();
        foreach (GlslGlobal global in _globals)
        {
            if (global.Variable.Storage == GlslStorage.FragmentOutput)
            {
                outputs.Add(global.Variable);
            }
        }

        long used = 0;
        foreach (GlslVariable output in outputs)
        {
            if (outputs.Count > 1 && output.Location < 0)
            {
                Error(output.Line, output.Name, "every one of several fragment outputs needs a location");
                continue;
            }

            int first = Math.Max(output.Location, 0);
            int count = output.Type.IsArray ? output.Type.Length : 1;
            if ((long)first + count > _options.Limits.MaxDrawBuffers)
            {
                Error(output.Line, output.Name, "fragment output location is out of range");
                continue;
            }

            for (int i = first; i < first + count && i < 64; i++)
            {
                if ((used & (1L << i)) != 0)
                {
                    Error(output.Line, output.Name, "fragment output locations overlap");
                    break;
                }

                used |= 1L << i;
            }
        }
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
