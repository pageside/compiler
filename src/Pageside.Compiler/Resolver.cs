using System.Collections.Concurrent;
using System.Text.Json;

namespace Pageside.Compiler;

/// <summary>Finds the file that an import means, by the same rules as Node and other bundlers.</summary>
/// <param name="conditions">Which files to choose from packages.</param>
/// <param name="mainFields">Where the file is in a package.json without exports.</param>
/// <param name="aliases">See <see cref="BundleOptions.Aliases"/>.</param>
/// <param name="root">The folder of the app.</param>
/// <param name="typeScript">Has short names for files, which aren't for packages.</param>
internal sealed class Resolver(
    IReadOnlyCollection<string> conditions, IReadOnlyList<string> mainFields, IReadOnlyDictionary<string, string> aliases, string root, TypeScriptConfig typeScript)
{
    private static readonly string[] s_extensions = [".tsx", ".ts", ".jsx", ".js", ".mjs", ".cjs", ".css", ".json"];

    /// <summary>What the path of a file ends with when a package says that browsers don't need it.</summary>
    public const string Empty = "?empty";

    private readonly ConcurrentDictionary<string, Package?> _packages = new();

    /// <summary>The folders in node_modules, and where they are if they are links.</summary>
    private readonly ConcurrentDictionary<string, string?> _folders = new();

    public sealed record Package(string Folder, JsonElement Json)
    {
        public bool IsModule { get; } = Json.TryGetProperty("type", out var type) && type.ValueEquals("module");

        /// <summary>What browsers should have instead of files and other packages.</summary>
        public JsonElement? Browser { get; } = Json.TryGetProperty("browser", out var browser) && browser.ValueKind == JsonValueKind.Object ? browser : null;

        /// <summary>Whether the file may do something when it is loaded, besides giving others what it exports.</summary>
        public bool HasSideEffects(string file)
        {
            if (!Json.TryGetProperty("sideEffects", out var value))
            {
                return true;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                return value.ValueKind != JsonValueKind.False;
            }

            var path = Path.GetRelativePath(Folder, file).Replace('\\', '/');
            return value.EnumerateArray().Any(p => p.GetString() is { } any && (any.StartsWith("**/", StringComparison.Ordinal) ? any[3..] : any) is var pattern
                && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    pattern.StartsWith("./", StringComparison.Ordinal) ? pattern[2..] : pattern.Contains('/') ? pattern : $"*{pattern}", path));
        }
    }

    /// <summary>Whether the file is in a package, and not one of the app's own.</summary>
    public static bool IsInPackage(string path) => path.Replace('\\', '/').Contains("/node_modules/", StringComparison.Ordinal);

    /// <returns>The path of the file, or nothing if there is none.</returns>
    public string? Resolve(string name, string importer)
    {
        if (name == "")
        {
            return null;
        }

        if (!mainFields.Contains("browser"))
        {
            return FindImport(name, importer);
        }

        if (name[0] is not ('.' or '/' or '#') && PackageOf(importer) is { Browser: not null } own && Replacement(own, name) is { } other)
        {
            return other == name ? FindImport(name, importer) : other;
        }

        return FindImport(name, importer) is not { } file ? null
            : PackageOf(file) is { Browser: not null } package && Replacement(package, "./" + Path.GetRelativePath(package.Folder, file).Replace('\\', '/')) is { } instead ? instead : file;
    }

    /// <summary>What the package has for browsers instead of a file, or of another package.</summary>
    private string? Replacement(Package package, string name)
    {
        foreach (var entry in package.Browser!.Value.EnumerateObject())
        {
            if (entry.Name == name || name[0] == '.' && (entry.Name.StartsWith('.') ? entry.Name : "./" + entry.Name) is var file
                && (file == name || s_extensions.Any(e => file + e == name || file + "/index" + e == name)))
            {
                return entry.Value.ValueKind == JsonValueKind.String
                    ? entry.Value.GetString() == name ? name : FindImport(entry.Value.GetString()!, Path.Combine(package.Folder, "package.json"))
                    : Path.GetFullPath(Path.Combine(package.Folder, name)) + Empty;
            }
        }

        return null;
    }

    private string? FindImport(string name, string importer)
    {
        if (name.LastIndexOf('?') is var query and > 0)
        {
            return FindImport(name[..query], importer) is { } file ? file + name[query..] : null;
        }

        return OtherName(name) is { } other ? FindName(other, Path.Combine(root, "package.json")) : FindName(name, importer);
    }

    /// <summary>What the alias for a package is, also for something in it.</summary>
    private string? OtherName(string name)
    {
        if (aliases.TryGetValue($"{name}$", out var exact))
        {
            return exact;
        }

        for (var part = name; ; part = part[..part.LastIndexOf('/')])
        {
            if (aliases.TryGetValue(part, out var other))
            {
                return other + name[part.Length..];
            }

            if (part.LastIndexOf('/') <= 0)
            {
                return null;
            }
        }
    }

    private string? FindName(string name, string importer)
    {
        if (Path.IsPathRooted(name))
        {
            return FindFile(name);
        }

        var folder = Path.GetDirectoryName(importer)!;
        if (name.StartsWith("./", StringComparison.Ordinal) || name.StartsWith("../", StringComparison.Ordinal) || name is "." or "..")
        {
            return FindFile(Path.Combine(folder, name));
        }

        if (!IsInPackage(importer) && FindShort(name) is { } known)
        {
            return known;
        }

        if (name.StartsWith('#'))
        {
            return PackageOf(importer) is { } own && own.Json.TryGetProperty("imports", out var imports) ? Match(own, imports, name) : null;
        }

        var parts = name.Split('/', name.StartsWith('@') ? 3 : 2);
        var package = name.StartsWith('@') && parts.Length > 1 ? $"{parts[0]}/{parts[1]}" : parts[0];
        var rest = name.Length > package.Length ? name[(package.Length + 1)..] : "";
        if (PackageOf(importer) is { } self && self.Json.TryGetProperty("name", out var called) && called.ValueEquals(package) && self.Json.TryGetProperty("exports", out var exports))
        {
            // A package can use its own name for what it exports.
            return Match(self, exports, rest == "" ? "." : $"./{rest}");
        }

        for (var parent = folder; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (FolderOf(Path.Combine(parent, "node_modules", package)) is not { } path)
            {
                continue;
            }

            var about = Read(path);
            if (about is not null && about.Json.TryGetProperty("exports", out exports))
            {
                return Match(about, exports, rest == "" ? "." : $"./{rest}");
            }

            return FindFile(rest == "" ? path : Path.Combine(path, rest));
        }

        return null;
    }

    /// <summary>Where a folder is, if there is one. A package that several others have can be a link to one place, and it may only be there once.</summary>
    private string? FolderOf(string path) => _folders.GetOrAdd(path, static path =>
        !Directory.Exists(path) ? null : Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path);

    /// <summary>What a name means in the app's tsconfig.json.</summary>
    private string? FindShort(string name)
    {
        // The one that says most about the name counts.
        var found = typeScript.Paths.Where(p => p.Name == name || p.Name.IndexOf('*') is var star and >= 0 && name.Length >= p.Name.Length - 1
                && name.StartsWith(p.Name[..star], StringComparison.Ordinal) && name.EndsWith(p.Name[(star + 1)..], StringComparison.Ordinal))
            .OrderByDescending(p => p.Name == name).ThenByDescending(p => p.Name.IndexOf('*')).FirstOrDefault();
        if (found.Name is { } pattern)
        {
            var star = pattern.IndexOf('*');
            var part = star < 0 ? "" : name[star..(name.Length - (pattern.Length - star - 1))];
            if (found.Files.Select(f => FindFile(f.Replace("*", part))).FirstOrDefault(f => f is not null) is { } file)
            {
                return file;
            }
        }

        return typeScript.BaseUrl is { } folder ? FindFile(Path.Combine(folder, name)) : null;
    }

    public Package? PackageOf(string file)
    {
        for (var folder = Path.GetDirectoryName(file); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            // Some packages have small files with only a type in their folders.
            if (Read(folder) is { } package)
            {
                return package;
            }
        }

        return null;
    }

    private Package? Read(string folder) => _packages.GetOrAdd(folder, static folder =>
    {
        var path = Path.Combine(folder, "package.json");
        return File.Exists(path) ? new(folder, JsonDocument.Parse(File.ReadAllBytes(path)).RootElement) : null;
    });

    private string? FindFile(string path)
    {
        // A file is known by its path, so there may only be one way to write it. Windows accepts both kinds of slashes.
        path = Path.GetFullPath(path);
        if (File.Exists(path))
        {
            return path;
        }

        foreach (var extension in s_extensions)
        {
            if (File.Exists(path + extension))
            {
                return path + extension;
            }
        }

        // TypeScript lets a.ts be imported as a.js.
        if (Path.GetExtension(path) is ".js" or ".jsx" && s_extensions.Take(2).Select(e => Path.ChangeExtension(path, e)).FirstOrDefault(File.Exists) is { } typed)
        {
            return typed;
        }

        if (!Directory.Exists(path))
        {
            return null;
        }

        if (Read(path) is { } package)
        {
            foreach (var field in mainFields)
            {
                if (package.Json.TryGetProperty(field, out var main) && main.ValueKind == JsonValueKind.String
                    && Path.GetFullPath(Path.Combine(path, main.GetString()!)) is var file && file != path && FindFile(file) is { } found)
                {
                    return found;
                }
            }
        }

        return s_extensions.Select(e => Path.Combine(path, "index" + e)).FirstOrDefault(File.Exists);
    }

    /// <summary>Follows exports or imports in a package.json.</summary>
    private string? Match(Package package, JsonElement map, string name)
    {
        if (map.ValueKind != JsonValueKind.Object || !map.EnumerateObject().Any(p => p.Name[0] is '.' or '#'))
        {
            return name == "." ? Choose(package, map, "") : null;
        }

        if (map.TryGetProperty(name, out var exact))
        {
            return Choose(package, exact, "");
        }

        // The longest pattern wins. "./dist/": "./dist/" is an older way to write "./dist/*": "./dist/*".
        foreach (var (pattern, target) in map.EnumerateObject().Where(p => p.Name.Contains('*') || p.Name.EndsWith('/')).Select(p => (Name: p.Name.Contains('*') ? p.Name : p.Name + "*", p.Value))
            .OrderByDescending(p => p.Name.IndexOf('*')))
        {
            var star = pattern.IndexOf('*');
            if (name.Length >= pattern.Length - 1 && name.StartsWith(pattern[..star], StringComparison.Ordinal) && name.EndsWith(pattern[(star + 1)..], StringComparison.Ordinal))
            {
                return Choose(package, target, name[star..(name.Length - (pattern.Length - star - 1))]);
            }
        }

        return null;
    }

    private string? Choose(Package package, JsonElement target, string star)
    {
        switch (target.ValueKind)
        {
            case JsonValueKind.String:
                var path = target.GetString()!;
                path = path.EndsWith('/') ? path + star : path.Replace("*", star);
                return path.StartsWith("./", StringComparison.Ordinal)
                    ? Path.GetFullPath(Path.Combine(package.Folder, path)) is var file && File.Exists(file) ? file : null
                    : Resolve(path, Path.Combine(package.Folder, "package.json"));
            case JsonValueKind.Array:
                return target.EnumerateArray().Select(t => Choose(package, t, star)).FirstOrDefault(f => f is not null);
            case JsonValueKind.Object:
                foreach (var condition in target.EnumerateObject())
                {
                    if ((condition.Name == "default" || conditions.Contains(condition.Name)) && Choose(package, condition.Value, star) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            default:
                return null;
        }
    }
}
