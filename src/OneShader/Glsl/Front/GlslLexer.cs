using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace OneShader.Glsl;

/// <summary>Stops the analysis: a syntax error or an exceeded limit, already in the log.</summary>
internal sealed class GlslAbortException : System.Exception;

/// <summary>Collects errors and warnings in the form a WebGL info log has.</summary>
internal sealed class GlslLog
{
    private const int MaxMessages = 100;
    private readonly StringBuilder _text = new();
    private int _messages;

    public int Errors { get; private set; }

    public void Error(int line, string token, string message)
    {
        Errors++;
        Append("ERROR", line, token, message);
        if (Errors >= MaxMessages)
        {
            throw new GlslAbortException();
        }
    }

    public void Warning(int line, string token, string message)
    {
        if (_messages < MaxMessages)
        {
            Append("WARNING", line, token, message);
        }
    }

    public GlslAbortException Fatal(int line, string token, string message)
    {
        Errors++;
        Append("ERROR", line, token, message);
        return new GlslAbortException();
    }

    public override string ToString() => _text.ToString();

    private void Append(string kind, int line, string token, string message)
    {
        _messages++;
        _text.Append(kind).Append(": 0:").Append(line.ToString(CultureInfo.InvariantCulture)).Append(": '");

        // The token comes from the shader: one line, and not without end.
        int length = System.Math.Min(token.Length, 64);
        for (int i = 0; i < length; i++)
        {
            _text.Append(token[i] is >= ' ' and < '\u007f' ? token[i] : '?');
        }

        _text.Append("' : ").Append(message).Append('\n');
    }
}

internal enum GlslTokenKind
{
    End,
    Identifier,
    Number,
    Punctuator,

    /// <summary>A character outside the language; only an error where it is not skipped.</summary>
    Invalid,
}

/// <summary>A preprocessing token. The parser reads the same tokens after macro expansion.</summary>
internal readonly record struct GlslToken(GlslTokenKind Kind, string Text, int Line, bool SpaceBefore, bool StartsLine)
{
    public bool Is(string punctuator) => Kind == GlslTokenKind.Punctuator && Text == punctuator;
}

/// <summary>Comment removal, line continuation and tokenization.</summary>
internal static class GlslLexer
{
    private static readonly string[] Punctuators =
    [
        "<<=", ">>=",
        "++", "--", "<=", ">=", "==", "!=", "&&", "||", "^^", "<<", ">>",
        "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "##",
        "(", ")", "[", "]", "{", "}", ".", ",", ";", ":", "?",
        "+", "-", "*", "/", "%", "<", ">", "=", "!", "~", "&", "|", "^", "#",
    ];

    public static List<GlslToken> Tokenize(string source, int maxTokenLength, GlslLog log)
    {
        var tokens = new List<GlslToken>();
        var names = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var lookup = names.GetAlternateLookup<System.ReadOnlySpan<char>>();
        string text = Clean(source, log);
        int line = 1;
        bool space = false;
        bool startsLine = true;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\n')
            {
                line++;
                i++;
                startsLine = true;
                space = false;
                continue;
            }

            if (c == '\u0001')
            {
                // A newline inside a comment or a continued line: it counts, but ends nothing.
                line++;
                i++;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\v' or '\f')
            {
                i++;
                space = true;
                continue;
            }

            int start = i;
            GlslTokenKind kind;
            if (char.IsAsciiLetter(c) || c == '_')
            {
                kind = GlslTokenKind.Identifier;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                kind = GlslTokenKind.Number;
                i++;
                while (i < text.Length)
                {
                    char d = text[i];
                    if ((d is '+' or '-') && text[i - 1] is 'e' or 'E' && !IsHex(text, start))
                    {
                        i++;
                    }
                    else if (char.IsAsciiLetterOrDigit(d) || d is '_' or '.')
                    {
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
            }
            else
            {
                kind = GlslTokenKind.Invalid;
                foreach (string punctuator in Punctuators)
                {
                    if (string.CompareOrdinal(text, i, punctuator, 0, punctuator.Length) == 0)
                    {
                        kind = GlslTokenKind.Punctuator;
                        i += punctuator.Length;
                        break;
                    }
                }

                if (kind == GlslTokenKind.Invalid)
                {
                    i++;
                }
            }

            int length = i - start;
            if (length > maxTokenLength)
            {
                throw log.Fatal(line, text.Substring(start, 32), "token is too long");
            }

            System.ReadOnlySpan<char> span = text.AsSpan(start, length);
            if (!lookup.TryGetValue(span, out string? value))
            {
                value = span.ToString();
                names.Add(value, value);
            }

            tokens.Add(new GlslToken(kind, value, line, space, startsLine));
            space = false;
            startsLine = false;
        }

        tokens.Add(new GlslToken(GlslTokenKind.End, "", line, false, true));
        return tokens;
    }

    private static bool IsHex(string text, int start) =>
        start + 1 < text.Length && text[start] == '0' && text[start + 1] is 'x' or 'X';

    /// <summary>
    /// Replaces comments by a space, keeping newlines, and joins continued lines. 3.00 defines line
    /// continuation; browsers apply it to 1.00 shaders too, and the conformance suite expects that.
    /// </summary>
    private static string Clean(string source, GlslLog log)
    {
        var result = new StringBuilder(source.Length);
        int line = 1;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '\\' && TryNewline(source, i + 1, out int end))
            {
                result.Append('\u0001');
                i = end;
                line++;
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                result.Append(' ');
                i += 2;
                while (i < source.Length && source[i] is not ('\n' or '\r'))
                {
                    if (source[i] == '\\' && TryNewline(source, i + 1, out int next))
                    {
                        result.Append('\u0001');
                        i = next;
                        line++;
                    }

                    i++;
                }

                i--;
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int close = source.IndexOf("*/", i + 2, System.StringComparison.Ordinal);
                if (close < 0)
                {
                    throw log.Fatal(line, "/*", "comment is not closed");
                }

                result.Append(' ');
                for (int j = i + 2; j < close; j++)
                {
                    if (source[j] == '\n' || (source[j] == '\r' && source[j + 1] != '\n'))
                    {
                        // A comment is one space, also inside a directive.
                        result.Append('\u0001');
                        line++;
                    }
                }

                i = close + 1;
                continue;
            }

            if (c == '\r')
            {
                if (i + 1 < source.Length && source[i + 1] == '\n')
                {
                    continue;
                }

                c = '\n';
            }

            if (c == '\n')
            {
                line++;
            }
            else if (c is '\u0001' or '"' or '\'' or '$' or '`' or '@' or '\\' || c > '~' || (c < ' ' && c is not ('\t' or '\v' or '\f')))
            {
                // Left as one invalid token, so that it may stand in a skipped block or a pragma.
                c = '`';
            }

            result.Append(c);
        }

        return result.ToString();
    }

    private static bool TryNewline(string source, int at, out int end)
    {
        end = at;
        if (at >= source.Length || source[at] is not ('\n' or '\r'))
        {
            return false;
        }

        if (source[at] == '\r' && at + 1 < source.Length && source[at + 1] == '\n')
        {
            end = at + 1;
        }

        return true;
    }
}
