using System.Text.Json;

namespace Pageside.Compiler;

/// <summary>What there is in a tsconfig.json that changes which files are used, and what they become.</summary>
/// <param name="JsxImportSource">See <see cref="CompileOptions.JsxImportSource"/>.</param>
/// <param name="BaseUrl">A folder where imports are looked for before node_modules.</param>
/// <param name="Paths">Short names for files, such as @/* for /app/Pages/*.</param>
internal sealed record TypeScriptConfig(string? JsxImportSource, string? BaseUrl, IReadOnlyList<(string Name, IReadOnlyList<string> Files)> Paths)
{
    public static TypeScriptConfig Empty { get; } = new(null, null, []);

    /// <exception cref="BundleException">There is something wrong in the file, or in one that it extends.</exception>
    public static TypeScriptConfig Read(string path) => Read(path, Path.GetDirectoryName(path)!, []);

    private static TypeScriptConfig Read(string path, string root, HashSet<string> seen)
    {
        var source = File.ReadAllText(path);
        JsonElement json;
        try
        {
            json = JsonDocument.Parse(source, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }).RootElement;
        }
        catch (JsonException e)
        {
            // The message ends with the place, counted from 0.
            throw new BundleException(BundleError.At(path, source, (int)e.LineNumber!.Value + 1, (int)e.BytePositionInLine!.Value + 1, e.Message.Split(" LineNumber:")[0]));
        }

        var config = Empty;
        foreach (var name in Texts(json, "extends"))
        {
            var other = Find(name, path) ?? throw new BundleException(new BundleError($"{path} extends '{name}', which can't be found.", path));
            if (seen.Add(other))
            {
                config = config.With(Read(other, root, seen));
            }
        }

        if (!json.TryGetProperty("compilerOptions", out var options))
        {
            return config;
        }

        var folder = Path.GetDirectoryName(path)!;
        var baseUrl = Text(options, "baseUrl") is { } url ? PathOf(url, folder) : null;
        var paths = options.TryGetProperty("paths", out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().Select(p => (p.Name, (IReadOnlyList<string>)[.. Texts(map, p.Name).Select(f => PathOf(f, baseUrl ?? config.BaseUrl ?? folder))])).ToList()
            : [];
        return config.With(new(Text(options, "jsxImportSource"), baseUrl, paths));

        string PathOf(string name, string from) => Path.GetFullPath(Path.Combine(from, name.Replace("${configDir}", root)));
    }

    /// <summary>This one, and what another has instead.</summary>
    private TypeScriptConfig With(TypeScriptConfig other) =>
        new(other.JsxImportSource ?? JsxImportSource, other.BaseUrl ?? BaseUrl, other.Paths.Count > 0 ? other.Paths : Paths);

    /// <summary>A file, or one in a package.</summary>
    private static string? Find(string name, string path)
    {
        if (Path.IsPathRooted(name) || name[0] == '.')
        {
            return FindFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, name)));
        }

        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (FindFile(Path.Combine(folder, "node_modules", name)) is { } file)
            {
                return file;
            }
        }

        return null;

        static string? FindFile(string file) => new[] { file, $"{file}.json", Path.Combine(file, "tsconfig.json") }.FirstOrDefault(File.Exists);
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Texts(JsonElement json, string name) => !json.TryGetProperty(name, out var value) ? []
        : value.ValueKind == JsonValueKind.String ? [value.GetString()!]
        : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!) : [];
}
