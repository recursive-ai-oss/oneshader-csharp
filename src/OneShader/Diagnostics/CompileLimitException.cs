using System;

namespace OneShader.Diagnostics;

/// <summary>
/// Thrown deep inside a pass when a size limit is crossed, to unwind the work at once; the front end turns it into one
/// limit (OSH0353) diagnostic. It never leaves the compiler.
/// </summary>
internal sealed class CompileLimitException : Exception
{
    public CompileLimitException(string message, SourceSpan span)
        : base(message)
    {
        Span = span;
    }

    public SourceSpan Span { get; }
}
