using System;
using System.Collections.Generic;
using System.Globalization;
using OneShader.Diagnostics;
using OneShader.Syntax;
using OneShader.Types;

namespace OneShader.Semantics;

internal sealed partial class Checker
{
    private ScalarType Canon(ScalarType s)
    {
        if (_opt.Layout.Enable16BitTypes)
        {
            return s;
        }

        // Without 16-bit types DXC computes min-precision values in 32 bits and marks them RelaxedPrecision; half is plain float.
        return s.ScalarKind switch
        {
            ScalarKind.Half => ScalarType.Float,
            ScalarKind.Min16Float or ScalarKind.Min10Float => ScalarType.Relaxed(ScalarType.Float),
            ScalarKind.Min16Int => ScalarType.Relaxed(ScalarType.Int),
            ScalarKind.Min16UInt => ScalarType.Relaxed(ScalarType.UInt),
            _ => s,
        };
    }

    private HlslType CanonType(HlslType t) => t switch
    {
        ScalarType s => Canon(s),
        VectorType v => HlslType.Vector(Canon(v.Element), v.Count),
        MatrixType m => HlslType.Matrix(Canon(m.Element), m.Rows, m.Columns),
        _ => t,
    };

    public HlslType ResolveType(TypeSyntax t)
    {
        var r = ResolveTypeCore(t);
        t.Resolved = r;
        return r;
    }

    private HlslType ResolveTypeCore(TypeSyntax t)
    {
        switch (t)
        {
            case DeclaredTypeSyntax d:
                switch (d.Declaration)
                {
                    case StructDeclaration sd:
                        return DeclareStruct(sd, _scope);
                    case EnumDeclaration ed:
                        DeclareEnum(ed, _scope);
                        return ed.Resolved?.Underlying ?? HlslType.Error;
                    default:
                        return HlslType.Error;
                }

            case NamedTypeSyntax n:
                return ResolveNamedType(n);
            default:
                return HlslType.Error;
        }
    }

    private Symbol? LookupQualified(QualifiedName name, out bool failedInNamespace)
    {
        failedInNamespace = false;
        Scope? scope = name.IsGlobal ? _global : _scope;
        Symbol? sym = null;
        for (int i = 0; i < name.Parts.Count; i++)
        {
            string part = name.Parts[i].Text;
            if (i == 0)
            {
                sym = scope.Lookup(part);
                if (sym is null && name.Parts.Count == 2 && CooperativeNames.ByName(part) is { } builtinEnum)
                {
                    // MatrixUse and MatrixLayout exist without a declaration, unless the shader declares its own.
                    sym = new TypeSymbol(part, name.Span, builtinEnum);
                }
            }
            else if (sym is NamespaceSymbol ns)
            {
                sym = ns.Scope.LookupLocal(part);
            }
            else if (sym is TypeSymbol { Type: StructType owner } && _structInfos.TryGetValue(owner, out var oinfo))
            {
                // Static member functions: Type::function.
                sym = oinfo.Methods.TryGetValue(part, out var mg) ? mg : FindStatic(owner, part);
            }
            else if (sym is TypeSymbol { Type: EnumType et })
            {
                sym = null;
                foreach (var kv in et.Members)
                {
                    if (kv.Key == part)
                    {
                        sym = new EnumeratorSymbol(part, name.Span, et, kv.Value);
                        break;
                    }
                }
            }
            else
            {
                sym = null;
            }

            if (sym is null)
            {
                failedInNamespace = i > 0;
                return null;
            }
        }

        return sym;
    }

    private HlslType ResolveNamedType(NamedTypeSyntax n)
    {
        var name = n.Name;
        string last = name.Last.Text;
        if (name.Parts.Count == 1 || name.IsGlobal)
        {
            var sym = LookupQualified(name, out _);
            if (sym is StructTemplateSymbol tpl)
            {
                if (n.Arguments.Count == 0)
                {
                    Err(SemanticCodes.BadType, "'" + last + "' is a struct template: give it template arguments, for example " + last + "<float>.", n.Span);
                    return HlslType.Error;
                }

                return InstantiateStruct(tpl, n.Arguments, n.Span);
            }

            if (sym is TypeSymbol ts)
            {
                if (n.Arguments.Count > 0)
                {
                    // Inside a template's own body its name stands for the instance; with arguments it names another instance.
                    if (ts.Type is StructType self && _templateOf.TryGetValue(self, out var owner))
                    {
                        return InstantiateStruct(owner, n.Arguments, n.Span);
                    }

                    Err(SemanticCodes.BadType, "The type '" + last + "' takes no template arguments.", n.Span);
                }

                return ts.Type is EnumType en ? en.Underlying : ts.Type;
            }

            if (sym is not null && name.Parts.Count == 1)
            {
                Err(SemanticCodes.BadType, "'" + last + "' is not a type; it is a " + Describe(sym) + ".", name.Span);
                return HlslType.Error;
            }
        }
        else
        {
            var sym = LookupQualified(name, out _);
            if (sym is TypeSymbol ts)
            {
                return ts.Type is EnumType en ? en.Underlying : ts.Type;
            }
        }

        if (name.Parts.Count == 1)
        {
            return ResolveBuiltinType(n, last);
        }

        Err(SemanticCodes.Undeclared, "The type '" + name + "' is not declared.", name.Span);
        return HlslType.Error;
    }

    private static string Describe(Symbol s) => s switch
    {
        VariableSymbol => "variable",
        FunctionGroup or FunctionSymbol => "function",
        NamespaceSymbol => "namespace",
        CBufferSymbol => "constant buffer",
        EnumeratorSymbol => "enumerator",
        _ => "name",
    };

    private int? TemplateInt(TemplateArgument a, string what)
    {
        Expression? value = a.Value;
        if (value is null && a.Type is NamedTypeSyntax { Name.Parts.Count: 1, Arguments.Count: 0 } nt)
        {
            // A constant name parses like a type name.
            value = new NameExpression(nt.Span, nt.Name);
        }

        if (value is null)
        {
            Err(SemanticCodes.BadType, "Expected " + what + " (an integer constant) but found a type.", a.Span);
            return null;
        }

        CheckExpr(value);
        var c = value.Info?.Const;
        if (c is null || c.Value.IsFloat)
        {
            if (value.Type is { IsError: false })
            {
                Err(SemanticCodes.NotConstant, "Expected " + what + " to be an integer constant expression.", a.Span);
            }

            return null;
        }

        return (int)c.Value.Int;
    }

    private HlslType ResolveBuiltinType(NamedTypeSyntax n, string name)
    {
        if (name is "vector" or "matrix")
        {
            ScalarType elem = ScalarType.Float;
            int a = 4;
            int b = 4;
            if (n.Arguments.Count > 0)
            {
                var et = n.Arguments[0].Type is { } ts ? ResolveType(ts) : null;
                if (et is ScalarType s)
                {
                    elem = Canon(s);
                }
                else
                {
                    if (et is not null && !et.IsError)
                    {
                        Err(SemanticCodes.BadType, "The element type of '" + name + "' must be a scalar type.", n.Arguments[0].Span);
                    }

                    return HlslType.Error;
                }
            }

            int expected = name == "vector" ? 2 : 3;
            if (n.Arguments.Count != 0 && n.Arguments.Count != expected)
            {
                Err(SemanticCodes.BadType, "'" + name + "' needs " + (name == "vector" ? "<type, size>" : "<type, rows, columns>") + ".", n.Span);
                return HlslType.Error;
            }

            if (n.Arguments.Count == expected)
            {
                var x = TemplateInt(n.Arguments[1], "the size");
                var y = name == "matrix" ? TemplateInt(n.Arguments[2], "the column count") : x;
                if (x is null || y is null)
                {
                    return HlslType.Error;
                }

                a = x.Value;
                b = y.Value;
                if (a is < 1 or > 4 || b is < 1 or > 4)
                {
                    Err(SemanticCodes.BadType, "Vector and matrix dimensions must be between 1 and 4.", n.Span);
                    return HlslType.Error;
                }
            }

            if (elem.ScalarKind == ScalarKind.BFloat16)
            {
                Err(SemanticCodes.BadType, "bfloat16_t has no vector or matrix types. Use an array of bfloat16_t, or float vectors.", n.Span);
                return HlslType.Error;
            }

            return name == "vector" ? HlslType.Vector(elem, a) : HlslType.Matrix(elem, a, b);
        }

        if (name == "CooperativeMatrix")
        {
            return ResolveCooperativeMatrix(n);
        }

        if (BuiltinTypes.TryGetResource(name, out var rk))
        {
            return ResolveResourceType(n, name, rk);
        }

        if (!_opt.Layout.Enable16BitTypes && BuiltinTypes.TryGet(name, out var sixteen)
            && (sixteen.ScalarElement is { ScalarKind: ScalarKind.Int16 or ScalarKind.UInt16 } || name.StartsWith("float16_t", StringComparison.Ordinal)))
        {
            // DXC: "unknown type name" without -enable-16bit-types; half and min16* stay available.
            Err(SemanticCodes.SixteenBitTypesOff, "The type '" + name + "' needs 16-bit types enabled. Compile with -enable-16bit-types (MSBuild: OneShaderEnable16BitTypes=true), or use half, min16float, int or uint.", n.Name.Span);
            return HlslType.Error;
        }

        if (BuiltinTypes.TryGet(name, out var bt))
        {
            if (n.Arguments.Count > 0)
            {
                Err(SemanticCodes.BadType, "The type '" + name + "' takes no template arguments.", n.Span);
            }

            if (bt is VectorType or MatrixType && bt.ScalarElement!.ScalarKind == ScalarKind.BFloat16)
            {
                Err(SemanticCodes.BadType, "bfloat16_t has no vector or matrix types. Use an array of bfloat16_t, or float vectors.", n.Name.Span);
                return HlslType.Error;
            }

            return CanonType(bt);
        }

        if (name == "string")
        {
            Err(SemanticCodes.Unsupported, "The string type is not supported in shaders.", n.Span);
            return HlslType.Error;
        }

        string? hint = Suggest(name, TypeNames());
        Err(SemanticCodes.Undeclared, "The type '" + name + "' is not declared." + (hint is null ? " Declare it with 'struct', 'typedef' or 'enum' before use." : " Did you mean '" + hint + "'?"), n.Name.Span);
        return HlslType.Error;
    }

    private IEnumerable<string> TypeNames()
    {
        for (var s = _scope; s is not null; s = s.Parent)
        {
            foreach (var nm in s.Names)
            {
                if (s.LookupLocal(nm) is TypeSymbol)
                {
                    yield return nm;
                }
            }
        }

        foreach (var b in new[] { "float", "float2", "float3", "float4", "float4x4", "int", "uint", "bool", "half", "double", "Texture2D", "SamplerState", "StructuredBuffer", "RWStructuredBuffer", "ByteAddressBuffer" })
        {
            yield return b;
        }
    }

    private HlslType ResolveResourceType(NamedTypeSyntax n, string name, ResourceTypeKind rk)
    {
        HlslType? element = null;
        int samples = 0;
        bool hasArgs = n.Arguments.Count > 0;
        if (hasArgs)
        {
            if (n.Arguments[0].Type is { } ts)
            {
                element = ResolveType(ts);
            }
            else
            {
                Err(SemanticCodes.BadType, "The first template argument of '" + name + "' must be a type.", n.Arguments[0].Span);
                return HlslType.Error;
            }

            if (n.Arguments.Count > 1)
            {
                if (rk is ResourceTypeKind.Texture2DMS or ResourceTypeKind.Texture2DMSArray)
                {
                    samples = TemplateInt(n.Arguments[1], "the sample count") ?? 0;
                }
                else
                {
                    Err(SemanticCodes.BadType, "'" + name + "' takes only one template argument.", n.Arguments[1].Span);
                }
            }
        }
        else
        {
            element = BuiltinTypes.DefaultElement(rk);
        }

        if (element is not null && element.IsError)
        {
            return HlslType.Error;
        }

        bool isTexture = rk <= ResourceTypeKind.RWTexture3D;
        if (isTexture || rk is ResourceTypeKind.Buffer or ResourceTypeKind.RWBuffer)
        {
            if (element is not (ScalarType or VectorType))
            {
                Err(SemanticCodes.BadType, "The element type of '" + name + "' must be a scalar or vector type such as float4, not '" + element + "'.", n.Span);
                return HlslType.Error;
            }

            if (element.ScalarElement!.ScalarKind == ScalarKind.Bool)
            {
                Err(SemanticCodes.BadType, "The element type of '" + name + "' cannot be bool.", n.Span);
                return HlslType.Error;
            }
        }
        else if (rk is ResourceTypeKind.StructuredBuffer or ResourceTypeKind.RWStructuredBuffer or ResourceTypeKind.AppendStructuredBuffer or ResourceTypeKind.ConsumeStructuredBuffer or ResourceTypeKind.ConstantBuffer)
        {
            if (!hasArgs)
            {
                Err(SemanticCodes.BadType, "'" + name + "' needs an element type: write '" + name + "<Type>'.", n.Span);
                return HlslType.Error;
            }

            if (!TypeOps.IsValueType(element!))
            {
                Err(SemanticCodes.BadType, "'" + element + "' cannot be the element type of '" + name + "'.", n.Span);
                return HlslType.Error;
            }
        }
        else if (hasArgs)
        {
            Err(SemanticCodes.BadType, "'" + name + "' takes no template arguments.", n.Span);
            return HlslType.Error;
        }

        return new ResourceType(rk, element is null ? null : CanonType(element), samples);
    }

    /// <summary>Nested array types are walked recursively (printing, equality, layout), so their depth is bounded.</summary>
    private const int MaxArrayDimensions = 16;

    private const long ByteCeiling = 1L << 50;

    private readonly Dictionary<StructType, long> _structBytes = [];

    /// <summary>
    /// Size in bytes of a value of this type as stored, counting every element and member and no padding; saturates at 2^50 so nested
    /// dimensions and structs of structs cannot overflow. Types with no storage size (resources, samplers, unsized arrays) count 0.
    /// </summary>
    private long ApproxBytes(HlslType t, int depth = 0)
    {
        if (depth > 64)
        {
            return ByteCeiling;
        }

        switch (t)
        {
            case ScalarType s:
                return Math.Max(4, TypeOps.BitWidth(s) / 8);
            case VectorType v:
                return v.Count * ApproxBytes(v.Element, depth + 1);
            case MatrixType m:
                return (long)m.Rows * m.Columns * ApproxBytes(m.Element, depth + 1);
            case EnumType e:
                return ApproxBytes(e.Underlying, depth + 1);
            case ArrayType a:
            {
                long el = ApproxBytes(a.Element, depth + 1);
                return el == 0 || a.Length == 0 ? 0 : el > ByteCeiling / a.Length ? ByteCeiling : el * a.Length;
            }

            case StructType st:
            {
                if (_structBytes.TryGetValue(st, out long known))
                {
                    return known;
                }

                long sum = 0;
                foreach (var f in st.Fields)
                {
                    sum = Math.Min(ByteCeiling, sum + ApproxBytes(f.Type, depth + 1));
                }

                _structBytes[st] = sum;
                return sum;
            }

            default:
                return 0;
        }
    }

    private bool TooBig(HlslType t, string what, SourceSpan where)
    {
        long bytes = ApproxBytes(t);
        if (bytes <= _opt.MaxArrayBytes)
        {
            return false;
        }

        Err(SemanticCodes.Limit, what + " is " + (bytes >= ByteCeiling ? "larger than 1 PiB" : "about " + Num(bytes) + " bytes") + ", over the limit of " + Num(_opt.MaxArrayBytes) + " bytes (CompileOptions.MaxArrayBytes). Use fewer or smaller elements, or a structured buffer in memory the host allocates.", where);
        return true;
    }

    public HlslType ApplyDims(HlslType baseType, IReadOnlyList<Expression?> dims, bool allowUnsized, SourceSpan where)
    {
        if (dims.Count == 0 || baseType.IsError)
        {
            return baseType;
        }

        if (dims.Count > MaxArrayDimensions)
        {
            Err(SemanticCodes.Limit, "An array has at most " + Num(MaxArrayDimensions) + " dimensions; this one has " + Num(dims.Count) + ". Use a struct or a flatter layout.", where);
            return HlslType.Error;
        }

        var t = baseType;
        for (int i = dims.Count - 1; i >= 0; i--)
        {
            var dim = dims[i];
            int len;
            if (dim is null)
            {
                if (!allowUnsized || i != 0)
                {
                    Err(SemanticCodes.BadType, "An array needs a size: write the length between the brackets.", where);
                    return HlslType.Error;
                }

                len = 0;
            }
            else
            {
                CheckExpr(dim);
                var c = dim.Info?.Const;
                if (c is null || c.Value.IsFloat || c.Value.Int <= 0 || c.Value.Int > 65536)
                {
                    if (dim.Type is { IsError: false })
                    {
                        Err(SemanticCodes.NotConstant, "An array size must be a constant integer between 1 and 65536.", dim.Span);
                    }

                    return HlslType.Error;
                }

                len = (int)c.Value.Int;
            }

            t = HlslType.Array(t, len);
        }

        return TooBig(t, "This array", where) ? HlslType.Error : t;
    }

    // ---- name suggestions

    /// <summary>The closest of <paramref name="candidates"/> to <paramref name="name"/>, or null when nothing is close.</summary>
    private static string? Suggest(string name, IEnumerable<string> candidates)
    {
        string? best = null;
        int bestScore = int.MaxValue;
        int limit = name.Length <= 3 ? 1 : name.Length <= 6 ? 2 : 3;
        int looked = 0;
        foreach (var c in candidates)
        {
            // A suggestion is a courtesy: with tens of thousands of names in scope, looking at all of them for every misspelling is quadratic.
            if (++looked > 2000)
            {
                break;
            }

            if (c.Length == 0 || c == name)
            {
                continue;
            }

            int d = string.Equals(c, name, StringComparison.OrdinalIgnoreCase) ? 0 : Distance(name, c, limit);
            if (d <= limit && d < bestScore)
            {
                best = c;
                bestScore = d;
            }
        }

        return best;
    }

    private static int Distance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) > limit)
        {
            return int.MaxValue;
        }

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    private IEnumerable<string> VisibleValueNames()
    {
        for (var s = _scope; s is not null; s = s.Parent)
        {
            foreach (var nm in s.Names)
            {
                var sym = s.LookupLocal(nm);
                if (sym is VariableSymbol or FunctionGroup or EnumeratorSymbol)
                {
                    yield return nm;
                }
            }
        }
    }

    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Num(long v) => v.ToString(CultureInfo.InvariantCulture);
}
