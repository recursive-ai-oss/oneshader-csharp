using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace OneShader.Glsl;

/// <summary>What the page set up before linking.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslLinkOptions
{
    /// <summary>Locations given with <c>bindAttribLocation</c>, by attribute name. Default none.</summary>
    public IReadOnlyDictionary<string, int> AttributeLocations { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Names given to <c>transformFeedbackVaryings</c>; they are checked and reported. Default none.</summary>
    public IReadOnlyList<string> TransformFeedbackVaryings { get; init; } = [];

    /// <summary>True for <c>SEPARATE_ATTRIBS</c>, false for <c>INTERLEAVED_ATTRIBS</c>.</summary>
    public bool SeparateTransformFeedback { get; init; }
}

/// <summary>
/// A linked vertex and fragment shader: SPIR-V 1.5 for Vulkan 1.2 and the reflection a WebGL implementation needs. Both
/// modules have the entry point <see cref="EntryPoint"/>, and every resource is in descriptor set 0 with numbers shared by
/// the two stages. The modules expect a host whose clip space has +y up (a Vulkan host uses a negative-height viewport) and
/// which inverts the front face: the vertex shader negates y, so that the first row of a render target is GL's bottom row, and
/// maps depth to 0 to 1. Immutable.
/// Experimental: the API may change in any release.
/// </summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed class GlslProgram
{
    /// <summary>The name of the entry point in both modules.</summary>
    public const string EntryPoint = "main";

    internal GlslProgram()
    {
    }

    /// <summary>True when the program linked.</summary>
    public bool Success { get; internal init; }

    /// <summary>Why it did not link; empty otherwise.</summary>
    public string InfoLog { get; internal init; } = "";

    /// <summary>The vertex stage; empty when linking failed.</summary>
    public ReadOnlyMemory<byte> VertexSpirv { get; internal init; }

    /// <summary>The fragment stage; empty when linking failed.</summary>
    public ReadOnlyMemory<byte> FragmentSpirv { get; internal init; }

    /// <summary>Active attributes, in declaration order.</summary>
    public IReadOnlyList<GlslAttribute> Attributes { get; internal init; } = [];

    /// <summary>
    /// Fragment outputs. <c>gl_FragColor</c> and <c>gl_FragData</c> are reported under those names; <c>gl_FragColor</c> is
    /// written to every draw buffer when the shader enables draw buffers, and to location 0 otherwise.
    /// </summary>
    public IReadOnlyList<GlslFragmentOutput> FragmentOutputs { get; internal init; } = [];

    /// <summary>Active uniforms declared outside blocks, samplers included.</summary>
    public IReadOnlyList<GlslUniform> Uniforms { get; internal init; } = [];

    /// <summary>The buffer behind <see cref="Uniforms"/>.</summary>
    public GlslDefaultBlock DefaultBlock { get; internal init; } = new(0, 0, ShaderStages.None);

    /// <summary>Active uniform blocks.</summary>
    public IReadOnlyList<GlslUniformBlock> UniformBlocks { get; internal init; } = [];

    /// <summary>Active samplers.</summary>
    public IReadOnlyList<GlslSampler> Samplers { get; internal init; } = [];

    /// <summary>What the host writes into the default block.</summary>
    public IReadOnlyList<GlslInternal> Internals { get; internal init; } = [];

    /// <summary>The variables named in <see cref="GlslLinkOptions.TransformFeedbackVaryings"/>.</summary>
    public IReadOnlyList<GlslVarying> TransformFeedbackVaryings { get; internal init; } = [];

    /// <summary>
    /// Links a vertex and a fragment shader. Failure gives <see cref="Success"/> false and a log. Thread-safe. Throws
    /// <see cref="ArgumentNullException"/> for null shaders and <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public static GlslProgram Link(GlslShader vertex, GlslShader fragment, GlslLinkOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vertex);
        ArgumentNullException.ThrowIfNull(fragment);
        cancellationToken.ThrowIfCancellationRequested();
        return GlslLinker.Link(vertex, fragment, options ?? new GlslLinkOptions(), cancellationToken);
    }
}
