using System.Collections.Concurrent;

namespace Pageside.Compiler;

/// <summary>
/// Remembers what has been read, so that the next bundle only has to read what has changed since. It can be used by several bundles at the
/// same time, and with other options. What packages import is only looked for once, so make a new one when package.json or something in
/// node_modules has changed.
/// </summary>
public sealed class BundleCache
{
    private readonly ConcurrentDictionary<string, Files> _files = new();

    /// <summary>What was read with the same options. With others, the same file can become something else.</summary>
    internal Files Of(string options, Func<Files> make) => _files.GetOrAdd(options, _ => make());

    /// <param name="Imports">Finds what import leads to.</param>
    /// <param name="Requires">Finds what require leads to.</param>
    /// <param name="Styles">Finds what is used in CSS.</param>
    internal sealed record Files(Resolver Imports, Resolver Requires, Resolver Styles)
    {
        /// <summary>The files by their paths, with what is after ? in the import.</summary>
        public ConcurrentDictionary<string, Known> ByPath { get; } = new();

        /// <summary>Whether files in packages need one of <see cref="BundleOptions.Stubs"/>.</summary>
        public ConcurrentDictionary<string, bool> NeedsStub { get; } = new();

        /// <summary>The last file with packages, see <see cref="BundleOptions.HasPackagesApart"/>.</summary>
        public Bundler.Packages? Packages { get; set; }
    }

    /// <summary>A file as it was the last time.</summary>
    /// <param name="File">What was in it.</param>
    /// <param name="Loaded">The code that <see cref="BundleOptions.Load"/> gave for it, if it did.</param>
    /// <param name="Stamps">The files that it was made from.</param>
    internal sealed record Known(ModuleFile File, string? Loaded, IReadOnlyList<Stamp> Stamps)
    {
        /// <summary>Which files the imports lead to, once it is known. It is only kept for packages.</summary>
        public IReadOnlyList<(string Name, string Path)>? Imports { get; set; }

        public bool IsSame(string? loaded) => loaded == Loaded && Stamps.All(s => s == Stamp.Of(s.Path));
    }

    /// <summary>Is another one when somebody has written to the file.</summary>
    internal readonly record struct Stamp(string Path, DateTime Time, long Length)
    {
        public static Stamp Of(string path) => new FileInfo(path) is { Exists: true } file ? new(path, file.LastWriteTimeUtc, file.Length) : new(path, default, -1);
    }
}
