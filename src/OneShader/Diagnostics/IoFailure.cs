using System;
using System.IO;
using System.Security;

namespace OneShader.Diagnostics;

/// <summary>
/// Words for a failed file read or write. The text comes from the exception's type, never from its message: a NativeAOT
/// build with <c>UseSystemResourceKeys</c> replaces messages with resource keys such as <c>IO_FileNotFound_FileName</c>.
/// </summary>
internal static class IoFailure
{
    /// <summary>A short reason, for example "the file does not exist", to follow "Cannot read the shader file: ".</summary>
    public static string Describe(Exception ex, bool writing = false) => ex switch
    {
        FileNotFoundException => "the file does not exist",
        DirectoryNotFoundException => "a folder in the path does not exist",
        PathTooLongException => "the path is too long for the file system",
        UnauthorizedAccessException => "access is denied (check the file's permissions; a folder cannot be used as a file)",
        SecurityException => "the process is not allowed to access it",
        ArgumentException => "the path is empty or has characters the file system does not allow",
        NotSupportedException => "the path format is not supported",
        IOException => writing ? "the file could not be written (is the disk full, or the file in use by another program?)"
            : "the file could not be read (is it in use by another program?)",
        _ => "the file system reported an error",
    };
}
