namespace Pageside.Compiler;

/// <summary>Something that is wrong in a file.</summary>
/// <param name="Message">What is wrong.</param>
/// <param name="Path">The file, if it is in one.</param>
/// <param name="Line">Where it is, from 1. It is 0 if it isn't in any special place.</param>
/// <param name="Column">Where it is on the line, from 1.</param>
/// <param name="LineText">All of the line.</param>
/// <param name="Import">The import that leads nowhere, if that is what is wrong.</param>
public sealed record BundleError(string Message, string? Path = null, int Line = 0, int Column = 0, string LineText = "", string? Import = null)
{
    internal static BundleError At(string path, string source, int line, int column, string message) =>
        new(message, path, line, column, source.Split('\n')[line - 1].TrimEnd('\r'));

    internal static BundleError At(string path, string source, int position, string message) =>
        At(path, source, source.AsSpan(0, position).Count('\n') + 1, position - source.AsSpan(0, position).LastIndexOf('\n'), message);

    /// <summary>In the way that other programs, such as MSBuild and editors, can find the place.</summary>
    public override string ToString() => Path is null ? Message : Line == 0 ? $"{Path} : error : {Message}" : $"{Path}({Line},{Column}): error : {Message}";
}

/// <summary>A file is missing, or there is something wrong in one.</summary>
public sealed class BundleException(params IReadOnlyList<BundleError> errors) : Exception(string.Join('\n', errors))
{
    /// <summary>All that was found, in the order of the files.</summary>
    public IReadOnlyList<BundleError> Errors { get; } = errors;
}
