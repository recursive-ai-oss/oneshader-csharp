using System;
using System.Collections.Generic;
using OneShader.Diagnostics;
using OneShader.Lexing;

namespace OneShader.Preprocessing;

/// <summary>
/// The macros an expansion must not expand again (Prosser's "hide set"). Immutable; null stands for the
/// empty set. A set is a linked chain that shares its tail with the set it was extended from, so adding a
/// macro costs one node however deep expansion goes (copying arrays made every token of a deep expansion
/// carry its own copy of the whole chain, which is quadratic memory).
/// </summary>
internal sealed class HideSet
{
    private readonly Macro _macro;
    private readonly HideSet? _rest;

    private HideSet(Macro macro, HideSet? rest)
    {
        _macro = macro;
        _rest = rest;
        Count = (rest?.Count ?? 0) + 1;
    }

    /// <summary>How many macros are in the set; checking a name against it costs that many steps.</summary>
    public int Count { get; }

    public bool Contains(Macro m)
    {
        for (HideSet? s = this; s is not null; s = s._rest)
        {
            if (ReferenceEquals(s._macro, m))
            {
                return true;
            }
        }

        return false;
    }

    public static HideSet? Add(HideSet? set, Macro m)
    {
        if (set is null)
        {
            return new HideSet(m, null);
        }

        return set.Contains(m) ? set : new HideSet(m, set);
    }

    public static HideSet? Union(HideSet? a, HideSet? b)
    {
        if (a is null || ReferenceEquals(a, b))
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        HideSet? result = a;
        for (HideSet? s = b; s is not null; s = s._rest)
        {
            result = Add(result, s._macro);
        }

        return result;
    }

    public static HideSet? Intersect(HideSet? a, HideSet? b)
    {
        if (a is null || b is null)
        {
            return null;
        }

        if (ReferenceEquals(a, b))
        {
            return a;
        }

        HideSet? common = null;
        for (HideSet? s = a; s is not null; s = s._rest)
        {
            if (b.Contains(s._macro))
            {
                common = new HideSet(s._macro, common);
            }
        }

        return common;
    }
}

internal enum BuiltinKind : byte
{
    None,
    File,
    Line,
    Counter,
    IncludeLevel,
    HasInclude,
}

internal enum BodyKind : byte
{
    /// <summary>An ordinary token copied to the output.</summary>
    Token,

    /// <summary>A parameter replaced by its fully macro-expanded argument.</summary>
    Param,

    /// <summary>A parameter next to <c>##</c>, replaced by its argument as written.</summary>
    ParamRaw,

    /// <summary><c>#param</c>: the argument as a string literal.</summary>
    Stringify,

    /// <summary>The <c>##</c> operator.</summary>
    Paste,
}

internal readonly record struct BodyItem(BodyKind Kind, Token Tok, int Param);

internal sealed class Macro
{
    public Macro(string name, SourceSpan definedAt)
    {
        Name = name;
        DefinedAt = definedAt;
    }

    public string Name { get; }

    public SourceSpan DefinedAt { get; }

    public bool IsFunction { get; init; }

    public string[] Params { get; init; } = [];

    public bool IsVariadic { get; init; }

    public BodyItem[] Body { get; init; } = [];

    public BuiltinKind Builtin { get; init; }

    /// <summary>True when redefining with <paramref name="other"/> is harmless (same parameters, same tokens and spacing).</summary>
    public bool SameAs(Macro other)
    {
        if (IsFunction != other.IsFunction || IsVariadic != other.IsVariadic || Params.Length != other.Params.Length || Body.Length != other.Body.Length)
        {
            return false;
        }

        for (int i = 0; i < Params.Length; i++)
        {
            if (!string.Equals(Params[i], other.Params[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (int i = 0; i < Body.Length; i++)
        {
            BodyItem a = Body[i], b = other.Body[i];
            if (a.Kind != b.Kind || a.Param != b.Param || !string.Equals(a.Tok.Text, b.Tok.Text, StringComparison.Ordinal)
                || (i > 0 && a.Tok.HasLeadingSpace != b.Tok.HasLeadingSpace))
            {
                return false;
            }
        }

        return true;
    }
}
