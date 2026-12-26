using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace OneShader.Glsl;

/// <summary>The type of an attribute, uniform, varying or fragment output. The values are the OpenGL ES type constants.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public enum GlslDataType
{
    /// <summary>No type.</summary>
    None = 0,

    /// <summary><c>int</c>.</summary>
    Int = 0x1404,

    /// <summary><c>uint</c>.</summary>
    UInt = 0x1405,

    /// <summary><c>float</c>.</summary>
    Float = 0x1406,

    /// <summary><c>vec2</c>.</summary>
    FloatVec2 = 0x8B50,

    /// <summary><c>vec3</c>.</summary>
    FloatVec3 = 0x8B51,

    /// <summary><c>vec4</c>.</summary>
    FloatVec4 = 0x8B52,

    /// <summary><c>ivec2</c>.</summary>
    IntVec2 = 0x8B53,

    /// <summary><c>ivec3</c>.</summary>
    IntVec3 = 0x8B54,

    /// <summary><c>ivec4</c>.</summary>
    IntVec4 = 0x8B55,

    /// <summary><c>bool</c>.</summary>
    Bool = 0x8B56,

    /// <summary><c>bvec2</c>.</summary>
    BoolVec2 = 0x8B57,

    /// <summary><c>bvec3</c>.</summary>
    BoolVec3 = 0x8B58,

    /// <summary><c>bvec4</c>.</summary>
    BoolVec4 = 0x8B59,

    /// <summary><c>uvec2</c>.</summary>
    UIntVec2 = 0x8DC6,

    /// <summary><c>uvec3</c>.</summary>
    UIntVec3 = 0x8DC7,

    /// <summary><c>uvec4</c>.</summary>
    UIntVec4 = 0x8DC8,

    /// <summary><c>mat2</c>.</summary>
    FloatMat2 = 0x8B5A,

    /// <summary><c>mat3</c>.</summary>
    FloatMat3 = 0x8B5B,

    /// <summary><c>mat4</c>.</summary>
    FloatMat4 = 0x8B5C,

    /// <summary><c>mat2x3</c>.</summary>
    FloatMat2x3 = 0x8B65,

    /// <summary><c>mat2x4</c>.</summary>
    FloatMat2x4 = 0x8B66,

    /// <summary><c>mat3x2</c>.</summary>
    FloatMat3x2 = 0x8B67,

    /// <summary><c>mat3x4</c>.</summary>
    FloatMat3x4 = 0x8B68,

    /// <summary><c>mat4x2</c>.</summary>
    FloatMat4x2 = 0x8B69,

    /// <summary><c>mat4x3</c>.</summary>
    FloatMat4x3 = 0x8B6A,

    /// <summary><c>sampler2D</c>.</summary>
    Sampler2D = 0x8B5E,

    /// <summary><c>sampler3D</c>.</summary>
    Sampler3D = 0x8B5F,

    /// <summary><c>samplerCube</c>.</summary>
    SamplerCube = 0x8B60,

    /// <summary><c>sampler2DShadow</c>.</summary>
    Sampler2DShadow = 0x8B62,

    /// <summary><c>sampler2DArray</c>.</summary>
    Sampler2DArray = 0x8DC1,

    /// <summary><c>sampler2DArrayShadow</c>.</summary>
    Sampler2DArrayShadow = 0x8DC4,

    /// <summary><c>samplerCubeShadow</c>.</summary>
    SamplerCubeShadow = 0x8DC5,

    /// <summary><c>isampler2D</c>.</summary>
    IntSampler2D = 0x8DCA,

    /// <summary><c>isampler3D</c>.</summary>
    IntSampler3D = 0x8DCB,

    /// <summary><c>isamplerCube</c>.</summary>
    IntSamplerCube = 0x8DCC,

    /// <summary><c>isampler2DArray</c>.</summary>
    IntSampler2DArray = 0x8DCF,

    /// <summary><c>usampler2D</c>.</summary>
    UIntSampler2D = 0x8DD2,

    /// <summary><c>usampler3D</c>.</summary>
    UIntSampler3D = 0x8DD3,

    /// <summary><c>usamplerCube</c>.</summary>
    UIntSamplerCube = 0x8DD4,

    /// <summary><c>usampler2DArray</c>.</summary>
    UIntSampler2DArray = 0x8DD7,
}

/// <summary>An active vertex attribute. A matrix takes <see cref="LocationCount"/> consecutive locations, one per column.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslAttribute(string Name, GlslDataType Type, int Location, int LocationCount);

/// <summary>A fragment output. An array takes <see cref="ArraySize"/> consecutive locations.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslFragmentOutput(string Name, GlslDataType Type, int Location, int ArraySize);

/// <summary>
/// An active uniform, named as GL reports it (<c>lights[0].color</c>; an array of a basic type is one entry named
/// <c>weights[0]</c>). Offsets and strides are those of std140 inside the block that holds it; a <c>bool</c> takes a 32-bit
/// integer (zero or one). A sampler has no storage: <see cref="Offset"/> is -1 and <see cref="SamplerIndex"/> says which
/// entry of <see cref="GlslProgram.Samplers"/> describes it.
/// </summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslUniform
{
    /// <summary>The GL name.</summary>
    public required string Name { get; init; }

    /// <summary>The element type.</summary>
    public required GlslDataType Type { get; init; }

    /// <summary>Number of elements; 1 for a non-array.</summary>
    public int ArraySize { get; init; } = 1;

    /// <summary>True when declared as an array (also an array of one element).</summary>
    public bool IsArray { get; init; }

    /// <summary>Byte offset in its block, or -1 for a sampler.</summary>
    public int Offset { get; init; } = -1;

    /// <summary>Bytes between array elements; 0 for a non-array.</summary>
    public int ArrayStride { get; init; }

    /// <summary>Bytes between the columns (rows when <see cref="RowMajor"/>) of a matrix; 0 otherwise.</summary>
    public int MatrixStride { get; init; }

    /// <summary>True for a matrix stored row by row.</summary>
    public bool RowMajor { get; init; }

    /// <summary>Index into <see cref="GlslProgram.Samplers"/>, or -1.</summary>
    public int SamplerIndex { get; init; } = -1;

    /// <summary>The stages that use it.</summary>
    public ShaderStages Stages { get; init; }
}

/// <summary>
/// The block holding every uniform declared outside a uniform block, shared by both stages, with the values the host fills
/// after them. <see cref="Size"/> is 0 when the program needs no such buffer.
/// </summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslDefaultBlock(int Binding, int Size, ShaderStages Stages);

/// <summary>
/// A uniform block. A block array gives one entry per element, named <c>Name[i]</c>, each with its own binding. The host
/// maps the page's uniform buffer binding point to <see cref="Binding"/>.
/// </summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslUniformBlock(string Name, int Binding, int DataSize, IReadOnlyList<GlslUniform> Members, ShaderStages Stages);

/// <summary>Where one sampler element is bound: a texture descriptor and a sampler descriptor.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public readonly record struct GlslSamplerSlot(int TextureBinding, int SamplerBinding);

/// <summary>A sampler uniform, with one slot per array element. <see cref="Type"/> says the texture's kind and whether it compares.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslSampler(string Name, GlslDataType Type, IReadOnlyList<GlslSamplerSlot> Slots, ShaderStages Stages);

/// <summary>A value of GL state that shaders read and the host therefore writes into the default block.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public enum GlslInternalValue
{
    /// <summary><c>gl_DepthRange</c>: three floats, near, far and far minus near.</summary>
    DepthRange,
}

/// <summary>Where in the default block the host writes one internal value.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslInternal(GlslInternalValue Value, int Offset);

/// <summary>A variable named for transform feedback, checked against the vertex shader's outputs.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslVarying(string Name, GlslDataType Type, int ArraySize);
