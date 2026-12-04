using System;
using System.Collections.Generic;
using OneShader.Diagnostics;
using OneShader.IR;
using OneShader.Syntax;
using OneShader.Types;

namespace OneShader.Semantics;

internal enum BuiltinKind
{
    /// <summary>A <see cref="Opcode.CallIntrinsic"/> over converted operands.</summary>
    Intrinsic,

    /// <summary>An IR arithmetic opcode (fmod is Rem).</summary>
    Op,

    /// <summary>HLSL <c>mul</c>.</summary>
    Mul,

    /// <summary><c>transpose</c>.</summary>
    Transpose,

    /// <summary><c>mad</c>: fused multiply-add.</summary>
    Mad,

    /// <summary><c>sign</c>, which returns int.</summary>
    Sign,

    /// <summary><c>asfloat</c>, <c>asint</c>, <c>asuint</c>, <c>asfloat16</c>, <c>asint16</c>, <c>asuint16</c>.</summary>
    AsType,

    /// <summary><c>asdouble(lo, hi)</c>: two 32-bit words joined into a double (per component for vectors).</summary>
    JoinDouble,

    /// <summary><c>asuint(d, lo, hi)</c>: a double split into two 32-bit output words (per component for vectors).</summary>
    SplitDouble,

    /// <summary><c>clip</c>.</summary>
    Clip,

    /// <summary>A texture sampling or load method.</summary>
    Texture,

    /// <summary><c>GetDimensions</c>.</summary>
    GetDimensions,

    /// <summary><c>select(c, a, b)</c>.</summary>
    Select,

    /// <summary>Structured buffer <c>Load</c>.</summary>
    BufferLoad,

    /// <summary><c>AppendStructuredBuffer.Append</c>.</summary>
    Append,

    /// <summary><c>ConsumeStructuredBuffer.Consume</c>.</summary>
    Consume,

    /// <summary>A cooperative-matrix member: Load, Store, Length, Zero or MulAdd (<see cref="BuiltinCall.Name"/>).</summary>
    CooperativeMatrix,

    /// <summary>A barrier; <see cref="BuiltinCall.Extra"/> holds the <see cref="BarrierFlags"/>.</summary>
    Barrier,

    /// <summary>An <c>Interlocked*</c> function or byte-address buffer method.</summary>
    Atomic,

    /// <summary>A byte-address buffer Load/Store method.</summary>
    ByteAddress,

    /// <summary>An intrinsic with out parameters (sincos, modf, frexp).</summary>
    OutIntrinsic,
}

internal sealed class BuiltinCall
{
    public BuiltinKind Kind { get; init; }

    public Intrinsic Ir { get; init; }

    public Opcode Op { get; init; }

    public Opcode TextureOp { get; init; }

    /// <summary>The operation of an atomic call.</summary>
    public AtomicOp Atomic { get; init; }

    public string Name { get; init; } = "";

    public HlslType[] ParamTypes { get; init; } = [];

    public HlslType Result { get; init; } = HlslType.Error;

    /// <summary>Gather component, or the coordinate dimension for texture methods.</summary>
    public int Extra { get; init; }

    /// <summary>For texture methods: whether an offset argument is present, and the index of the first optional argument.</summary>
    public bool HasOffset { get; init; }
}

internal sealed partial class Checker
{
    private enum Cat
    {
        Float,
        FloatToBool,
        NumericKeep,
    }

    private static readonly Dictionary<string, (Intrinsic Ir, int Arity, Cat Cat)> FloatTable = BuildFloatTable();

    private static Dictionary<string, (Intrinsic, int, Cat)> BuildFloatTable()
    {
        var d = new Dictionary<string, (Intrinsic, int, Cat)>(StringComparer.Ordinal);
        void F1(string n, Intrinsic i) => d[n] = (i, 1, Cat.Float);
        F1("acos", Intrinsic.Acos); F1("asin", Intrinsic.Asin); F1("atan", Intrinsic.Atan); F1("ceil", Intrinsic.Ceil);
        F1("cos", Intrinsic.Cos); F1("cosh", Intrinsic.Cosh); F1("degrees", Intrinsic.Degrees); F1("exp", Intrinsic.Exp);
        F1("exp2", Intrinsic.Exp2); F1("floor", Intrinsic.Floor); F1("frac", Intrinsic.Frac); F1("log", Intrinsic.Log);
        F1("log2", Intrinsic.Log2); F1("log10", Intrinsic.Log10); F1("radians", Intrinsic.Radians); F1("round", Intrinsic.Round); F1("rsqrt", Intrinsic.Rsqrt);
        F1("saturate", Intrinsic.Saturate); F1("sin", Intrinsic.Sin); F1("sinh", Intrinsic.Sinh); F1("sqrt", Intrinsic.Sqrt);
        F1("tan", Intrinsic.Tan); F1("tanh", Intrinsic.Tanh); F1("trunc", Intrinsic.Trunc); F1("rcp", Intrinsic.Rcp);
        F1("ddx", Intrinsic.Ddx); F1("ddy", Intrinsic.Ddy); F1("ddx_coarse", Intrinsic.DdxCoarse); F1("ddy_coarse", Intrinsic.DdyCoarse);
        F1("ddx_fine", Intrinsic.DdxFine); F1("ddy_fine", Intrinsic.DdyFine); F1("fwidth", Intrinsic.Fwidth);
        d["isnan"] = (Intrinsic.IsNan, 1, Cat.FloatToBool);
        d["isinf"] = (Intrinsic.IsInf, 1, Cat.FloatToBool);
        d["isfinite"] = (Intrinsic.IsFinite, 1, Cat.FloatToBool);
        d["atan2"] = (Intrinsic.Atan2, 2, Cat.Float);
        d["pow"] = (Intrinsic.Pow, 2, Cat.Float);
        d["step"] = (Intrinsic.Step, 2, Cat.Float);
        d["ldexp"] = (Intrinsic.Ldexp, 2, Cat.Float);
        d["lerp"] = (Intrinsic.Lerp, 3, Cat.Float);
        d["smoothstep"] = (Intrinsic.SmoothStep, 3, Cat.Float);
        d["fma"] = (Intrinsic.Fma, 3, Cat.Float);
        d["abs"] = (Intrinsic.Abs, 1, Cat.NumericKeep);
        d["min"] = (Intrinsic.Min, 2, Cat.NumericKeep);
        d["max"] = (Intrinsic.Max, 2, Cat.NumericKeep);
        d["clamp"] = (Intrinsic.Clamp, 3, Cat.NumericKeep);
        return d;
    }

    private static readonly string[] OtherBuiltins =
    [
        "dot", "length", "distance", "normalize", "cross", "reflect", "refract", "faceforward", "all", "any", "determinant",
        "mul", "transpose", "mad", "sign", "fmod", "asfloat", "asint", "asuint", "asdouble", "asfloat16", "asint16", "asuint16", "clip", "select", "and", "or", "sincos", "modf", "frexp",
        "NonUniformResourceIndex", "countbits", "reversebits", "firstbithigh", "firstbitlow", "f16tof32", "f32tof16", "dot4add_i8packed", "dot4add_u8packed",
    ];

    private static IEnumerable<string> BuiltinNames()
    {
        foreach (var k in FloatTable.Keys)
        {
            yield return k;
        }

        foreach (var k in OtherBuiltins)
        {
            yield return k;
        }
    }

    private HlslType[] CheckArgs(CallExpression c)
    {
        var at = new HlslType[c.Arguments.Count];
        for (int i = 0; i < at.Length; i++)
        {
            var a = c.Arguments[i];
            if (a is InitializerListExpression il)
            {
                Err(SemanticCodes.TypeMismatch, "An initializer list cannot be passed as an argument; build the value with a constructor such as float3(...).", il.Span);
                at[i] = HlslType.Error;
                continue;
            }

            at[i] = CheckExpr(a);
        }

        return at;
    }

    private static bool AnyError(HlslType[] types)
    {
        foreach (var t in types)
        {
            if (t.IsError)
            {
                return true;
            }
        }

        return false;
    }

    private HlslType CheckCall(CallExpression c)
    {
        var info = InfoOf(c);
        if (c.Callee is MemberAccessExpression ma)
        {
            return CheckMethodCall(c, ma, info);
        }

        if (c.Callee is not NameExpression ne)
        {
            CheckExpr(c.Callee);
            CheckArgs(c);
            Err(SemanticCodes.BadOperator, "This expression is not a function and cannot be called.", c.Callee.Span);
            return HlslType.Error;
        }

        string name = ne.Name.Last.Text;
        if (_fn?.Owner is { } owner && _fnScope is not null && ne.Name.Parts.Count == 1 && !ne.Name.IsGlobal
            && _scope.LookupUpTo(name, _fnScope) is null && FindMethodGroup(owner, name, out var holder) is { } mg)
        {
            // A call to a sibling member function: the object is 'this'.
            var memberArgs = CheckArgs(c);
            Expression? recv = null;
            if (_fn.ThisSymbol is not null)
            {
                var self = new ThisExpression(ne.Span);
                CheckExpr(self);
                recv = BuildBaseAccess(self, owner, holder, ne.Span);
            }

            return CallOverloaded(c.Span, name, mg, c.Arguments, memberArgs, info, c.TemplateArguments, recv);
        }

        if (_fn?.Owner is { } thisOwner && _fn.ThisSymbol is not null && ne.Name.Parts.Count == 2 && !ne.Name.IsGlobal
            && _scope.Lookup(ne.Name.Parts[0].Text) is TypeSymbol { Type: StructType qualifier }
            && (ReferenceEquals(thisOwner, qualifier) || thisOwner.IsDerivedFrom(qualifier))
            && FindMethodGroup(qualifier, name, out var qholder) is { } qg)
        {
            // Base::name(...) inside a member function calls that struct's version of the function on this object,
            // even when the derived struct declares a function of the same name that hides it.
            var qargs = CheckArgs(c);
            var self = new ThisExpression(ne.Span);
            CheckExpr(self);
            var qrecv = BuildBaseAccess(self, thisOwner, qholder, ne.Span);
            return CallOverloaded(c.Span, name, qg, c.Arguments, qargs, info, c.TemplateArguments, qrecv);
        }

        if (ne.Name.Parts.Count == 2 && !ne.Name.IsGlobal && _scope.Lookup(ne.Name.Parts[0].Text) is TypeSymbol { Type: CooperativeMatrixType staticOwner })
        {
            return CheckCooperativeStaticByName(c, ne, staticOwner, info);
        }

        var sym = LookupQualified(ne.Name, out _);
        var at = CheckArgs(c);
        if (c.TemplateArguments.Count > 0 && sym is not FunctionGroup)
        {
            Err(SemanticCodes.BadOperator, "'" + ne.Name + "' is not a function template, so it takes no template arguments.", c.Span);
            return HlslType.Error;
        }

        switch (sym)
        {
            case VariableSymbol { Type: StructType callable } when FindMethodGroup(callable, "operator()", out _) is not null:
            {
                CheckExpr(ne);
                var cg = FindMethodGroup(callable, "operator()", out var ch)!;
                var obj = BuildBaseAccess(ne, callable, ch, ne.Span);
                return CallOverloaded(c.Span, "operator()", cg, c.Arguments, at, info, null, obj);
            }

            case FunctionGroup g:
                return CallUser(c, ne, g, at, info);
            case TypeSymbol ts:
                return CheckConstructCore(c.Span, ts.Type is EnumType en ? en.Underlying : ts.Type, c.Arguments, at, info);
            case null when ne.Name.Parts.Count == 1:
                if (TryBuiltin(c, name, at, info, out var result))
                {
                    return result;
                }

                string? hint = Suggest(name, BuiltinNames().Concat2(VisibleValueNames()));
                Err(SemanticCodes.Undeclared, "The function '" + name + "' is not declared." + (hint is null ? " Declare it before this call, or check the spelling." : " Did you mean '" + hint + "'?"), ne.Name.Span);
                return HlslType.Error;
            case null:
                ReportUndeclared(ne.Name);
                return HlslType.Error;
            default:
                Err(SemanticCodes.BadOperator, "'" + ne.Name + "' is a " + Describe(sym) + ", not a function.", ne.Name.Span);
                return HlslType.Error;
        }
    }

    // ------------------------------------------------------------ user functions

    private HlslType CallUser(CallExpression c, NameExpression ne, FunctionGroup g, HlslType[] at, ExprInfo info) =>
        CallOverloaded(c.Span, ne.Name.Last.Text, g, c.Arguments, at, info, c.TemplateArguments, null);

    private static string Signature(FunctionSymbol f)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(f.ReturnType).Append(' ').Append(f.Name).Append('(');
        for (int i = 0; i < f.Params.Count; i++)
        {
            sb.Append(i > 0 ? ", " : "").Append(f.Params[i].Type);
        }

        return sb.Append(')').ToString();
    }

    // ------------------------------------------------------------ constructors

    private HlslType CheckConstruct(ConstructExpression ce)
    {
        var target = ResolveType(ce.ConstructedType);
        var at = new HlslType[ce.Arguments.Count];
        for (int i = 0; i < at.Length; i++)
        {
            at[i] = ce.Arguments[i] is InitializerListExpression ? HlslType.Error : CheckExpr(ce.Arguments[i]);
        }

        if (ce.StaticMember is not null)
        {
            return CheckCooperativeStatic(ce, target, at, InfoOf(ce));
        }

        return CheckConstructCore(ce.Span, target, ce.Arguments, at, InfoOf(ce));
    }

    private HlslType CheckConstructCore(SourceSpan span, HlslType target, IReadOnlyList<Expression> args, HlslType[] at, ExprInfo info)
    {
        info.TargetType = target;
        if (target.IsError || AnyError(at))
        {
            return target;
        }

        if (target is StructType st)
        {
            var memberTypes = LogicalMemberTypes(st);
            if (args.Count != memberTypes.Count)
            {
                Err(SemanticCodes.ArgumentCount, "The struct '" + st.Name + "' has " + Num(memberTypes.Count) + " members but " + Num(args.Count) + " values were given.", span);
                return HlslType.Error;
            }

            for (int i = 0; i < args.Count; i++)
            {
                CheckConvertible(args[i], memberTypes[i]);
            }

            return target;
        }

        if (target.ScalarElement is null)
        {
            Err(SemanticCodes.BadType, "Values of type '" + target + "' cannot be constructed with " + target + "(...).", span);
            return HlslType.Error;
        }

        int need = TypeOps.Count(target);
        int have = 0;
        for (int i = 0; i < at.Length; i++)
        {
            if (at[i].ScalarElement is null || at[i] is StructType)
            {
                Err(SemanticCodes.TypeMismatch, "Cannot use a value of type '" + at[i] + "' to construct '" + target + "'.", args[i].Span);
                return HlslType.Error;
            }

            have += TypeOps.Count(at[i]);
        }

        if (at.Length == 0)
        {
            Err(SemanticCodes.ArgumentCount, "'" + target + "' needs " + Num(need) + " value" + (need == 1 ? "" : "s") + " but none were given.", span);
            return HlslType.Error;
        }

        bool splat = at.Length == 1 && have == 1;
        bool conversion = at.Length == 1 && have >= need;
        if (!splat && !conversion && have != need)
        {
            Err(SemanticCodes.ArgumentCount, "'" + target + "' needs " + Num(need) + " value" + (need == 1 ? "" : "s") + " but the arguments supply " + Num(have) + ".", span);
            return HlslType.Error;
        }

        if (target is ScalarType ts && args.Count == 1 && IsConstScalar(args[0], out var cv))
        {
            info.Const = cv.ConvertTo(ts);
        }

        return target;
    }

    // ------------------------------------------------------------ built-in functions

    /// <summary>Combines argument types component-wise: the common shape and scalar type, or null after reporting.</summary>
    private HlslType? Unify(CallExpression c, string name, HlslType[] at, bool floatOnly, int[]? indexes = null)
    {
        HlslType? shape = null;
        ScalarType? scalar = null;
        int n = indexes?.Length ?? at.Length;
        for (int k = 0; k < n; k++)
        {
            int i = indexes?[k] ?? k;
            var s = at[i].ScalarElement;
            if (s is null)
            {
                Err(SemanticCodes.TypeMismatch, "Argument " + Num(i + 1) + " of '" + name + "' must be a number, vector or matrix, not '" + at[i] + "'.", c.Arguments[i].Span);
                return null;
            }

            s = TypeOps.ArithmeticScalar(s);
            shape = shape is null ? at[i] : CombineShape(shape, at[i], c.Arguments[i].Span, true);
            if (shape is null)
            {
                Err(SemanticCodes.TypeMismatch, "The arguments of '" + name + "' have sizes that do not match.", c.Span);
                return null;
            }

            scalar = scalar is null ? s : TypeOps.Common(scalar, s);
        }

        if (floatOnly && !scalar!.IsFloatingPoint)
        {
            scalar = ScalarType.Float;
        }

        return TypeOps.Reshape(shape!, scalar!);
    }

    /// <summary>
    /// DXC defines most math intrinsics for float only: a double argument is converted to float, the function runs in float, and the
    /// result is float. Native double forms are limited to arithmetic, comparison, min, max, clamp, saturate, abs, sign, fma, mad, rcp
    /// and dot. The warning names the narrowing so a shader that wanted double precision knows.
    /// </summary>
    private HlslType NarrowDouble(CallExpression c, string name, HlslType u)
    {
        if (u.ScalarElement is not { ScalarKind: ScalarKind.Double })
        {
            return u;
        }

        Warn(SemanticCodes.DoubleNarrowed, "'" + name + "' has no double version: the argument is converted to float, so the result has float precision. Use +, -, *, /, min, max, abs, clamp or fma to keep double precision.", c.Span);
        return TypeOps.Reshape(u, ScalarType.Float);
    }

    private static HlslType[] Fill(HlslType t, int n)
    {
        var a = new HlslType[n];
        Array.Fill(a, t);
        return a;
    }

    private bool ArityOk(CallExpression c, string name, int expected)
    {
        if (c.Arguments.Count == expected)
        {
            return true;
        }

        Err(SemanticCodes.ArgumentCount, "The function '" + name + "' expects " + Num(expected) + " argument" + (expected == 1 ? "" : "s") + " but the call passes " + Num(c.Arguments.Count) + ".", c.Span);
        return false;
    }

    private bool TryBuiltin(CallExpression c, string name, HlslType[] at, ExprInfo info, out HlslType result)
    {
        result = HlslType.Error;
        if (FloatTable.TryGetValue(name, out var entry))
        {
            if (!ArityOk(c, name, entry.Arity) || AnyError(at))
            {
                return true;
            }

            var u = Unify(c, name, at, entry.Cat != Cat.NumericKeep);
            if (u is null)
            {
                return true;
            }

            if (entry.Cat != Cat.NumericKeep && name is not ("saturate" or "rcp" or "fma"))
            {
                u = NarrowDouble(c, name, u);
            }

            info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = entry.Ir, Name = name, ParamTypes = Fill(u, entry.Arity), Result = entry.Cat == Cat.FloatToBool ? TypeOps.Reshape(u, ScalarType.Bool) : u };
            result = info.Builtin.Result;
            return true;
        }

        if (TryComputeBuiltin(c, name, at, info, out result))
        {
            return true;
        }

        switch (name)
        {
            case "fmod":
            {
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true);
                if (u is null)
                {
                    return true;
                }

                u = NarrowDouble(c, name, u);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Op, Op = Opcode.Rem, Name = name, ParamTypes = Fill(u, 2), Result = u };
                result = u;
                return true;
            }

            case "and" or "or":
            {
                // HLSL 2021: component-wise && and || on bool scalars, vectors and matrices (both operands always evaluate).
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, false);
                if (u is null)
                {
                    return true;
                }

                u = TypeOps.Reshape(u, ScalarType.Bool);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Op, Op = name == "and" ? Opcode.LogicalAnd : Opcode.LogicalOr, Name = name, ParamTypes = Fill(u, 2), Result = u };
                result = u;
                return true;
            }

            case "mad":
            {
                if (!ArityOk(c, name, 3) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, false);
                if (u is null)
                {
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Mad, Name = name, ParamTypes = Fill(u, 3), Result = u };
                result = u;
                return true;
            }

            case "sign":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, false);
                if (u is null)
                {
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Sign, Ir = Intrinsic.Sign, Name = name, ParamTypes = [u], Result = TypeOps.Reshape(u, ScalarType.Int) };
                result = info.Builtin.Result;
                return true;
            }

            case "dot" or "distance":
            {
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, name == "distance");
                if (u is null)
                {
                    return true;
                }

                if (u is MatrixType)
                {
                    Err(SemanticCodes.TypeMismatch, "'" + name + "' needs vectors or scalars, not matrices.", c.Span);
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = name == "dot" ? Intrinsic.Dot : Intrinsic.Distance, Name = name, ParamTypes = Fill(u, 2), Result = u.ScalarElement! };
                result = info.Builtin.Result;
                return true;
            }

            case "length" or "normalize":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true);
                if (u is null)
                {
                    return true;
                }

                if (u is MatrixType)
                {
                    Err(SemanticCodes.TypeMismatch, "'" + name + "' needs a vector or scalar, not a matrix.", c.Span);
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = name == "length" ? Intrinsic.Length : Intrinsic.Normalize, Name = name, ParamTypes = [u], Result = name == "length" ? u.ScalarElement! : u };
                result = info.Builtin.Result;
                return true;
            }

            case "cross":
            {
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true);
                if (u is not VectorType { Count: 3 })
                {
                    if (u is not null)
                    {
                        Err(SemanticCodes.TypeMismatch, "'cross' needs two float3 arguments.", c.Span);
                    }

                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = Intrinsic.Cross, Name = name, ParamTypes = Fill(u, 2), Result = u };
                result = u;
                return true;
            }

            case "reflect":
            {
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true);
                if (u is null)
                {
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = Intrinsic.Reflect, Name = name, ParamTypes = Fill(u, 2), Result = u };
                result = u;
                return true;
            }

            case "refract":
            {
                if (!ArityOk(c, name, 3) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true, [0, 1]);
                if (u is null)
                {
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = Intrinsic.Refract, Name = name, ParamTypes = [u, u, u.ScalarElement!], Result = u };
                result = u;
                return true;
            }

            case "all" or "any":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                if (at[0].ScalarElement is null)
                {
                    Err(SemanticCodes.TypeMismatch, "Argument 1 of '" + name + "' must be a number or vector, not '" + at[0] + "'.", c.Arguments[0].Span);
                    return true;
                }

                var pt = TypeOps.Reshape(at[0], ScalarType.Bool);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = name == "all" ? Intrinsic.All : Intrinsic.Any, Name = name, ParamTypes = [pt], Result = ScalarType.Bool };
                result = ScalarType.Bool;
                return true;
            }

            case "determinant":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                if (at[0] is not MatrixType { Rows: var r, Columns: var cc } m || r != cc)
                {
                    Err(SemanticCodes.TypeMismatch, "'determinant' needs a square matrix.", c.Span);
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = Intrinsic.Determinant, Name = name, ParamTypes = [m], Result = m.Element };
                result = m.Element;
                return true;
            }

            case "transpose":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                if (at[0] is not MatrixType m)
                {
                    Err(SemanticCodes.TypeMismatch, "'transpose' needs a matrix.", c.Span);
                    return true;
                }

                result = HlslType.Matrix(m.Element, m.Columns, m.Rows);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Transpose, Name = name, ParamTypes = [m], Result = result };
                return true;
            }

            case "mul":
                if (ArityOk(c, name, 2) && !AnyError(at))
                {
                    result = CheckMul(c, at, info);
                }

                return true;
            case "asdouble":
            {
                if (!ArityOk(c, name, 2) || AnyError(at))
                {
                    return true;
                }

                var lo = at[0].ScalarElement;
                var hi = at[1].ScalarElement;
                if (lo is null || hi is null || at[0] is MatrixType || at[1] is MatrixType || !lo.IsInteger || !hi.IsInteger || TypeOps.BitWidth(lo) != 32 || TypeOps.BitWidth(hi) != 32
                    || !TypeOps.SameShape(at[0], at[1]) || at[0] is VectorType { Count: var lc } && at[1] is VectorType { Count: var hc } && lc != hc)
                {
                    Err(SemanticCodes.TypeMismatch, "'asdouble' joins two 32-bit unsigned integers (uint or vectors of the same size) into a double; the arguments are '" + at[0] + "' and '" + at[1] + "'.", c.Span);
                    return true;
                }

                var wordType = TypeOps.Reshape(at[0], ScalarType.UInt);
                result = TypeOps.Reshape(at[0], ScalarType.Double);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.JoinDouble, Name = name, ParamTypes = [wordType, wordType], Result = result };
                return true;
            }

            case "asfloat16" or "asint16" or "asuint16":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                var s16 = at[0].ScalarElement;
                if (s16 is null || at[0] is MatrixType || TypeOps.BitWidth(s16) != 16)
                {
                    Err(SemanticCodes.TypeMismatch, "'" + name + "' reinterprets 16-bit values (half, int16_t, uint16_t), not '" + at[0] + "'. Compile with 16-bit types enabled (-enable-16bit-types).", c.Arguments[0].Span);
                    return true;
                }

                var to16 = name == "asfloat16" ? ScalarType.Half : name == "asint16" ? ScalarType.Get(ScalarKind.Int16) : ScalarType.Get(ScalarKind.UInt16);
                result = TypeOps.Reshape(at[0], to16);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.AsType, Name = name, ParamTypes = [at[0]], Result = result };
                return true;
            }

            case "asuint" when c.Arguments.Count == 3:
            {
                if (AnyError(at))
                {
                    return true;
                }

                var ds = at[0].ScalarElement;
                if (ds is null || ds.ScalarKind != ScalarKind.Double || at[0] is MatrixType)
                {
                    Err(SemanticCodes.TypeMismatch, "The three-argument form of 'asuint' splits a double (or a double vector) into low and high words; the first argument is '" + at[0] + "'.", c.Arguments[0].Span);
                    return true;
                }

                var wordType = TypeOps.Reshape(at[0], ScalarType.UInt);
                for (int i = 1; i < 3; i++)
                {
                    string why = WriteBlocker(c.Arguments[i]);
                    if (why.Length > 0)
                    {
                        Err(SemanticCodes.NotAssignable, "Argument " + Num(i + 1) + " of 'asuint' receives a result and must be a variable: " + why, c.Arguments[i].Span);
                        return true;
                    }
                }

                result = HlslType.Void;
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.SplitDouble, Name = name, ParamTypes = [at[0], wordType, wordType], Result = result };
                return true;
            }

            case "asfloat" or "asint" or "asuint":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                var s = at[0].ScalarElement;
                if (s is null || TypeOps.BitWidth(s) != 32 || s.ScalarKind == ScalarKind.Bool)
                {
                    Err(SemanticCodes.TypeMismatch, "'" + name + "' reinterprets 32-bit numbers, not '" + at[0] + "'.", c.Arguments[0].Span);
                    return true;
                }

                var to = name == "asfloat" ? ScalarType.Float : name == "asint" ? ScalarType.Int : ScalarType.UInt;
                result = TypeOps.Reshape(at[0], to);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.AsType, Name = name, ParamTypes = [at[0]], Result = result };
                return true;
            }

            case "clip":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                if (at[0].ScalarElement is null)
                {
                    Err(SemanticCodes.TypeMismatch, "'clip' needs a number or vector.", c.Arguments[0].Span);
                    return true;
                }

                var pt = TypeOps.Reshape(at[0], ScalarType.Float);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Clip, Name = name, ParamTypes = [pt], Result = HlslType.Void };
                result = HlslType.Void;
                if (_fn is not null)
                {
                    _fn.Discards = true;
                    _fn.DiscardSpan ??= c.Span;
                    _fn.DiscardName = "clip";
                }

                return true;
            }

            case "select":
            {
                if (!ArityOk(c, name, 3) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, false, [1, 2]);
                if (u is null)
                {
                    return true;
                }

                if (at[0].ScalarElement is null || !(at[0] is ScalarType || TypeOps.SameShape(at[0], u)))
                {
                    Err(SemanticCodes.TypeMismatch, "The condition of 'select' must be a scalar or have the same size as the values.", c.Arguments[0].Span);
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Select, Name = name, ParamTypes = [TypeOps.Reshape(at[0], ScalarType.Bool), u, u], Result = u };
                result = u;
                return true;
            }

            case "faceforward":
            {
                if (!ArityOk(c, name, 3) || AnyError(at))
                {
                    return true;
                }

                var u = Unify(c, name, at, true);
                if (u is null)
                {
                    return true;
                }

                if (u is MatrixType)
                {
                    Err(SemanticCodes.TypeMismatch, "'faceforward' needs scalars or vectors, not matrices.", c.Span);
                    return true;
                }

                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = Intrinsic.FaceForward, Name = name, ParamTypes = Fill(u, 3), Result = u };
                result = u;
                return true;
            }

            case "f32tof16" or "f16tof32":
            {
                if (!ArityOk(c, name, 1) || AnyError(at))
                {
                    return true;
                }

                if (at[0] is not (ScalarType or VectorType))
                {
                    Err(SemanticCodes.TypeMismatch, "'" + name + "' needs a scalar or vector, not '" + at[0] + "'.", c.Arguments[0].Span);
                    return true;
                }

                // f32tof16 returns the half's bits in the low 16 bits of a uint; f16tof32 reads them back.
                bool pack = name == "f32tof16";
                var from = TypeOps.Reshape(at[0], pack ? ScalarType.Float : ScalarType.UInt);
                var to = TypeOps.Reshape(at[0], pack ? ScalarType.UInt : ScalarType.Float);
                info.Builtin = new BuiltinCall { Kind = BuiltinKind.Intrinsic, Ir = pack ? Intrinsic.PackHalf : Intrinsic.UnpackHalf, Name = name, ParamTypes = [from], Result = to };
                result = to;
                return true;
            }

            case "noise" or "lit" or "dst" or "msad4" or "D3DCOLORtoUBYTE4" or "abort" or "errorf" or "printf":
                Err(SemanticCodes.Unsupported, "The intrinsic '" + name + "' is not supported yet.", c.Span);
                return true;
            default:
                if (TryWaveBuiltin(c, name, at, info, out result))
                {
                    return true;
                }

                if (name.StartsWith("Interlocked", StringComparison.Ordinal))
                {
                    Err(SemanticCodes.Unsupported, "The intrinsic '" + name + "' is not supported yet.", c.Span);
                    return true;
                }

                return false;
        }
    }

    private HlslType CheckMul(CallExpression c, HlslType[] at, ExprInfo info)
    {
        var a = at[0];
        var b = at[1];
        if (a.ScalarElement is null || b.ScalarElement is null)
        {
            Err(SemanticCodes.TypeMismatch, "'mul' needs numbers, vectors or matrices, not '" + a + "' and '" + b + "'.", c.Span);
            return HlslType.Error;
        }

        var sc = TypeOps.Common(TypeOps.ArithmeticScalar(a.ScalarElement), TypeOps.ArithmeticScalar(b.ScalarElement));
        if (!sc.IsFloatingPoint)
        {
            // Integer products are allowed for scalar and component-wise cases only; keep the exact types.
            if (a is MatrixType || b is MatrixType)
            {
                sc = ScalarType.Float;
            }
        }

        HlslType result;
        HlslType pa = TypeOps.Reshape(a, sc);
        HlslType pb = TypeOps.Reshape(b, sc);
        switch (a, b)
        {
            case (ScalarType, _):
                result = pb;
                break;
            case (_, ScalarType):
                result = pa;
                break;
            case (VectorType va, VectorType vb):
                if (va.Count != vb.Count)
                {
                    Err(SemanticCodes.TypeMismatch, "'mul' of two vectors needs equal sizes, not '" + a + "' and '" + b + "'.", c.Span);
                    return HlslType.Error;
                }

                result = sc;
                break;
            case (MatrixType ma, VectorType vb):
                if (ma.Columns != vb.Count)
                {
                    Err(SemanticCodes.TypeMismatch, "mul(" + a + ", " + b + ") does not multiply: the matrix has " + Num(ma.Columns) + " columns but the vector has " + Num(vb.Count) + " components.", c.Span);
                    return HlslType.Error;
                }

                result = HlslType.Vector(sc, ma.Rows);
                break;
            case (VectorType va, MatrixType mb):
                if (mb.Rows != va.Count)
                {
                    Err(SemanticCodes.TypeMismatch, "mul(" + a + ", " + b + ") does not multiply: the vector has " + Num(va.Count) + " components but the matrix has " + Num(mb.Rows) + " rows.", c.Span);
                    return HlslType.Error;
                }

                result = HlslType.Vector(sc, mb.Columns);
                break;
            case (MatrixType ma, MatrixType mb):
                if (ma.Columns != mb.Rows)
                {
                    Err(SemanticCodes.TypeMismatch, "mul(" + a + ", " + b + ") does not multiply: the first matrix has " + Num(ma.Columns) + " columns but the second has " + Num(mb.Rows) + " rows.", c.Span);
                    return HlslType.Error;
                }

                result = HlslType.Matrix(sc, ma.Rows, mb.Columns);
                break;
            default:
                return HlslType.Error;
        }

        info.Builtin = new BuiltinCall { Kind = BuiltinKind.Mul, Name = "mul", ParamTypes = [pa, pb], Result = result };
        return result;
    }
}

internal static class EnumerableExtensions
{
    public static IEnumerable<string> Concat2(this IEnumerable<string> a, IEnumerable<string> b)
    {
        foreach (var x in a)
        {
            yield return x;
        }

        foreach (var x in b)
        {
            yield return x;
        }
    }
}
