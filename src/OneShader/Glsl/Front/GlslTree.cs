using System.Collections.Generic;

namespace OneShader.Glsl;

// The typed tree the front end hands to lowering. It exists only for a shader without errors, so
// there are no error types in it and every rule of the language has been checked. GLSL ES has no
// implicit conversions: every conversion is a constructor. Every constant expression has already
// been replaced by a GlslConstantExpr.

internal enum GlslStorage
{
    /// <summary>A variable inside a function.</summary>
    Local,

    /// <summary>A global without a storage qualifier.</summary>
    Global,

    /// <summary>A <c>const</c> variable. Uses of it are already constants; it only needs storage when indexed dynamically.</summary>
    Const,

    ParameterIn,
    ParameterOut,
    ParameterInOut,

    /// <summary><c>attribute</c>, or <c>in</c> in a 3.00 vertex shader.</summary>
    Attribute,

    /// <summary><c>varying</c>, or <c>out</c> of a vertex shader and <c>in</c> of a fragment shader.</summary>
    Varying,

    /// <summary><c>out</c> of a 3.00 fragment shader.</summary>
    FragmentOutput,

    /// <summary>A uniform of the default block, samplers included.</summary>
    Uniform,

    /// <summary>A <c>gl_</c> variable; see <see cref="GlslVariable.BuiltIn"/>.</summary>
    BuiltIn,
}

internal enum GlslBuiltInVariable
{
    None,
    Position,
    PointSize,
    VertexId,
    InstanceId,
    FragCoord,
    FrontFacing,
    PointCoord,
    FragColor,

    /// <summary>An array of vec4 with <c>gl_MaxDrawBuffers</c> elements (1 without <c>WEBGL_draw_buffers</c>).</summary>
    FragData,

    /// <summary><c>gl_FragDepth</c> or <c>gl_FragDepthEXT</c>.</summary>
    FragDepth,

    /// <summary>The <c>gl_DepthRange</c> uniform, a struct of near, far and diff.</summary>
    DepthRange,
}

internal enum GlslInterpolation
{
    Smooth,
    Flat,
}

/// <summary>A declared name that holds a value. Compared by reference.</summary>
internal sealed class GlslVariable(string name, GlslType type, GlslStorage storage, int line)
{
    public string Name { get; } = name;

    public GlslType Type { get; set; } = type;

    public GlslStorage Storage { get; } = storage;

    public int Line { get; } = line;

    public GlslPrecision Precision { get; set; }

    public GlslBuiltInVariable BuiltIn { get; set; }

    public GlslInterpolation Interpolation { get; set; }

    public bool IsCentroid { get; set; }

    public bool IsInvariant { get; set; }

    /// <summary><c>layout(location = N)</c> of an attribute or fragment output; -1 without one.</summary>
    public int Location { get; set; } = -1;

    /// <summary>A <c>const in</c> parameter or a <c>const</c> variable.</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>The value of a <see cref="GlslStorage.Const"/> variable.</summary>
    public uint[]? ConstantValue { get; set; }

    /// <summary>The name appears in an expression somewhere in the shader (static use).</summary>
    public bool IsUsed { get; set; }

    /// <summary>Something assigns to it, by assignment, increment or as an out argument.</summary>
    public bool IsWritten { get; set; }

    public override string ToString() => Name;
}

/// <summary>A named uniform block of a 3.00 shader. Every block has the std140 layout.</summary>
internal sealed class GlslBlock(string name, string instanceName, IReadOnlyList<GlslBlockMember> members, int arraySize, int line)
{
    /// <summary>The block name, which is how the application and the other stage know it.</summary>
    public string Name { get; } = name;

    /// <summary>Empty when the members are global names.</summary>
    public string InstanceName { get; } = instanceName;

    public IReadOnlyList<GlslBlockMember> Members { get; } = members;

    /// <summary>Number of blocks for an instance array, 0 for a single block.</summary>
    public int ArraySize { get; } = arraySize;

    public int Line { get; } = line;

    public bool IsUsed { get; set; }
}

internal sealed record GlslBlockMember(string Name, GlslType Type, GlslPrecision Precision, bool RowMajor);

internal sealed class GlslFunction(string name, GlslType returnType, IReadOnlyList<GlslVariable> parameters, int line)
{
    public string Name { get; } = name;

    public GlslType ReturnType { get; } = returnType;

    public GlslPrecision ReturnPrecision { get; set; }

    /// <summary>The parameters of the definition once there is one.</summary>
    public IReadOnlyList<GlslVariable> Parameters { get; set; } = parameters;

    public int Line { get; set; } = line;

    /// <summary>Set for every function in <see cref="GlslUnit.Functions"/>.</summary>
    public GlslBlockStmt? Body { get; set; }

    /// <summary>The functions its body calls, without repeats.</summary>
    public List<GlslFunction> Callees { get; } = [];

    public override string ToString() => Name;
}

/// <summary>A global declaration with its initializer, in source order.</summary>
internal sealed record GlslGlobal(GlslVariable Variable, GlslExpr? Initializer);

/// <summary>One checked shader.</summary>
internal sealed class GlslUnit
{
    /// <summary>100 or 300.</summary>
    public required int Version { get; init; }

    public required ShaderStage Stage { get; init; }

    /// <summary>
    /// Every global variable the shader declares (attributes, varyings, outputs, uniforms, plain
    /// globals and constants), then nothing else, in source order.
    /// </summary>
    public required IReadOnlyList<GlslGlobal> Globals { get; init; }

    /// <summary>The <c>gl_</c> variables the shader refers to, in the order of first use.</summary>
    public required IReadOnlyList<GlslVariable> BuiltIns { get; init; }

    public required IReadOnlyList<GlslBlock> Blocks { get; init; }

    /// <summary>The defined functions reachable from <see cref="Main"/>, every callee before its callers.</summary>
    public required IReadOnlyList<GlslFunction> Functions { get; init; }

    public required GlslFunction Main { get; init; }

    /// <summary>The extensions switched on with <c>#extension</c>, by name.</summary>
    public required IReadOnlyList<string> Extensions { get; init; }

    /// <summary><c>#pragma STDGL invariant(all)</c>.</summary>
    public bool InvariantAll { get; init; }

    /// <summary>The shader has a <c>discard</c>.</summary>
    public bool UsesDiscard { get; init; }
}

internal abstract class GlslExpr(GlslType type, int line)
{
    public GlslType Type { get; } = type;

    public int Line { get; } = line;

    /// <summary>Height of this subtree; the front end limits it, so that the tree can be walked by recursion.</summary>
    public int Depth { get; set; } = 1;
}

/// <summary>
/// A constant of any type except samplers. <see cref="Bits"/> holds <c>Type.ComponentCount</c>
/// 32-bit values: float bits, two's complement integers, or 0/1 for bools; matrices column by
/// column, struct fields and array elements in order.
/// </summary>
internal sealed class GlslConstantExpr(GlslType type, uint[] bits, int line) : GlslExpr(type, line)
{
    public uint[] Bits { get; } = bits;
}

internal sealed class GlslVariableExpr(GlslVariable variable, int line) : GlslExpr(variable.Type, line)
{
    public GlslVariable Variable { get; } = variable;
}

/// <summary>A member of a uniform block. <see cref="InstanceIndex"/> is set for an instance array.</summary>
internal sealed class GlslBlockMemberExpr(GlslBlock block, GlslExpr? instanceIndex, int member, int line)
    : GlslExpr(block.Members[member].Type, line)
{
    public GlslBlock Block { get; } = block;

    public GlslExpr? InstanceIndex { get; } = instanceIndex;

    public int Member { get; } = member;
}

internal sealed class GlslFieldExpr(GlslExpr target, int field, int line)
    : GlslExpr(target.Type.Struct!.Fields[field].Type, line)
{
    public GlslExpr Target { get; } = target;

    public int Field { get; } = field;
}

/// <summary>A selection of components of a vector (or of a scalar is not allowed). One component gives a scalar.</summary>
internal sealed class GlslSwizzleExpr(GlslExpr target, int[] components, int line)
    : GlslExpr(GlslType.Vector(target.Type.Basic, components.Length), line)
{
    public GlslExpr Target { get; } = target;

    public int[] Components { get; } = components;
}

/// <summary>
/// An element of an array, a component of a vector or a column of a matrix. A constant index has
/// been checked to be in range; lowering keeps any other index in range.
/// </summary>
internal sealed class GlslIndexExpr(GlslType type, GlslExpr target, GlslExpr index, int line) : GlslExpr(type, line)
{
    public GlslExpr Target { get; } = target;

    public GlslExpr Index { get; } = index;
}

internal enum GlslUnaryOp
{
    Negate,

    /// <summary><c>!</c> on a bool.</summary>
    Not,
    BitNot,

    /// <summary>The operand of the four step operators is an l-value.</summary>
    PreIncrement,
    PreDecrement,
    PostIncrement,
    PostDecrement,
}

internal sealed class GlslUnaryExpr(GlslUnaryOp op, GlslExpr operand, int line) : GlslExpr(operand.Type, line)
{
    public GlslUnaryOp Op { get; } = op;

    public GlslExpr Operand { get; } = operand;
}

internal enum GlslBinaryOp
{
    Add,
    Subtract,

    /// <summary>
    /// Linear algebra when one side is a matrix and the other a matrix or vector; otherwise by
    /// component, with a scalar applied to every component.
    /// </summary>
    Multiply,
    Divide,
    Remainder,
    ShiftLeft,
    ShiftRight,
    BitAnd,
    BitOr,
    BitXor,

    /// <summary>The right side is evaluated only when the left is true.</summary>
    LogicalAnd,

    /// <summary>The right side is evaluated only when the left is false.</summary>
    LogicalOr,
    LogicalXor,

    /// <summary>Compares whole values of any type, giving one bool.</summary>
    Equal,
    NotEqual,
    Less,
    Greater,
    LessEqual,
    GreaterEqual,
}

internal sealed class GlslBinaryExpr(GlslType type, GlslBinaryOp op, GlslExpr left, GlslExpr right, int line)
    : GlslExpr(type, line)
{
    public GlslBinaryOp Op { get; } = op;

    public GlslExpr Left { get; } = left;

    public GlslExpr Right { get; } = right;
}

/// <summary>
/// <c>target = value</c>, or with <see cref="Op"/> the compound form, which evaluates the target's
/// indices once. The result is the value stored.
/// </summary>
internal sealed class GlslAssignExpr(GlslBinaryOp? op, GlslExpr target, GlslExpr value, int line)
    : GlslExpr(target.Type, line)
{
    public GlslBinaryOp? Op { get; } = op;

    /// <summary>A chain of swizzles, indices and fields on a variable.</summary>
    public GlslExpr Target { get; } = target;

    public GlslExpr Value { get; } = value;
}

internal sealed class GlslConditionalExpr(GlslExpr condition, GlslExpr whenTrue, GlslExpr whenFalse, int line)
    : GlslExpr(whenTrue.Type, line)
{
    public GlslExpr Condition { get; } = condition;

    public GlslExpr WhenTrue { get; } = whenTrue;

    public GlslExpr WhenFalse { get; } = whenFalse;
}

internal sealed class GlslCommaExpr(GlslExpr left, GlslExpr right, int line) : GlslExpr(right.Type, line)
{
    public GlslExpr Left { get; } = left;

    public GlslExpr Right { get; } = right;
}

/// <summary>A call of a function the shader defines. Arguments of out and inout parameters are l-values.</summary>
internal sealed class GlslCallExpr(GlslFunction function, IReadOnlyList<GlslExpr> arguments, int line)
    : GlslExpr(function.ReturnType, line)
{
    public GlslFunction Function { get; } = function;

    public IReadOnlyList<GlslExpr> Arguments { get; } = arguments;
}

/// <summary>
/// The built-in functions that are not texture lookups, with the meaning and argument order GLSL
/// gives them. Argument types tell the overload, including scalar second arguments such as
/// <c>max(vec3, float)</c>.
/// </summary>
internal enum GlslBuiltInFunction
{
    Radians, Degrees, Sin, Cos, Tan, Asin, Acos,

    /// <summary>One argument, or two as <c>atan(y, x)</c>.</summary>
    Atan,
    Sinh, Cosh, Tanh, Asinh, Acosh, Atanh,
    Pow, Exp, Log, Exp2, Log2, Sqrt, InverseSqrt,
    Abs, Sign, Floor, Trunc, Round, RoundEven, Ceil, Fract,
    Mod,

    /// <summary>The second argument is an out l-value.</summary>
    Modf,
    Min, Max, Clamp,

    /// <summary>The third argument may be bool or bvec, selecting the second where true.</summary>
    Mix,
    Step, SmoothStep, IsNan, IsInf,
    FloatBitsToInt, FloatBitsToUint, IntBitsToFloat, UintBitsToFloat,
    PackSnorm2x16, UnpackSnorm2x16, PackUnorm2x16, UnpackUnorm2x16, PackHalf2x16, UnpackHalf2x16,
    Length, Distance, Dot, Cross, Normalize, FaceForward, Reflect, Refract,
    MatrixCompMult, OuterProduct, Transpose, Determinant, Inverse,
    LessThan, LessThanEqual, GreaterThan, GreaterThanEqual, Equal, NotEqual, Any, All, Not,
    Dfdx, Dfdy, Fwidth,
}

internal sealed class GlslBuiltInCallExpr(
    GlslType type, GlslBuiltInFunction function, IReadOnlyList<GlslExpr> arguments, int line) : GlslExpr(type, line)
{
    public GlslBuiltInFunction Function { get; } = function;

    public IReadOnlyList<GlslExpr> Arguments { get; } = arguments;
}

internal enum GlslTextureOp
{
    /// <summary>Level of detail from the derivatives (the base level in a vertex shader), plus <see cref="GlslTextureExpr.Bias"/>.</summary>
    Sample,

    /// <summary>The level is <see cref="GlslTextureExpr.Lod"/>.</summary>
    SampleLod,

    /// <summary>Explicit derivatives.</summary>
    SampleGrad,

    /// <summary><c>texelFetch</c>: integer texel coordinates and level.</summary>
    Fetch,

    /// <summary><c>textureSize</c>: only <see cref="GlslTextureExpr.Lod"/> is set.</summary>
    Size,
}

/// <summary>
/// Every texture built-in of both versions and their extensions. <see cref="Coordinate"/> is the
/// argument as written: for a shadow sampler the reference value is its component after the
/// coordinates (z for 2D, w for cube and 2D array; a projective 2D shadow lookup has it in z), and
/// for a projective lookup everything is first divided by its last component.
/// </summary>
internal sealed class GlslTextureExpr(GlslType type, GlslTextureOp op, GlslExpr sampler, int line) : GlslExpr(type, line)
{
    public GlslTextureOp Op { get; } = op;

    /// <summary>
    /// The sampler operand: a variable, or index and field expressions on a uniform (or an in
    /// parameter of sampler type).
    /// </summary>
    public GlslExpr Sampler { get; } = sampler;

    public GlslExpr? Coordinate { get; init; }

    public bool IsProjective { get; init; }

    public GlslExpr? Bias { get; init; }

    public GlslExpr? Lod { get; init; }

    public GlslExpr? DerivativeX { get; init; }

    public GlslExpr? DerivativeY { get; init; }

    /// <summary>A constant <c>ivec2</c> or <c>ivec3</c> texel offset.</summary>
    public GlslExpr? Offset { get; init; }
}

/// <summary>
/// A constructor, with GLSL's rules read off the types: a scalar, vector or matrix from any mix of
/// scalars, vectors and matrices (one scalar fills a vector or a matrix diagonal; a matrix from a
/// matrix copies the overlap over the identity; otherwise components are taken in order), or a
/// struct or array from its fields or elements.
/// </summary>
internal sealed class GlslConstructorExpr(GlslType type, IReadOnlyList<GlslExpr> arguments, int line) : GlslExpr(type, line)
{
    public IReadOnlyList<GlslExpr> Arguments { get; } = arguments;
}

internal abstract class GlslStmt(int line)
{
    public int Line { get; } = line;
}

internal sealed class GlslBlockStmt(IReadOnlyList<GlslStmt> statements, int line) : GlslStmt(line)
{
    public IReadOnlyList<GlslStmt> Statements { get; } = statements;
}

/// <summary>One declarator of a local declaration. Without an initializer the variable starts as zero.</summary>
internal sealed class GlslDeclarationStmt(GlslVariable variable, GlslExpr? initializer, int line) : GlslStmt(line)
{
    public GlslVariable Variable { get; } = variable;

    public GlslExpr? Initializer { get; } = initializer;
}

internal sealed class GlslExpressionStmt(GlslExpr expression, int line) : GlslStmt(line)
{
    public GlslExpr Expression { get; } = expression;
}

internal sealed class GlslIfStmt(GlslExpr condition, GlslStmt then, GlslStmt? otherwise, int line) : GlslStmt(line)
{
    public GlslExpr Condition { get; } = condition;

    public GlslStmt Then { get; } = then;

    public GlslStmt? Else { get; } = otherwise;
}

/// <summary>
/// <c>for</c> and <c>while</c>. A missing condition is true. A condition that declares a variable
/// arrives as a declaration and a conditional break at the start of the body.
/// </summary>
internal sealed class GlslForStmt(GlslStmt? initializer, GlslExpr? condition, GlslExpr? step, GlslStmt body, int line)
    : GlslStmt(line)
{
    /// <summary>A declaration, an expression statement, or a block of declarations.</summary>
    public GlslStmt? Initializer { get; } = initializer;

    public GlslExpr? Condition { get; } = condition;

    public GlslExpr? Step { get; } = step;

    public GlslStmt Body { get; } = body;

    /// <summary>The step calls a function of the shader.</summary>
    public bool StepCalls { get; init; }
}

internal sealed class GlslDoStmt(GlslStmt body, GlslExpr condition, int line) : GlslStmt(line)
{
    public GlslStmt Body { get; } = body;

    public GlslExpr Condition { get; } = condition;

    /// <summary>The condition calls a function of the shader.</summary>
    public bool ConditionCalls { get; init; }
}

/// <summary>The sections run in order; one without a break falls into the next.</summary>
internal sealed class GlslSwitchStmt(GlslExpr selector, IReadOnlyList<GlslSwitchSection> sections, int line) : GlslStmt(line)
{
    public GlslExpr Selector { get; } = selector;

    public IReadOnlyList<GlslSwitchSection> Sections { get; } = sections;
}

/// <summary>Consecutive labels and the statements after them.</summary>
internal sealed record GlslSwitchSection(IReadOnlyList<uint> Values, bool IsDefault, IReadOnlyList<GlslStmt> Statements);

internal sealed class GlslBreakStmt(int line) : GlslStmt(line);

internal sealed class GlslContinueStmt(int line) : GlslStmt(line);

internal sealed class GlslDiscardStmt(int line) : GlslStmt(line);

internal sealed class GlslReturnStmt(GlslExpr? value, int line) : GlslStmt(line)
{
    public GlslExpr? Value { get; } = value;
}
