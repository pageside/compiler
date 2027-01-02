using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Compiler;

public sealed record BundleOptions
{
    /// <summary>The files to make, by their names without extension, and the file that each begins with.</summary>
    public required IReadOnlyDictionary<string, string> Entries { get; init; }

    /// <summary>Whether to make one script that runs at once. Otherwise it is ES modules, and what several entries use is in files of its own.</summary>
    public bool IsScript { get; init; }

    /// <summary>Which files to choose from packages, besides import, require and default.</summary>
    public IReadOnlyList<string> Conditions { get; init; } = ["module", "browser", "production"];

    public IReadOnlyList<string> MainFields { get; init; } = ["browser", "module", "main"];

    /// <summary>
    /// Other names for packages and files. They are looked for from <see cref="Root"/>, wherever the import is. A name is also for what is in
    /// the package, so with "react" as "preact/compat", "react/jsx-runtime" is "preact/compat/jsx-runtime". "react$" is only for "react".
    /// </summary>
    public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// What packages get when they import something that can't be found, such as "events" and "node:events", which are parts of Node. They are
    /// looked for as <see cref="Aliases"/> are.
    /// </summary>
    public IReadOnlyDictionary<string, string> Fallbacks { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The same for what can be imported but not used, such as "fs". It is the last way out: a package that has other files for browsers, which
    /// can do without, gives those.
    /// </summary>
    public IReadOnlyDictionary<string, string> Stubs { get; init; } = new Dictionary<string, string>();

    /// <summary>What has a value already when the bundle is made, such as process.env.NODE_ENV.</summary>
    public IReadOnlyDictionary<string, string> Constants { get; init; } = new Dictionary<string, string> { ["process.env.NODE_ENV"] = "production" };

    /// <summary>
    /// The package that has the functions that JSX becomes calls to. If nothing is said it is what tsconfig.json says, and otherwise React.
    /// </summary>
    public string? JsxImportSource { get; init; }

    /// <summary>
    /// A tsconfig.json. Its paths, baseUrl and jsxImportSource are used for the app's own files. If nothing is said it is the one in
    /// <see cref="Root"/>, if there is one.
    /// </summary>
    public string? TypeScriptConfig { get; init; }

    /// <summary>Lets React replace components while the page is open, as in CompileOptions. It isn't done with what is in node_modules.</summary>
    public string? RefreshSource { get; init; }

    /// <summary>
    /// Where the app is. The names of classes in *.module.css come from where the file is in it, so that they are the same in the browser as
    /// on the server, and so do the names of the files in source maps. It is the current folder if nothing else is said.
    /// </summary>
    public string? Root { get; init; }

    /// <summary>The address that images, fonts and such will have, such as /static. Otherwise it is relative.</summary>
    public string? PublicPath { get; init; }

    /// <summary>Whether to make the files as small as possible. Then they have no source maps.</summary>
    public bool IsMinified { get; init; }

    /// <summary>
    /// Whether what comes from packages is in a file of its own. With a <see cref="Cache"/>, it isn't made again until the app uses something
    /// else from them, so this is for development. A script has them in globalThis.__packages. In ES modules, nothing is left out from what
    /// the app imports from packages. So the file has the same name when the app uses more of them, and a page that is open can keep it.
    /// </summary>
    public bool HasPackagesApart { get; init; }

    /// <summary>Whether only the CSS is needed, and the images and such that are used. Then no JavaScript is written.</summary>
    public bool HasOnlyStyles { get; init; }

    /// <summary>
    /// Gives the code of a file, when it should be something else than what is in it. The path ends with what comes after ? in the
    /// import, so that a file can be there twice. No answer means the file itself.
    /// </summary>
    public Func<string, string?>? Load { get; init; }

    /// <summary>Remembers what has been read until the next bundle.</summary>
    public BundleCache? Cache { get; init; }
}

/// <param name="Name">The name of the file.</param>
/// <param name="Entry">The entry that it is, if it is one.</param>
/// <param name="Code">What is in it.</param>
/// <param name="Map">Its source map, if it isn't minified.</param>
/// <param name="Imports">The other files that it needs before it can run.</param>
/// <param name="Sources">The files that it is made of, in order.</param>
public sealed record BundledFile(string Name, string? Entry, string Code, string? Map, IReadOnlyList<string> Imports, IReadOnlyList<string> Sources);

/// <param name="Files">The JavaScript.</param>
/// <param name="Styles">The CSS, one file for each entry that has any.</param>
/// <param name="Assets">The images, fonts and such that are used. They have to be copied.</param>
/// <param name="Modules">
/// All files that were read, and the ones that each of them imports. The paths have what is after ? in the import. What nobody uses is here
/// too, but not what is only used as a type.
/// </param>
public sealed record Bundle(
    IReadOnlyList<BundledFile> Files, IReadOnlyList<BundledFile> Styles, IReadOnlyList<Asset> Assets, IReadOnlyDictionary<string, IReadOnlyList<string>> Modules);

/// <summary>Puts modules together in as few files as possible, without what nobody uses.</summary>
public sealed partial class Bundler
{
    private readonly BundleOptions _options;
    private readonly string _root, _jsxImportSource;
    private readonly BundleCache.Files _files;
    private readonly ConcurrentBag<BundleError> _errors = [];
    private readonly ConcurrentDictionary<string, Module> _modules = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<BundleCache.Known>>> _reads = new();
    private readonly HashSet<string> _entries = [];
    private readonly Dictionary<Symbol, string> _names = [];
    private readonly Dictionary<Module, string> _requireNames = [], _namespaceNames = [];
    private readonly HashSet<string> _taken = ["require", "module", "exports", "default", "arguments", "eval", .. s_helpers.Select(h => h.Name)];
    private readonly Dictionary<Module, Chunk> _chunkOf = [], _chunkOfRoot = [];
    private readonly List<Group> _groups = [];

    /// <summary>What a file begins with: one of the entries, or something that is loaded with import().</summary>
    private sealed record Root(string? Name, Module Module);

    /// <summary>A file that is made.</summary>
    private sealed class Chunk(BigInteger entries, int number)
    {
        public readonly BigInteger Entries = entries;
        public readonly List<Module> Modules = [];
        public readonly SortedDictionary<string, string> Exports = new(StringComparer.Ordinal);
        public readonly Dictionary<Chunk, SortedSet<string>> Imports = [];
        public readonly HashSet<Chunk> Loads = [];
        public readonly Output Body = new();

        /// <summary>The names that the entry exports, and the variables that have them.</summary>
        public readonly List<(string Variable, string Name)> EntryExports = [];

        /// <summary>The variable that has the packages, if they are in another file and this one uses them.</summary>
        public string? Packages;
        public Root? Root;
        public string Name = "", Code = "";
        public string? Map;

        /// <summary>What there is in the names of files before their content is known. It is as long as what comes instead.</summary>
        public string Mark { get; } = $"\ue000{number:d7}";
    }

    /// <summary>ES modules in a function that runs the first time that some code asks for one of them.</summary>
    /// <param name="entries">The calls that lead to them. Each has a bit of its own.</param>
    internal sealed class Group(BigInteger entries)
    {
        public readonly BigInteger Entries = entries;
        public readonly List<Module> Modules = [];

        /// <summary>The variables that other groups use.</summary>
        public readonly SortedSet<string> Exports = new(StringComparer.Ordinal);
        public string Name = "";
    }

    private Bundler(BundleOptions options)
    {
        _options = options;
        _root = Path.GetFullPath(options.Root ?? Environment.CurrentDirectory);
        var config = Path.GetFullPath(options.TypeScriptConfig ?? "tsconfig.json", _root);
        var typeScript = options.TypeScriptConfig is not null || File.Exists(config) ? TypeScriptConfig.Read(config) : TypeScriptConfig.Empty;
        _jsxImportSource = options.JsxImportSource ?? typeScript.JsxImportSource ?? "react";

        // All that decides what a file becomes, and what it imports.
        string[] key =
        [
            _root, _jsxImportSource, options.RefreshSource ?? "", options.PublicPath ?? "", $"{options.IsScript} {options.IsMinified}",
            string.Join(',', options.Conditions), string.Join(',', options.MainFields), .. options.Aliases.Select(a => $"{a.Key}={a.Value}"),
            .. options.Fallbacks.Select(f => $"{f.Key}?{f.Value}"), .. options.Stubs.Select(f => $"{f.Key}!{f.Value}"),
            .. options.Constants.Select(c => $"{c.Key}:{c.Value}"), typeScript.BaseUrl ?? "", .. typeScript.Paths.Select(p => $"{p.Name}={string.Join(',', p.Files)}"),
        ];
        _files = (options.Cache ?? new()).Of(string.Join('\n', key), () =>
        {
            Resolver Finds(string condition, params string[] fields) =>
                new([.. options.Conditions, condition], [.. fields, .. options.MainFields], options.Aliases, _root, typeScript);
            var hasOthers = options.Stubs.Count > 0 && !options.MainFields.Contains("browser");
            Resolver FindsCode(string condition) => new([.. options.Conditions, condition], options.MainFields, options.Aliases, _root, typeScript)
            {
                ForBrowsers = hasOthers ? new([.. options.Conditions, condition, "browser"], ["browser", .. options.MainFields], options.Aliases, _root, typeScript) : null,
            };
            return new(FindsCode("import"), FindsCode("require"), Finds("style", "style"));
        });
    }

    /// <exception cref="BundleException">A file is missing, or there is something wrong in one.</exception>
    public static async Task<Bundle> BundleAsync(BundleOptions options) => await DeepScheduler.Run(() => new Bundler(options).RunAsync());

    private async Task<Bundle> RunAsync()
    {
        var entries = _options.Entries.Select(e => (e.Key, Path: _files.Imports.Resolve(Path.GetFullPath(e.Value, _root), "/", isOwn: true)
            ?? throw new BundleException(new BundleError($"There is no {e.Value}.")))).ToList();
        _entries.UnionWith(entries.Select(e => e.Path));
        await LoadAsync(entries.Select(e => e.Path));
        ThrowOnErrors();
        return Make([.. entries.Select(e => new Root(e.Key, _modules[e.Path]))]);
    }

    /// <summary>Makes the files, when all modules are known.</summary>
    private Bundle Make(List<Root> roots)
    {
        var parallel = new ParallelOptions { TaskScheduler = DeepScheduler.Default };
        var modules = _options.HasPackagesApart ? FindOwn(roots) : [.. _modules.Values];
        Parallel.ForEach(modules, parallel, module => module.Link());
        Include(roots);
        FindLazy(roots, modules);
        foreach (var module in modules.Where(m => m.IsIncluded && m.File.HasAwait && (_options.IsScript || m.IsWrapped)))
        {
            _errors.Add(module.File.AwaitOutside(_options.IsScript));
        }

        ThrowOnErrors();
        if (_options.HasOnlyStyles)
        {
            _used.UnionWith(modules.Where(m => m.IsIncluded).SelectMany(m => m.Assets));
            return Result([], roots);
        }

        _packages = _fromPackages.Count > 0 ? GetPackages() : null;
        for (var i = 0; i < roots.Count && !_options.IsScript; i++)
        {
            Mark(roots[i].Module, BigInteger.One << i, withAsked: true);
        }

        // Each module comes after those that it imports.
        var order = new List<Module>();
        var visited = new HashSet<Module>();
        roots.ForEach(r => Order(r.Module, visited, order, withLoaded: _options.IsScript, m => !m.IsApart));
        var included = order.Where(m => m.IsIncluded).ToList();
        if (_options.IsScript)
        {
            MakeGroups(included);
        }

        GiveNames(included);

        var chunks = new Dictionary<BigInteger, Chunk>();
        Chunk ChunkOf(BigInteger entries) => chunks.TryGetValue(entries, out var chunk) ? chunk : chunks[entries] = new(entries, chunks.Count);
        foreach (var module in included)
        {
            var chunk = ChunkOf(_options.IsScript ? BigInteger.One : module.Entries);
            chunk.Modules.Add(module);
            _chunkOf[module] = chunk;
        }

        for (var i = 0; i < (_options.IsScript ? 1 : roots.Count); i++)
        {
            // When others use the entry too, its code is in a file that they share, and there is little in its own.
            var chunk = ChunkOf(BigInteger.One << i);
            chunk.Root = roots[i];
            _chunkOfRoot.TryAdd(roots[i].Module, chunk);
        }

        // A file only imports files that at least the same entries use, so what is used most is written first.
        var all = chunks.Values.OrderByDescending(c => BigInteger.PopCount(c.Entries)).ThenBy(c => c.Entries).ToList();
        all.ForEach(Write);
        if (_options.IsMinified)
        {
            // Only the files themselves see these names.
            all.ForEach(c => c.Exports.Keys.Select((name, i) => (name, i)).ToList().ForEach(e => c.Exports[e.name] = ShortName(e.i)));
        }

        Parallel.ForEach(all, parallel, Finish);
        GiveFileNames(all);
        _used.UnionWith(included.SelectMany(m => m.Assets));
        _used.UnionWith(_packages?.Bundle.Assets ?? []);

        // An entry can be CSS too. Then there is no JavaScript to make.
        return Result([.. _packages?.Bundle.Files ?? [], .. all.Where(c => c.Root?.Module.Sheet is null || c.Modules.Exists(m => m.Sheet is null || m.Path.EndsWith(".module.css", StringComparison.Ordinal)))
            .Select(c => new BundledFile(c.Name, c.Root?.Name, c.Code, c.Map, [.. c.Imports.Keys.Select(i => i.Name).Concat(c.Packages is null ? [] : [_packages!.Name]).Order(StringComparer.Ordinal)],
                [.. c.Modules.Select(m => m.Path)]))], roots);
    }

    /// <summary>Adds the CSS to the JavaScript, and what else there is to know.</summary>
    private Bundle Result(IReadOnlyList<BundledFile> files, List<Root> roots)
    {
        var enters = FindStyles();
        var styles = roots.Where(r => r.Name is not null).Select(r => WriteStyles(r, enters)).OfType<BundledFile>().ToList();
        return new(files, styles, [.. _used.OrderBy(a => a.Name, StringComparer.Ordinal)],
            _modules.ToDictionary(m => m.Key, m => (IReadOnlyList<string>)[.. m.Value.Paths.Values.Distinct()]));
    }

    private void ThrowOnErrors()
    {
        if (!_errors.IsEmpty)
        {
            throw new BundleException([.. _errors.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Column)]);
        }
    }

    /// <summary>The path from the folder of the app, written in the same way on all systems.</summary>
    private string NameOf(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    // Reading

    private async Task LoadAsync(IEnumerable<string> paths)
    {
        // GetOrAdd can make a value that it then doesn't use, but no file may be read twice, so what it makes only starts when it is used.
        var pending = new ConcurrentDictionary<string, Lazy<Task>>();
        await Task.WhenAll(paths.Select(Load));

        Task Load(string path) => pending.GetOrAdd(path, p => new(() => DeepScheduler.Run(async () =>
        {
            try
            {
                var known = await ReadAsync(p);
                var imports = known.Imports ?? await FindImportsAsync(p, known);
                var module = new Module(known.File, p);
                foreach (var (name, dependency) in imports)
                {
                    module.Paths[name] = dependency;
                }

                _modules[p] = module;

                // Modules can import each other, so nobody waits for the others here.
                foreach (var (_, dependency) in imports)
                {
                    _ = Load(dependency);
                }
            }
            catch (BundleException e)
            {
                // The rest is read too, so that all errors are found at once.
                e.Errors.ToList().ForEach(_errors.Add);
            }
        }))).Value;

        // More can be added while waiting.
        for (var count = 0; count != pending.Count;)
        {
            count = pending.Count;
            await Task.WhenAll(pending.Values.Select(l => l.Value).ToArray());
        }

        foreach (var module in _errors.IsEmpty ? _modules.Values : [])
        {
            foreach (var (name, path) in module.Paths)
            {
                module.Dependencies[name] = _modules[path];
            }
        }
    }

    /// <summary>What a file imports, and how each of it is found.</summary>
    /// <param name="IsOptional">Whether the file can do without it.</param>
    private IEnumerable<(string Name, Resolver Finder, bool IsOptional)> ImportsIn(ModuleFile file)
    {
        var needed = file.RequireCalls.Where(r => !file.OptionalCalls.Contains(r.Call)).Select(r => r.Name).ToHashSet();
        return file.Imported.Select(n => (n, _files.Imports, false)).Concat(file.RequireCalls.Select(r => (r.Name, _files.Requires, !needed.Contains(r.Name))));
    }

    /// <summary>Finds the files that the imports in a file lead to. It is an error if one doesn't lead anywhere.</summary>
    private async Task<List<(string Name, string Path)>> FindImportsAsync(string path, BundleCache.Known known)
    {
        var file = known.File;
        var names = ImportsIn(file).Concat(file.ImportCalls.Select(r => (r.Name, Finder: _files.Imports, IsOptional: false)))
            .Concat(file.StyleImports.Where(i => !i.IsOutside).Select(i => (i.Name, Finder: _files.Styles, IsOptional: false))).DistinctBy(n => n.Name);
        var (found, isWhole) = (new List<(string, string)>(), true);
        foreach (var (name, finder, isOptional) in names)
        {
            if ((await FindAsync(finder, name, path) ?? (isOptional || IsOwn(path) ? null : FallbackFor(name))) is { } other)
            {
                found.Add((name, other));
            }
            else if (!isOptional)
            {
                var hint = name[0] is '.' or '/' ? "" : name.StartsWith("node:", StringComparison.Ordinal) || _options.Fallbacks.ContainsKey(name) || _options.Stubs.ContainsKey(name) ? " It is a part of Node." : " Is the package installed?";
                _errors.Add(BundleError.At(file.Path, file.Original.Content, file.PlaceOf(name), WhyNot(finder, name, path, hint)) with { Import = name });
                isWhole = false;
            }
        }

        if (file.HasLostFiles && !Resolver.IsInPackage(path))
        {
            // Packages can do without them, or be told where they are.
            file.LostFiles().ToList().ForEach(_errors.Add);
        }

        // In another bundle, the same file may not be an entry.
        known.Imports = isWhole && !IsOwn(path) ? found : null;
        return found;
    }

    /// <summary>Whether a file can import any other. Tools can have their entries in node_modules, in a folder that npm doesn't use.</summary>
    private bool IsOwn(string path) => !Resolver.IsInPackage(path) || _entries.Contains(path) && !Resolver.IsFromNpm(path);

    /// <summary>Finds the file that an import leads to. In CSS, a file in the same folder doesn't need ./ before its name.</summary>
    private string? Find(Resolver finder, string name, string path, bool? isOwn = null)
    {
        var canLeave = isOwn ?? IsOwn(path);
        return (finder == _files.Styles ? finder.Resolve($"./{name}", path, canLeave) : null) ?? finder.Resolve(name, path, canLeave);
    }

    /// <summary>Finds what an import leads to. If that needs a stub, it is what the package has for browsers instead.</summary>
    private async Task<string?> FindAsync(Resolver finder, string name, string path)
    {
        var file = Find(finder, name, path);
        return OtherFor(finder, name, path, file) is { } other && (file is null || await NeedsStubAsync(file)) ? other : file;
    }

    /// <summary>What a package has for browsers in place of a file, if it has something.</summary>
    private string? OtherFor(Resolver finder, string name, string path, string? file) =>
        finder.ForBrowsers?.Resolve(name, path, IsOwn(path)) is { } other && other != file ? other : null;

    private string? FallbackFor(string name) =>
        _options.Fallbacks.TryGetValue(name, out var other) || _options.Stubs.TryGetValue(name, out other) ? _files.Imports.Resolve(other, Path.Combine(_root, "package.json"), isOwn: true) : null;

    /// <summary>Whether a file, or something that it imports, needs what there is only a stub for.</summary>
    private async Task<bool> NeedsStubAsync(string start)
    {
        if (_files.NeedsStub.TryGetValue(start, out var known))
        {
            return known;
        }

        var visited = new HashSet<string> { start };
        var work = new Stack<string>(visited);
        var needs = false;
        while (!needs && work.TryPop(out var path))
        {
            ModuleFile file;
            try
            {
                file = (await ReadAsync(path)).File;
            }
            catch (BundleException)
            {
                // If the file is used, this is an error there. Programs for Node end with .node.
                needs = path.EndsWith(".node", StringComparison.Ordinal);
                continue;
            }

            foreach (var (name, finder, _) in ImportsIn(file).Where(i => !i.IsOptional))
            {
                var next = Find(finder, name, path);
                if ((next is null || name[0] == '.') && OtherFor(finder, name, path, next) is not null)
                {
                    // What there is for browsers is chosen there, if it is needed. Another package can have other names in that file, so
                    // then this one has to be for browsers too.
                    continue;
                }

                if (next is null)
                {
                    needs |= _options.Stubs.ContainsKey(name);
                }
                else if (visited.Add(next))
                {
                    work.Push(next);
                }
            }
        }

        if (Resolver.IsInPackage(start))
        {
            _files.NeedsStub[start] = needs;
        }

        return needs;
    }

    private string WhyNot(Resolver finder, string name, string path, string hint = "") =>
        Find(finder, name, path, isOwn: true) is not null ? $"'{name}' isn't in a package. A package can only import files that are in packages."
        : $"'{name}' can't be found.{hint}";

    /// <summary>Reads a file once, if it has changed since the last time.</summary>
    /// <param name="id">The path, and what is after ? in the import.</param>
    private Task<BundleCache.Known> ReadAsync(string id) => _reads.GetOrAdd(id, i => new(() => ReadNowAsync(i))).Value;

    private async Task<BundleCache.Known> ReadNowAsync(string id)
    {
        var loaded = _options.Load?.Invoke(id);
        if (_files.ByPath.TryGetValue(id, out var known) && known.IsSame(loaded))
        {
            return known;
        }

        var path = id.Split('?')[0];
        var isEmpty = loaded is null && id.EndsWith(Resolver.Empty, StringComparison.Ordinal);
        var isAsset = loaded is null && !isEmpty && IsAsset(path);
        // This comes first, since somebody can write to the file while it is read.
        var stamps = loaded is null && !isEmpty ? new List<BundleCache.Stamp> { BundleCache.Stamp.Of(path) } : [];
        var file = await ReadAsync(path, loaded ?? (isEmpty || isAsset ? "" : await ReadTextAsync(path)), isEmpty, isAsset);
        stamps.AddRange(file.Assets.Select(a => a.Path).Where(p => p != path).Distinct().Select(BundleCache.Stamp.Of));
        return _files.ByPath[id] = new(file, loaded, stamps);
    }

    /// <summary>Reads a file so that an editor can save it at the same time. Otherwise Windows would stop the editor.</summary>
    private static async Task<string> ReadTextAsync(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous));
        return await reader.ReadToEndAsync();
    }

    private async Task<ModuleFile> ReadAsync(string path, string original, bool isEmpty, bool isAsset)
    {
        const string json = "module.exports = ";
        var extension = isEmpty ? ".cjs" : Path.GetExtension(path);
        var source = original;
        Piece[]? pieces = null;
        Stylesheet? sheet = null;
        List<StyleImport> styleImports = [];
        List<Asset> assets = [];
        var package = _files.Imports.PackageOf(path);
        switch (extension)
        {
            case var _ when isAsset:
                assets = [await AssetAsync(path)];
                (source, pieces) = ($"export default {Text.Quote(UrlOf(assets[0], "./"))}", []);
                break;
            case ".css":
                (sheet, styleImports, assets, source) = await ReadStylesAsync(path, source);
                pieces = [];
                break;
            case ".json":
                (source, pieces) = (json + source, [new(json.Length, 0, source.Length)]);
                break;
            case ".txt":
                (source, pieces) = ($"export default {Text.Quote(source)}", []);
                break;
            case not (".js" or ".mjs" or ".cjs" or ".jsx" or ".ts" or ".mts" or ".cts" or ".tsx"):
                throw new BundleException(new BundleError("Files of this kind can't be imported yet.", path));
        }

        try
        {
            var refresh = Resolver.IsInPackage(path) ? null : _options.RefreshSource;
            var isTranslated = extension is ".ts" or ".mts" or ".cts" or ".tsx" or ".jsx" || refresh is not null && extension is ".js" or ".mjs";
            if (isTranslated)
            {
                var translated = Compiler.Translate(source, NameOf(path), new() { JsxImportSource = _jsxImportSource, RefreshSource = refresh });
                (source, pieces) = (translated.ToString(), translated.Pieces);
            }

            var tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false));
            if (!isTranslated)
            {
                // Otherwise it is checked already, where the errors have the right line.
                Checker.Check(tree, tree.GoalOf(path));
            }

            var isModule = sheet is not null || tree.HasModuleSyntax
                || extension != ".cjs" && !tree.References.Exists(r => r.Ident.Text is "module" or "exports" or "require" && r.Scope.Find(r.Ident.Text) is null);
            var file = new ModuleFile
            {
                Path = path, Original = new(NameOf(path), original), Source = source, Pieces = pieces, Tree = tree, IsCommonJs = !isModule,
                IsNodeModule = extension == ".mjs" || package?.IsModule == true,
                HasSideEffects = sheet is null && assets.Count == 0 && package?.HasSideEffects(path) != false,
                Sheet = sheet, StyleImports = styleImports, Assets = assets,
            };
            file.Scan(_options.Constants, hasMeta: !_options.IsScript);
            return file;
        }
        catch (SyntaxException e)
        {
            throw new BundleException(BundleError.At(path, original, Math.Max(0, e.Position - (extension == ".json" ? json.Length : 0)), e.Message));
        }
    }

    // Choosing what is needed

    /// <summary>Finds everything that the entries need. What they load with import() is added to them.</summary>
    private void Include(List<Root> roots)
    {
        // It can go deep, so there is a list of what is left to do and no recursion.
        var work = new Stack<object>();
        var isRoot = new HashSet<Module>();
        roots.ForEach(r => AddRoot(r.Module));
        while (work.TryPop(out var next))
        {
            if (next is Module { IsCommonJs: true } script)
            {
                foreach (var required in script.RequireCalls.Select(r => script.Dependencies.GetValueOrDefault(r.Name)).OfType<Module>())
                {
                    AddAll(script, required);
                }

                foreach (var (_, name) in script.ImportCalls)
                {
                    Load(script, script.Dependencies[name]);
                }
            }
            else if (next is Module module)
            {
                foreach (var dependency in module.Imported.Select(n => module.Dependencies[n]).Where(d => d.HasSideEffects))
                {
                    AddModule(module, dependency);
                }

                module.Parts.Where(p => !p.IsPure).ToList().ForEach(AddPart);
            }
            else if (next is Part part)
            {
                var of = part.Module;
                foreach (var symbol in part.Uses)
                {
                    if (!of.Imports.TryGetValue(symbol, out var import))
                    {
                        Add(of, new(of, symbol, null));
                    }
                    else if (import.Module.Find(import.Name) is { } target)
                    {
                        Add(of, target);
                    }
                    else
                    {
                        _errors.Add(of.File.NotExported(symbol));
                    }
                }

                part.Members.ForEach(m => Add(of, m.Module.Find(m.Name)));
                part.Declares.ForEach(s => Add(of, new(of, s, null)));
                part.Requires.ForEach(m => AddAll(of, m));
                part.Loads.ForEach(m => Load(of, m));
            }
        }

        void AddRoot(Module module)
        {
            if (isRoot.Add(module))
            {
                AddModule(module, module);
                foreach (var name in module.IsCommonJs ? [] : module.AllExports())
                {
                    Add(module, module.Find(name));
                }
            }
        }

        void Load(Module by, Module module)
        {
            if (_options.IsScript)
            {
                AddAll(by, module);
            }
            else if (module.IsApart)
            {
                UsePackage(module, Loaded);
            }
            else if (!isRoot.Contains(module))
            {
                roots.Add(new(null, module));
                AddRoot(module);
            }
        }

        // For what require and import() lead to.
        void AddAll(Module by, Module module)
        {
            by.Asks.Add(module);
            module.IsAsked = true;
            AddModule(module, module);
            Add(module, new(module, null, "*"));
        }

        void AddModule(Module by, Module module)
        {
            by.Needs.Add(module);
            if (module.IsApart)
            {
                UsePackage(module, null);
            }
            else if (!module.IsIncluded)
            {
                module.IsIncluded = true;
                work.Push(module);
            }
        }

        void AddPart(Part part)
        {
            if (!part.IsIncluded)
            {
                part.IsIncluded = true;
                work.Push(part);
            }
        }

        void Add(Module by, Target? target)
        {
            if (target is not { } found)
            {
                return;
            }

            AddModule(by, found.Module);
            if (found.Module.IsApart)
            {
                UsePackage(found.Module, found.Name);
            }
            else if (found.Symbol is not null)
            {
                found.Module.Parts.Where(p => p.Declares.Contains(found.Symbol)).ToList().ForEach(AddPart);
            }
            else if (found is { Module: { IsCommonJs: false, NeedsNamespace: false }, Name: "*" })
            {
                found.Module.NeedsNamespace = true;
                foreach (var name in found.Module.AllExports())
                {
                    Add(found.Module, found.Module.Find(name));
                }
            }
        }
    }

    /// <summary>Finds the ES modules that no import statement leads to.</summary>
    private static void FindLazy(List<Root> roots, IEnumerable<Module> modules)
    {
        var visited = roots.Select(r => r.Module).ToHashSet();
        var work = new Stack<Module>(visited);
        while (work.TryPop(out var module))
        {
            foreach (var dependency in module.Imported.Select(n => module.Dependencies[n]).Where(m => !m.IsApart && visited.Add(m)))
            {
                work.Push(dependency);
            }
        }

        foreach (var module in modules)
        {
            module.IsLazy = !module.IsCommonJs && !visited.Contains(module);
        }
    }

    /// <summary>Tells the modules that the entry needs that it does.</summary>
    /// <param name="withAsked">Whether it also needs what it only asks for when it runs.</param>
    private static void Mark(Module root, BigInteger entry, bool withAsked)
    {
        var visited = new HashSet<Module> { root };
        var work = new Stack<Module>([root]);
        while (work.TryPop(out var module))
        {
            module.Entries |= entry;
            foreach (var other in (withAsked ? module.Needs.Concat(module.Asks) : module.Needs).Where(visited.Add))
            {
                work.Push(other);
            }
        }
    }

    /// <summary>
    /// Puts the modules that no import statement leads to from the entry in groups, when all is in one script. Those that the same calls to
    /// require and import() lead to are in the same group. It becomes a function, which runs the first time that somebody asks for one of
    /// them. So what goes wrong in it only stops those who asked.
    /// </summary>
    private void MakeGroups(List<Module> modules)
    {
        foreach (var (i, module) in modules.Where(m => m is { IsLazy: true, IsAsked: true }).Index())
        {
            Mark(module, BigInteger.One << i, withAsked: false);
        }

        var groups = new Dictionary<BigInteger, Group>();
        foreach (var module in modules.Where(m => m.IsLazy))
        {
            if (!groups.TryGetValue(module.Entries, out var group))
            {
                groups[module.Entries] = group = new(module.Entries);
                _groups.Add(group);
            }

            group.Modules.Add(module);
            (module.Group, module.IsLazy) = (group, false);
        }

        // A group only imports from groups that more calls lead to. Those are written later, when it is known what others use of them.
        _groups.Sort((a, b) => BigInteger.PopCount(a.Entries) is var one && BigInteger.PopCount(b.Entries) is var other && one != other ? one.CompareTo(other) : a.Entries.CompareTo(b.Entries));
    }

    private static void Order(Module root, HashSet<Module> visited, List<Module> order, bool withLoaded, Func<Module, bool> enters)
    {
        var stack = new Stack<(Module Module, IEnumerator<Module> Next)>();
        void Enter(Module module)
        {
            if (enters(module) && visited.Add(module))
            {
                stack.Push((module, module.Imported.Concat(module.RequireCalls.Select(r => r.Name))
                    .Concat(module.ImportCalls.Where(_ => withLoaded).Select(r => r.Name)).Select(n => module.Dependencies.GetValueOrDefault(n)).OfType<Module>().GetEnumerator()));
            }
        }

        Enter(root);
        while (stack.TryPeek(out var top))
        {
            if (top.Next.MoveNext())
            {
                Enter(top.Next.Current);
            }
            else
            {
                order.Add(top.Module);
                stack.Pop();
            }
        }
    }

    // Names

    private void GiveNames(List<Module> modules)
    {
        // A name at the top of a file must not be the same as one that is used for something else inside a function.
        foreach (var module in modules)
        {
            _taken.UnionWith(module.File.Globals);
            if (!module.IsCommonJs)
            {
                _taken.UnionWith(module.File.NamesInside);
            }
        }

        // Where there is an eval, the names should be what they are in the file if that is possible.
        foreach (var module in modules.OrderByDescending(m => m.File.HasEval))
        {
            var file = VariableOf(module);
            if (module.IsWrapped)
            {
                _requireNames[module] = Unique($"require_{file}");
            }

            if (module.NeedsNamespace && !module.IsWrapped)
            {
                _namespaceNames[module] = Unique($"{file}_exports");
            }

            foreach (var symbol in module.Tree.Scope.Symbols?.Values ?? Enumerable.Empty<Symbol>())
            {
                if (!module.Imports.ContainsKey(symbol))
                {
                    _names[symbol] = Unique(symbol.Name == ModuleFile.DefaultName ? $"{file}_default" : symbol.Name);
                }
            }
        }

        // Scripts can have variables with common names inside of functions, and those aren't looked at.
        _groups.ForEach(g => g.Name = Unique("__load"));
        foreach (var module in _fromPackages.Keys)
        {
            _requireNames[module] = $"require_{VariableOf(module)}";
        }
    }

    /// <summary>What a variable for all of a module can be called.</summary>
    private static string VariableOf(Module module)
    {
        var name = Path.GetFileNameWithoutExtension(module.Path);
        name = NotInNames().Replace(name is "index" ? Path.GetFileName(Path.GetDirectoryName(module.Path)!) : name, "_");
        return char.IsDigit(name[0]) ? $"_{name}" : name;
    }

    private string Unique(string name)
    {
        for (var (unique, number) = (name, 2); ; unique = $"{name}{number++}")
        {
            if (_taken.Add(unique))
            {
                return unique;
            }
        }
    }

    // Writing

    private void Write(Chunk chunk)
    {
        var output = chunk.Body;
        var importsOf = new Dictionary<Module, Dictionary<Module, Imported>>();
        // The group that is written now, and what it calls those that it imports from.
        Group? group = null;
        Dictionary<Group, string> loaded = [];
        foreach (var next in _groups)
        {
            group = next;
            loaded = next.Modules.SelectMany(m => m.Needs).Select(m => m.Group).OfType<Group>().Where(g => g != next).Distinct()
                .OrderByDescending(_groups.IndexOf).ToDictionary(g => g, _ => Unique("loaded"));
            var known = next.Modules.Where(_namespaceNames.ContainsKey).ToList();
            var exports = next.Exports.Concat(known.Where(m => m.IsAsked).Select(m => _namespaceNames[m])).Distinct();
            output.Write($"var {next.Name} = __lazy(function (exports) {{\n__export(exports, {{{string.Join(",", exports.Select(e => $"\n  {e}: () => {e}"))}\n}});\n");
            // It is there before anything runs, since what they import can ask for them.
            known.ForEach(WriteNamespace);
            foreach (var (other, name) in loaded)
            {
                output.Write($"var {name} = {other.Name}();\n");
            }

            next.Modules.ForEach(WriteModule);
            output.Write("});\n");
        }

        (group, loaded) = (null, []);
        chunk.Modules.Where(m => m.Group is null).ToList().ForEach(WriteModule);

        void WriteModule(Module module)
        {
            output.Write($"\n// {NameOf(module.Path)}\n");
            output.From(module.File.Original, module.File.Pieces is null ? null : module.Source, module.File.Pieces);
            if (module.IsCommonJs)
            {
                output.Write($"var {_requireNames[module]} = __commonJS(function (exports, module) {{\n");
                module.Write(output, _ => "", (_, _) => "", Require);
                output.Write("\n});\n");
                return;
            }

            // What it exports is there before the modules that it imports run, since they can import this one.
            if (module.IsLazy)
            {
                output.Write($"var {_requireNames[module]} = __lazy(function (exports) {{\n__export(exports, {ExportsOf(module)});\n");
            }
            else if (module is { NeedsNamespace: true, Group: null })
            {
                WriteNamespace(module);
            }

            // The scripts that it uses, also through other modules, run here if they haven't already.
            foreach (var (script, names) in ImportsOf(module))
            {
                Import(names, script, module.IsNodeModule);
            }

            // What is imported but not used can still need to be loaded first.
            foreach (var dependency in module.Imported.Select(n => module.Dependencies[n]).Where(d => module.Needs.Contains(d) && !d.IsApart && _chunkOf[d] != chunk))
            {
                chunk.Imports.TryAdd(_chunkOf[dependency], new(StringComparer.Ordinal));
            }

            module.Write(output, symbol => _names[symbol], (target, name) => target is { } found ? ValueOf(module, found, ImportsOf(module)) : "void 0", Require);
            if (module.IsLazy)
            {
                output.Write("});\n");
            }
        }

        // Those that somebody asks for with require can tell that they are ES modules.
        void WriteNamespace(Module module) => output.Write(
            $"var {_namespaceNames[module]} = {(module.Group is null ? "{}" : "Object.defineProperty({}, \"__esModule\", { value: true })")};\n__export({_namespaceNames[module]}, {ExportsOf(module)});\n");

        // The names in import * as are always in this order.
        string ExportsOf(Module module) => $"{{{string.Join(",", (module.NeedsNamespace ? module.AllExports() : module.OwnExports()).Order(StringComparer.Ordinal)
            .Select(n => (Name: n, Target: module.Find(n))).Where(e => e.Target is not null)
            .Select(e => $"\n  {(Text.IsIdentifier(e.Name) ? e.Name : Text.Quote(e.Name))}: () => {ValueOf(module, e.Target!.Value, ImportsOf(module))}"))}\n}}";

        // What a module calls the scripts that it uses.
        Dictionary<Module, Imported> ImportsOf(Module module) => importsOf.TryGetValue(module, out var known) ? known
            : importsOf[module] = ScriptsOf(module).ToDictionary(s => s.Key, s => NamesFor(s.Key, s.Value.IsWhole, s.Value.HasNames));

        Imported NamesFor(Module script, bool isWhole, bool hasNames)
        {
            var name = _requireNames[script]["require_".Length..];
            var whole = isWhole || hasNames && script.IsLazy ? Unique($"import_{name}") : null;
            return new(whole, !hasNames ? null : script.IsLazy ? whole : Unique($"from_{name}"));
        }

        if (chunk.Root is { } root)
        {
            WriteRoot(root.Module);
        }

        void WriteRoot(Module root)
        {
            if (_chunkOf[root] is var other && other != chunk)
            {
                chunk.Imports.TryAdd(other, new(StringComparer.Ordinal));
            }

            if (root.IsCommonJs)
            {
                output.Write($"{(_options.IsScript ? "" : "export default ")}{Use(root, _requireNames[root])}();\n");
            }
            else if (!_options.IsScript)
            {
                var scripts = new Dictionary<Module, Imported>();
                foreach (var name in root.AllExports())
                {
                    if (root.Find(name) is not { } target)
                    {
                        continue;
                    }

                    if (target.Module.IsWrapped && !scripts.ContainsKey(target.Module))
                    {
                        var used = root.AllExports().Select(n => root.Find(n)).OfType<Target>().Where(t => t.Module == target.Module).ToList();
                        scripts[target.Module] = NamesFor(target.Module, used.Exists(IsWhole), !used.TrueForAll(IsWhole));
                        Import(scripts[target.Module], target.Module, root.IsNodeModule);
                    }

                    var value = ValueOf(root, target, scripts);
                    if (!Text.IsIdentifier(value))
                    {
                        var variable = Unique($"{(Text.IsIdentifier(name) ? name : "")}_export");
                        output.Write($"var {variable} = {value};\n");
                        value = variable;
                    }

                    chunk.EntryExports.Add((value, name));
                }
            }
        }

        void Import(Imported names, Module script, bool isNodeModule)
        {
            var call = $"{Use(script, _requireNames[script])}()";
            if (script.IsLazy || names is { Whole: null, Names: null })
            {
                output.Write($"{(names.Whole is null ? "" : $"var {names.Whole} = ")}{call};\n");
                return;
            }

            if (names.Whole is not null)
            {
                output.Write($"var {names.Whole} = __toESM({call}{(isNodeModule ? ", 1" : "")});\n");
            }

            // What has a name is read from the script itself, without a function in between. What isn't an object has no names.
            if (names.Names is not null)
            {
                output.Write($"var {names.Names} = {call} ?? {{}};\n");
            }
        }

        // The name of something at the top of a module, which can be in another file or group.
        string Use(Module owner, string name)
        {
            if (owner.IsApart)
            {
                return FromPackages(chunk, owner);
            }

            if (owner.Group is { } other && other != group)
            {
                other.Exports.Add(name);
                return $"{(loaded.TryGetValue(other, out var variable) ? variable : $"{other.Name}()")}.{name}";
            }

            if (_chunkOf[owner] is var file && file != chunk)
            {
                if (!chunk.Imports.TryGetValue(file, out var names))
                {
                    chunk.Imports[file] = names = new(StringComparer.Ordinal);
                }

                names.Add(name);
                file.Exports[name] = name;
            }

            return name;
        }

        // Code for something that the module uses from another one.
        string ValueOf(Module by, Target target, Dictionary<Module, Imported> imported)
        {
            var (from, symbol, name) = target;
            if (from == by && from.IsLazy)
            {
                return symbol is null ? "exports" : _names[symbol];
            }

            if (!from.IsWrapped)
            {
                return Use(from, symbol is null ? _namespaceNames[from] : _names[symbol]);
            }

            name = symbol is null ? name : from.Exports.First(e => e.Value == symbol).Key;
            var script = name is "*" or "default" ? imported[from].Whole : imported[from].Names;
            return name == "*" ? script! : Text.IsIdentifier(name!) ? $"{script}.{name}" : $"{script}[{Text.Quote(name!)}]";
        }

        string Require(Module other, bool isImport)
        {
            if (other.IsApart && !_options.IsScript)
            {
                return isImport ? $"{FromPackages(chunk, other, Loaded)}()" : other.IsCommonJs ? $"{FromPackages(chunk, other)}()" : $"__toCommonJS({FromPackages(chunk, other)}())";
            }

            if (!isImport)
            {
                return other.IsWrapped ? $"{Use(other, _requireNames[other])}()" : other.Group is not null ? Use(other, _namespaceNames[other]) : $"__toCommonJS({Use(other, _namespaceNames[other])})";
            }

            if (_options.IsScript)
            {
                return $"Promise.resolve().then(() => {(other.IsCommonJs ? $"__toESM({Use(other, _requireNames[other])}())" : other.IsApart ? $"{Use(other, "")}()" : Use(other, _namespaceNames[other]))})";
            }

            var file = _chunkOfRoot[other];
            chunk.Loads.Add(file);
            return $"import(\"./{NameOf(file)}\"){(other.IsCommonJs ? ".then((module) => __toESM(module.default))" : "")}";
        }
    }

    /// <summary>What a module calls a script that it uses. An ES module that is in a function has the same name for both.</summary>
    /// <param name="Whole">All of it as an ES module, where default is.</param>
    /// <param name="Names">What has the other names.</param>
    private readonly record struct Imported(string? Whole, string? Names);

    /// <summary>The modules in functions that something in the module is imported from, and what of them it uses.</summary>
    private static IEnumerable<KeyValuePair<Module, (bool IsWhole, bool HasNames)>> ScriptsOf(Module module)
    {
        // They run in the order of the imports.
        var used = new OrderedDictionary<Module, (bool IsWhole, bool HasNames)>();
        foreach (var script in module.Imported.Select(n => module.Dependencies[n]))
        {
            Add(script);
        }

        foreach (var (from, name) in module.Imports.Values.Concat(module.ReExports.Values).Concat(module.Parts.SelectMany(p => p.Members)))
        {
            Add(from.Find(name)?.Module);
        }

        foreach (var part in module.Parts.Where(p => p.IsIncluded))
        {
            part.Uses.ForEach(symbol => AddUse(module.Imports.TryGetValue(symbol, out var import) ? import.Module.Find(import.Name) : null));
            part.Members.ForEach(member => AddUse(member.Module.Find(member.Name)));
        }

        foreach (var name in module.NeedsNamespace ? module.AllExports() : module.IsLazy ? module.OwnExports() : [])
        {
            AddUse(module.Find(name));
        }

        return used;

        bool Add(Module? script)
        {
            if (script is not { IsWrapped: true } || script == module || !module.Needs.Contains(script))
            {
                return false;
            }

            used.TryAdd(script, default);
            return true;
        }

        void AddUse(Target? target)
        {
            if (target is { } found && Add(found.Module))
            {
                var (isWhole, hasNames) = used[found.Module];
                used[found.Module] = (isWhole || IsWhole(found), hasNames || !IsWhole(found));
            }
        }
    }

    // What import * as a and import a give is made from the script. Other names are in the script itself.
    private static bool IsWhole(Target target) => target.Symbol is null && target.Name is "*" or "default";

    /// <summary>The name of the file, with a mark for what isn't known until all of them are written.</summary>
    private string NameOf(Chunk chunk) => _options.IsScript ? $"{chunk.Root!.Name}.js"
        : $"{(chunk.Root is not { } root ? "shared" : root.Name ?? NotInNames().Replace(Path.GetFileNameWithoutExtension(root.Module.Path), "_"))}-{chunk.Mark}.js";

    private static string ShortName(int number) =>
        (number < 52 ? "" : ShortName(number / 52 - 1)) + "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"[number % 52];

    /// <summary>Adds what is around the modules in the file, and makes it smaller.</summary>
    private void Finish(Chunk chunk)
    {
        var body = chunk.Body.ToString();
        var before = new StringBuilder(_options.IsScript ? "(() => {\n" : chunk.Packages is null ? "" : $"import {{ {As(PackagesVariable, chunk.Packages)} }} from \"./{_packages!.Name}\";\n");
        foreach (var (other, names) in chunk.Imports.OrderBy(i => i.Key.Mark, StringComparer.Ordinal))
        {
            before.Append(names.Count == 0 ? $"import \"./{NameOf(other)}\";\n" : $"import {{ {string.Join(", ", names.Select(n => As(other.Exports[n], n)))} }} from \"./{NameOf(other)}\";\n");
        }

        foreach (var (name, helper) in s_helpers)
        {
            if (body.Contains(name + "(", StringComparison.Ordinal))
            {
                before.Append(helper).Append('\n');
            }
        }

        var exports = chunk.Exports.Select(e => As(e.Key, e.Value)).Concat(chunk.EntryExports.Select(e => As(e.Variable, e.Name))).ToList();
        var code = $"{before}{body}{(exports.Count > 0 ? $"export {{ {string.Join(", ", exports)} }};\n" : "")}{(_options.IsScript ? "})();\n" : "")}";
        (chunk.Code, chunk.Map) = _options.IsMinified
            ? (Minifier.Minify(code, isInside: true, chunk.Modules.SelectMany(m => m.Tree.Licenses)), null)
            : (code, chunk.Body.Map(before.ToString().Count(c => c == '\n')));

        static string As(string from, string to) => from == to ? from : $"{from} as {(Text.IsIdentifier(to) ? to : Text.Quote(to))}";
    }

    /// <summary>The names have a hash of what is in the file and in all the files that it uses, since the browser can keep them forever.</summary>
    private void GiveFileNames(List<Chunk> chunks)
    {
        if (_options.IsScript)
        {
            chunks.ForEach(c => c.Name = NameOf(c));
            return;
        }

        var own = chunks.ToDictionary(c => c, c => SHA256.HashData(Encoding.UTF8.GetBytes(Marks().Replace(c.Code, ""))));
        var names = new Dictionary<string, string>();
        foreach (var chunk in chunks)
        {
            var used = new HashSet<Chunk> { chunk };
            var work = new Stack<Chunk>([chunk]);
            while (work.TryPop(out var next))
            {
                foreach (var other in next.Imports.Keys.Concat(next.Loads).Where(used.Add))
                {
                    work.Push(other);
                }
            }

            var hash = Convert.ToHexStringLower(SHA256.HashData([.. own[chunk], .. used.Select(c => Convert.ToHexString(own[c])).Order(StringComparer.Ordinal).SelectMany(Encoding.ASCII.GetBytes)]))[..8];
            names[chunk.Mark] = hash;
            chunk.Name = NameOf(chunk).Replace(chunk.Mark, hash, StringComparison.Ordinal);
        }

        chunks.ForEach(c => c.Code = Marks().Replace(c.Code, m => names[m.Value]));
    }

    private static readonly (string Name, string Code)[] s_helpers =
    [
        // As in Node, a script that goes wrong runs again the next time, and an ES module gives the same error.
        ("__commonJS", """
            var __commonJS = (run, module) => () => {
              if (!module) try { run.call((module = { exports: {} }).exports, module.exports, module); } catch (error) { module = null; throw error; }
              return module.exports;
            };
            """),
        ("__lazy", """
            var __lazy = (run, exports, wrong) => () => {
              if (wrong) throw wrong.error;
              if (!exports) try { run(exports = Object.defineProperty({}, "__esModule", { value: true })); } catch (error) { wrong = { error }; throw error; }
              return exports;
            };
            """),
        ("__missing", "var __missing = (name) => { throw new Error(\"Cannot find module '\" + name + \"'\"); };"),
        ("__export", "var __export = (target, all) => { for (var name in all) Object.defineProperty(target, name, { get: all[name], enumerable: true }); };"),
        ("__toESM", """
            var __toESM = (module, isNode) => {
              var target = module != null ? Object.create(Object.getPrototypeOf(module)) : {};
              if (isNode || !module || !module.__esModule) Object.defineProperty(target, "default", { value: module, enumerable: true });
              if (module && typeof module === "object" || typeof module === "function")
                for (let key of Object.getOwnPropertyNames(module))
                  if (!Object.hasOwn(target, key)) Object.defineProperty(target, key, { get: () => module[key], enumerable: Object.prototype.propertyIsEnumerable.call(module, key) });
              return target;
            };
            """),
        ("__toCommonJS", "var __toCommonJS = (module) => Object.defineProperties(Object.defineProperty({}, \"__esModule\", { value: true }), Object.getOwnPropertyDescriptors(module));"),
    ];

    [GeneratedRegex("[^A-Za-z0-9_$]")]
    private static partial Regex NotInNames();

    [GeneratedRegex("\ue000[0-9]{7}")]
    private static partial Regex Marks();
}
