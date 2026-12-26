using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace OneShader.Glsl;

/// <summary>Implementation limits of the context a shader is compiled for: the values of <c>gl_Max...</c> and what link checks against.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslLimits
{
    /// <summary><c>gl_MaxVertexAttribs</c>.</summary>
    public int MaxVertexAttribs { get; init; } = 16;

    /// <summary><c>gl_MaxVertexUniformVectors</c>.</summary>
    public int MaxVertexUniformVectors { get; init; } = 1024;

    /// <summary><c>gl_MaxFragmentUniformVectors</c>.</summary>
    public int MaxFragmentUniformVectors { get; init; } = 1024;

    /// <summary><c>gl_MaxVaryingVectors</c>.</summary>
    public int MaxVaryingVectors { get; init; } = 30;

    /// <summary><c>gl_MaxVertexOutputVectors</c> (GLSL ES 3.00).</summary>
    public int MaxVertexOutputVectors { get; init; } = 31;

    /// <summary><c>gl_MaxFragmentInputVectors</c> (GLSL ES 3.00).</summary>
    public int MaxFragmentInputVectors { get; init; } = 30;

    /// <summary><c>gl_MaxVertexTextureImageUnits</c>.</summary>
    public int MaxVertexTextureImageUnits { get; init; } = 16;

    /// <summary><c>gl_MaxTextureImageUnits</c> (fragment shader).</summary>
    public int MaxTextureImageUnits { get; init; } = 16;

    /// <summary><c>gl_MaxCombinedTextureImageUnits</c>.</summary>
    public int MaxCombinedTextureImageUnits { get; init; } = 32;

    /// <summary><c>gl_MaxDrawBuffers</c> (1 in a WebGL 1 shader that does not enable draw buffers).</summary>
    public int MaxDrawBuffers { get; init; } = 8;

    /// <summary><c>gl_MinProgramTexelOffset</c> (GLSL ES 3.00).</summary>
    public int MinProgramTexelOffset { get; init; } = -8;

    /// <summary><c>gl_MaxProgramTexelOffset</c> (GLSL ES 3.00).</summary>
    public int MaxProgramTexelOffset { get; init; } = 7;

    /// <summary>Uniform blocks one stage may use.</summary>
    public int MaxVertexUniformBlocks { get; init; } = 12;

    /// <summary>Uniform blocks the fragment stage may use.</summary>
    public int MaxFragmentUniformBlocks { get; init; } = 12;

    /// <summary>Size in bytes one uniform block may have.</summary>
    public int MaxUniformBlockSize { get; init; } = 65536;
}

/// <summary>How a WebGL shader is compiled. The defaults describe a WebGL 1 context with no extension enabled.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed record GlslOptions
{
    /// <summary>1 for a WebGL 1 context (GLSL ES 1.00), 2 for a WebGL 2 context (GLSL ES 1.00 and 3.00). Default 1.</summary>
    public int WebGlVersion { get; init; } = 1;

    /// <summary>
    /// The WebGL extensions the page has enabled, by their WebGL names (<c>OES_standard_derivatives</c>, <c>EXT_frag_depth</c>,
    /// <c>EXT_shader_texture_lod</c>, <c>WEBGL_draw_buffers</c>). A shader may only turn on what is listed here. Default none.
    /// </summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary>The context's limits.</summary>
    public GlslLimits Limits { get; init; } = new();
}

/// <summary>One compiled shader stage: whether it compiled, its log, and what <see cref="GlslProgram.Link"/> needs. Immutable.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public sealed class GlslShader
{
    internal GlslShader(ShaderStage stage, GlslOptions options, bool success, string infoLog, int version, object? tree)
    {
        Stage = stage;
        Options = options;
        Success = success;
        InfoLog = infoLog;
        Version = version;
        Tree = tree;
    }

    /// <summary>The stage the source was compiled as.</summary>
    public ShaderStage Stage { get; }

    /// <summary>True when the source has no errors.</summary>
    public bool Success { get; }

    /// <summary>Errors and warnings, one per line, as <c>ERROR: 0:&lt;line&gt;: '&lt;token&gt;' : &lt;message&gt;</c>. Empty when there is nothing to say.</summary>
    public string InfoLog { get; }

    /// <summary>The shading language version: 100 or 300.</summary>
    public int Version { get; }

    internal GlslOptions Options { get; }

    /// <summary>The checked syntax tree; null when compilation failed.</summary>
    internal object? Tree { get; }
}

/// <summary>Compiles the GLSL ES shaders of WebGL pages. Experimental: the API may change in any release.</summary>
[Experimental(GlslCompiler.DiagnosticId)]
public static class GlslCompiler
{
    /// <summary>The diagnostic a caller has to switch off to use the GLSL API.</summary>
    public const string DiagnosticId = "OSHGLSL001";

    /// <summary>
    /// Compiles one shader. Bad source gives <see cref="GlslShader.Success"/> false and a log, never an exception.
    /// Thread-safe. Throws <see cref="ArgumentNullException"/> for null arguments, <see cref="ArgumentOutOfRangeException"/> for a
    /// compute stage and <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public static GlslShader Compile(string source, ShaderStage stage, GlslOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (stage is not (ShaderStage.Vertex or ShaderStage.Pixel))
        {
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "WebGL has vertex and fragment shaders only.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        options ??= new GlslOptions();
        try
        {
            var front = new GlslFrontOptions { WebGl2 = options.WebGlVersion >= 2, Extensions = options.Extensions, Limits = options.Limits };
            var result = GlslFrontEnd.Analyze(source, stage, front, cancellationToken);
            return new GlslShader(stage, options, result.Unit is not null, result.InfoLog, result.Version, result.Unit);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Page content must never take the caller down, whatever went wrong inside.
            return new GlslShader(stage, options, false, "ERROR: 0:1: '' : internal compiler error (" + e.GetType().Name + ")\n", 100, null);
        }
    }
}
