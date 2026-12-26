using System.Collections.Generic;
using System.Threading;

namespace OneShader.Glsl;

/// <summary>What the front end needs to know about the context a shader is compiled for.</summary>
internal sealed record GlslFrontOptions
{
    /// <summary>A WebGL 2 context, which also accepts <c>#version 300 es</c>.</summary>
    public bool WebGl2 { get; init; }

    /// <summary>The WebGL extensions the page has enabled, by their WebGL or GLSL names.</summary>
    public IReadOnlyCollection<string> Extensions { get; init; } = [];

    public GlslLimits Limits { get; init; } = new();
}

/// <summary>The outcome of checking one shader.</summary>
/// <param name="Unit">The typed tree; null exactly when there are errors.</param>
/// <param name="InfoLog">Errors and warnings, one <c>ERROR: 0:line: 'token' : message</c> line each.</param>
/// <param name="Version">100 or 300.</param>
internal sealed record GlslFrontResult(GlslUnit? Unit, string InfoLog, int Version);

internal static class GlslFrontEnd
{
    public static GlslFrontResult Analyze(
        string source, ShaderStage stage, GlslFrontOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var log = new GlslLog();
        int version = 100;
        GlslUnit? unit = null;
        try
        {
            GlslPreprocessed input = GlslPreprocessor.Run(source, options, log, cancellationToken);
            version = input.Version;
            unit = GlslAnalyzer.Analyze(input, stage, options, log, cancellationToken);
        }
        catch (GlslAbortException)
        {
            // The log says why.
        }

        return new GlslFrontResult(log.Errors == 0 ? unit : null, log.ToString(), version);
    }
}
