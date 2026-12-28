using System.Collections.Concurrent;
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

    /// <summary>Other names for packages and files.</summary>
    public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>();

    /// <summary>What has a value already when the bundle is made, such as process.env.NODE_ENV.</summary>
    public IReadOnlyDictionary<string, string> Constants { get; init; } = new Dictionary<string, string> { ["process.env.NODE_ENV"] = "production" };

    public string JsxImportSource { get; init; } = "react";

    /// <summary>Lets React replace components while the page is open, as in CompileOptions. It isn't done with what is in node_modules.</summary>
    public string? RefreshSource { get; init; }

    /// <summary>
    /// Gives the code of a file, when it should be something else than what is in it. The path ends with what comes after ? in the
    /// import, so that a file can be there twice. No answer means the file itself.
    /// </summary>
    public Func<string, string?>? Load { get; init; }
}

/// <param name="Name">The name of the file.</param>
/// <param name="Entry">The entry that it is, if it isn't only used by others.</param>
/// <param name="Code">What is in it.</param>
/// <param name="Map">Its source map.</param>
/// <param name="Imports">The other files that it needs.</param>
public sealed record BundledFile(string Name, string? Entry, string Code, string Map, IReadOnlyList<string> Imports);

/// <param name="Files">The JavaScript.</param>
/// <param name="Styles">The CSS files that each entry imports, in order.</param>
public sealed record Bundle(IReadOnlyList<BundledFile> Files, IReadOnlyDictionary<string, IReadOnlyList<string>> Styles);

public sealed class BundleException(string message) : Exception(message);

/// <summary>Puts modules together in as few files as possible, without what nobody uses.</summary>
public sealed partial class Bundler
{
    private readonly BundleOptions _options;
    private readonly Resolver _imports, _requires;
    private readonly ConcurrentDictionary<string, Module> _modules = new();
    private readonly Dictionary<Symbol, string> _names = [];
    private readonly Dictionary<Module, string> _requireNames = [], _namespaceNames = [];
    private readonly HashSet<string> _taken = ["require", "module", "exports", "default", "arguments", "eval"];
    private readonly Dictionary<Module, Chunk> _chunkOf = [];

    private sealed class Chunk(ulong entries)
    {
        public readonly ulong Entries = entries;
        public readonly List<Module> Modules = [];
        public readonly SortedSet<string> Exports = new(StringComparer.Ordinal);
        public readonly Dictionary<Chunk, SortedSet<string>> Imports = [];
        public string Name = "";
    }

    private Bundler(BundleOptions options)
    {
        _options = options;
        _imports = new([.. options.Conditions, "import"], options.MainFields, options.Aliases);
        _requires = new([.. options.Conditions, "require"], options.MainFields, options.Aliases);
    }

    /// <exception cref="BundleException">A file is missing, or there is something wrong in one.</exception>
    public static async Task<Bundle> BundleAsync(BundleOptions options) => await new Bundler(options).RunAsync();

    private async Task<Bundle> RunAsync()
    {
        var entries = _options.Entries.Select(e => (e.Key, Path: _imports.Resolve(Path.GetFullPath(e.Value), "/")
            ?? throw new BundleException($"There is no {e.Value}."))).ToList();
        await LoadAsync(entries.Select(e => e.Path));
        var roots = entries.Select(e => (e.Key, Module: _modules[e.Path])).ToList();
        if (roots.Count > 64)
        {
            throw new BundleException("More than 64 entries aren't supported yet.");
        }

        Parallel.ForEach(_modules.Values, module => module.Link());
        for (var i = 0; i < roots.Count; i++)
        {
            Include(roots[i].Module, 1UL << i, isEntry: true);
        }

        // Each module comes after those that it imports.
        var order = new List<Module>();
        var visited = new HashSet<Module>();
        var styles = roots.ToDictionary(r => r.Key, r => (IReadOnlyList<string>)StylesOf(r.Module));
        roots.ForEach(r => Order(r.Module, visited, order));
        var included = order.Where(m => m.Entries != 0).ToList();
        GiveNames(included);

        var chunks = new Dictionary<ulong, Chunk>();
        foreach (var module in included)
        {
            var key = _options.IsScript ? 1 : module.Entries;
            if (!chunks.TryGetValue(key, out var chunk))
            {
                chunks[key] = chunk = new(key);
            }

            chunk.Modules.Add(module);
            _chunkOf[module] = chunk;
        }

        // A file only imports files that at least the same entries use, so what is used most is written first.
        var files = new List<BundledFile>();
        var texts = chunks.Values.ToDictionary(c => c, Write);
        foreach (var chunk in chunks.Values.OrderByDescending(c => System.Numerics.BitOperations.PopCount(c.Entries)).ThenBy(c => c.Entries))
        {
            var root = System.Numerics.BitOperations.PopCount(chunk.Entries) == 1 ? roots[System.Numerics.BitOperations.TrailingZeroCount(chunk.Entries)] : default;
            files.Add(Finish(chunk, texts[chunk], root.Key, root.Module));
        }

        return new(files, styles);
    }

    // Reading

    private async Task LoadAsync(IEnumerable<string> paths)
    {
        var pending = new ConcurrentDictionary<string, Task>();
        await Task.WhenAll(paths.Select(Load));

        Task Load(string path) => pending.GetOrAdd(path, p => Task.Run(async () =>
        {
            var module = await ReadAsync(p);
            _modules[p] = module;
            var names = module.Imported.Select(n => (Name: n, Resolver: _imports)).Concat(module.RequireCalls.Select(r => (r.Name, Resolver: _requires)))
                .Concat(module.ImportCalls.Select(r => (r.Name, Resolver: _imports))).DistinctBy(n => n.Name).ToList();
            var found = names.Select(n => (n.Name, Path: n.Resolver.Resolve(n.Name, p)
                ?? throw new BundleException($"{p}: '{n.Name}' can't be found. Is the package installed?"))).ToList();
            lock (pending)
            {
                foreach (var (name, dependency) in found)
                {
                    _paths[(module, name)] = dependency;
                }
            }

            // Modules can import each other, so nobody waits for the others here.
            foreach (var (_, dependency) in found)
            {
                _ = Load(dependency);
            }
        }));

        // More can be added while waiting.
        for (var count = 0; count != pending.Count;)
        {
            count = pending.Count;
            await Task.WhenAll(pending.Values.ToArray());
        }

        foreach (var ((module, name), path) in _paths)
        {
            module.Dependencies[name] = _modules[path];
        }
    }

    private readonly Dictionary<(Module, string), string> _paths = [];

    private async Task<Module> ReadAsync(string path)
    {
        var other = _options.Load?.Invoke(path);
        path = path.Split('?')[0];
        var source = other ?? await File.ReadAllTextAsync(path);
        var extension = Path.GetExtension(path);
        var package = _imports.PackageOf(path);
        switch (extension)
        {
            case ".css":
                if (path.EndsWith(".module.css", StringComparison.Ordinal))
                {
                    throw new BundleException($"{path}: CSS modules aren't supported yet.");
                }

                source = "";
                break;
            case ".json":
                source = $"module.exports = {source}";
                break;
            case not (".js" or ".mjs" or ".cjs" or ".jsx" or ".ts" or ".mts" or ".cts" or ".tsx"):
                throw new BundleException($"{path}: Files of this kind can't be imported yet.");
        }

        try
        {
            var refresh = path.Replace('\\', '/').Contains("/node_modules/", StringComparison.Ordinal) ? null : _options.RefreshSource;
            if (extension is ".ts" or ".mts" or ".cts" or ".tsx" or ".jsx" || refresh is not null && extension is ".js" or ".mjs")
            {
                source = Compiler.Compile(source, path, new() { JsxImportSource = _options.JsxImportSource, RefreshSource = refresh }).Code;
            }

            var tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false));
            var isModule = extension == ".css" || tree.HasModuleSyntax
                || extension != ".cjs" && !tree.References.Exists(r => r.Ident.Text is "module" or "exports" or "require" && r.Scope.Find(r.Ident.Text) is null);
            var module = new Module
            {
                Path = path, Source = source, Tree = tree, IsCommonJs = !isModule,
                IsNodeModule = extension == ".mjs" || package?.IsModule == true,
                HasSideEffects = extension != ".css" && package?.HasSideEffects(path) != false,
            };
            module.Scan(_options.Constants);
            return module;
        }
        catch (SyntaxException e)
        {
            throw new BundleException($"{path}({e.Line},{e.Column}): error : {e.Message}");
        }
    }

    // Choosing what is needed

    private void Include(Module module, ulong entry, bool isEntry = false)
    {
        // It can go deep, so there is a list of what is left to do and no recursion.
        var work = new Stack<object>();
        AddModule(module);
        if (isEntry && !module.IsCommonJs)
        {
            foreach (var name in module.AllExports())
            {
                Add(module.Find(name));
            }
        }

        while (work.TryPop(out var next))
        {
            if (next is Module m)
            {
                foreach (var dependency in m.IsCommonJs ? m.Dependencies.Values : m.Imported.Select(n => m.Dependencies[n]))
                {
                    if (m.IsCommonJs || dependency.HasSideEffects)
                    {
                        AddModule(dependency);
                        AddNamespaceIfRequired(m, dependency);
                    }
                }

                foreach (var part in m.Parts.Where(p => !p.IsPure))
                {
                    AddPart(part);
                }
            }
            else if (next is Part p)
            {
                var of = p.Module;
                foreach (var symbol in p.Uses)
                {
                    Add(of.Imports.TryGetValue(symbol, out var import) ? import.Module.Find(import.Name) : new(of, symbol, null));
                }

                foreach (var (from, name) in p.Members)
                {
                    Add(from.Find(name));
                }

                foreach (var symbol in p.Declares)
                {
                    Add(new(of, symbol, null));
                }

                foreach (var required in p.Requires)
                {
                    AddModule(required);
                    AddNamespaceIfRequired(null, required);
                }
            }
        }

        void AddNamespaceIfRequired(Module? by, Module required)
        {
            if (by is null || by.IsCommonJs)
            {
                Add(new(required, null, "*"));
            }
        }

        void AddModule(Module next)
        {
            if ((next.Entries & entry) == 0)
            {
                next.Entries |= entry;
                work.Push(next);
            }
        }

        void AddPart(Part part)
        {
            if ((part.Entries & entry) == 0)
            {
                part.Entries |= entry;
                work.Push(part);
            }
        }

        void Add(Target? target)
        {
            if (target is not { } found)
            {
                return;
            }

            AddModule(found.Module);
            if (found.Symbol is not null)
            {
                foreach (var part in found.Module.Parts.Where(p => p.Declares.Contains(found.Symbol)))
                {
                    AddPart(part);
                }
            }
            else if (!found.Module.IsCommonJs && found.Name == "*" && _namespaces.Add((found.Module, entry)))
            {
                found.Module.NeedsNamespace = true;
                foreach (var name in found.Module.AllExports())
                {
                    Add(found.Module.Find(name));
                }
            }
        }
    }

    private readonly HashSet<(Module, ulong)> _namespaces = [];

    private static void Order(Module root, HashSet<Module> visited, List<Module> order)
    {
        var stack = new Stack<(Module Module, IEnumerator<Module> Next)>();
        void Enter(Module module)
        {
            if (visited.Add(module))
            {
                stack.Push((module, module.Imported.Concat(module.RequireCalls.Select(r => r.Name)).Concat(module.ImportCalls.Select(r => r.Name))
                    .Select(n => module.Dependencies[n]).GetEnumerator()));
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

    private static List<string> StylesOf(Module root)
    {
        var order = new List<Module>();
        Order(root, [], order);
        return [.. order.Where(m => m.Path.EndsWith(".css", StringComparison.Ordinal)).Select(m => m.Path)];
    }

    // Names

    private void GiveNames(List<Module> modules)
    {
        // A name at the top of a file must not be the same as one that is used for something else inside a function.
        foreach (var module in modules)
        {
            _taken.UnionWith(module.Globals());
            if (!module.IsCommonJs)
            {
                _taken.UnionWith(module.NamesInside());
            }
        }

        foreach (var module in modules)
        {
            var file = NotInNames().Replace(Path.GetFileNameWithoutExtension(module.Path) is "index" ? Path.GetFileName(Path.GetDirectoryName(module.Path)!) : Path.GetFileNameWithoutExtension(module.Path), "_");
            file = char.IsDigit(file[0]) ? $"_{file}" : file;
            if (module.IsCommonJs)
            {
                _requireNames[module] = Unique($"require_{file}");
                continue;
            }

            if (module.NeedsNamespace)
            {
                _namespaceNames[module] = Unique($"{file}_exports");
            }

            foreach (var symbol in module.Tree.Scope.Symbols?.Values ?? Enumerable.Empty<Symbol>())
            {
                if (!module.Imports.ContainsKey(symbol))
                {
                    _names[symbol] = Unique(symbol.Name == "*default" ? $"{file}_default" : symbol.Name);
                }
            }
        }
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

    private Output Write(Chunk chunk)
    {
        var output = new Output();
        foreach (var module in chunk.Modules)
        {
            string Use(Module owner, string name)
            {
                if (_chunkOf[owner] is var other && other != chunk)
                {
                    if (!chunk.Imports.TryGetValue(other, out var names))
                    {
                        chunk.Imports[other] = names = new(StringComparer.Ordinal);
                    }

                    names.Add(name);
                    lock (other.Exports)
                    {
                        other.Exports.Add(name);
                    }
                }

                return name;
            }

            string Require(Module other) => other.IsCommonJs ? $"{Use(other, _requireNames[other])}()" : $"__toCommonJS({Use(other, _namespaceNames[other])})";

            string ValueOf(Target target, Dictionary<Module, string> imported) =>
                target.Symbol is { } symbol ? Use(target.Module, _names[symbol])
                : target.Module.IsCommonJs ? target.Name == "*" ? imported[target.Module] : Text.IsIdentifier(target.Name!) ? $"{imported[target.Module]}.{target.Name}" : $"{imported[target.Module]}[{Text.Quote(target.Name!)}]"
                : Use(target.Module, _namespaceNames[target.Module]);

            output.Write($"\n// {Path.GetRelativePath(Environment.CurrentDirectory, module.Path).Replace('\\', '/')}\n");
            output.From(module.Path, module.Source);
            string RequireOrImport(Module other, bool isImport) => isImport
                ? $"Promise.resolve().then(() => {(other.IsCommonJs ? $"__toESM({Require(other)})" : Use(other, _namespaceNames[other]))})"
                : Require(other);
            if (module.IsCommonJs)
            {
                output.Write($"var {_requireNames[module]} = __commonJS(function (exports, module) {{\n");
                module.Write(output, _ => "", (_, _) => "", RequireOrImport);
                output.Write("\n});\n");
                continue;
            }

            // The scripts that it uses, also through other modules, run here if they haven't already.
            var scripts = new Dictionary<Module, string>();
            foreach (var script in ScriptsOf(module))
            {
                scripts[script] = Unique($"import_{_requireNames[script]["require_".Length..]}");
                output.Write($"var {scripts[script]} = __toESM({Require(script)}{(module.IsNodeModule ? ", 1" : "")});\n");
            }

            // What is imported but not used can still need to be loaded first.
            foreach (var dependency in module.Imported.Select(n => module.Dependencies[n]).Where(d => d.Entries != 0 && _chunkOf[d] != chunk))
            {
                chunk.Imports.TryAdd(_chunkOf[dependency], new(StringComparer.Ordinal));
            }

            if (module.NeedsNamespace)
            {
                var names = module.AllExports().Select(n => (Name: n, Target: module.Find(n))).Where(e => e.Target is not null)
                    .Select(e => $"\n  {(Text.IsIdentifier(e.Name) ? e.Name : Text.Quote(e.Name))}: () => {ValueOf(e.Target!.Value, scripts)}");
                output.Write($"var {_namespaceNames[module]} = {{}};\n__export({_namespaceNames[module]}, {{{string.Join(",", names)}\n}});\n");
            }

            module.Write(output, symbol => _names[symbol], (target, name) => target is { } found ? ValueOf(found, scripts) : "void 0", RequireOrImport);
        }

        return output;
    }

    /// <summary>The CommonJS modules that something in the module is imported from.</summary>
    private static IEnumerable<Module> ScriptsOf(Module module)
    {
        var used = new HashSet<Module>();
        foreach (var (from, name) in module.Imports.Values.Concat(module.ReExports.Values).Concat(module.Parts.SelectMany(p => p.Members)))
        {
            if (from.Find(name) is { Module.IsCommonJs: true } target)
            {
                used.Add(target.Module);
            }
        }

        // They run in the order of the imports.
        var direct = module.Imported.Select(n => module.Dependencies[n]).Where(d => d.IsCommonJs && d.Entries != 0).Distinct().ToList();
        return direct.Concat(used.Except(direct));
    }

    private BundledFile Finish(Chunk chunk, Output body, string? entry, Module? root)
    {
        var code = body.ToString();
        var before = new StringBuilder();
        var imports = chunk.Imports.OrderBy(i => i.Key.Name, StringComparer.Ordinal).ToList();
        foreach (var (other, names) in imports)
        {
            before.Append(names.Count == 0 ? $"import \"./{other.Name}\";\n" : $"import {{ {string.Join(", ", names)} }} from \"./{other.Name}\";\n");
        }

        foreach (var (name, helper) in s_helpers)
        {
            if (code.Contains(name + "(", StringComparison.Ordinal))
            {
                before.Append(helper).Append('\n');
            }
        }

        var after = new StringBuilder();
        var exports = chunk.Exports.Select(e => e).ToList();
        if (root is { IsCommonJs: true })
        {
            after.Append(_options.IsScript ? $"{_requireNames[root]}();\n" : $"export default {_requireNames[root]}();\n");
        }
        else if (root is not null && !_options.IsScript)
        {
            exports.AddRange(root.AllExports().Select(n => (Name: n, Target: root.Find(n))).Where(e => e.Target is { Symbol: not null } target && _chunkOf[target.Module] == chunk)
                .Select(e => _names[e.Target!.Value.Symbol!] is var name && name == e.Name ? name : $"{name} as {(Text.IsIdentifier(e.Name) ? e.Name : Text.Quote(e.Name))}"));
        }

        if (exports.Count > 0)
        {
            after.Append($"export {{ {string.Join(", ", exports.Distinct())} }};\n");
        }

        if (_options.IsScript)
        {
            before.Insert(0, "(() => {\n");
            after.Append("})();\n");
        }

        code = $"{before}{code}{after}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..8];
        chunk.Name = _options.IsScript ? $"{entry}.js" : $"{entry ?? "shared"}-{hash}.js";
        return new(chunk.Name, entry, code, body.Map(before.ToString().Count(c => c == '\n')), [.. imports.Select(i => i.Key.Name)]);
    }

    private static readonly (string Name, string Code)[] s_helpers =
    [
        ("__commonJS", "var __commonJS = (run, module) => () => (module || run.call((module = { exports: {} }).exports, module.exports, module), module.exports);"),
        ("__export", "var __export = (target, all) => { for (var name in all) Object.defineProperty(target, name, { get: all[name], enumerable: true }); };"),
        ("__toESM", """
            var __toESM = (module, isNode) => {
              var target = module != null ? Object.create(Object.getPrototypeOf(module)) : {};
              if (isNode || !module || !module.__esModule) Object.defineProperty(target, "default", { value: module, enumerable: true });
              if (module && typeof module === "object" || typeof module === "function")
                for (let key of Object.getOwnPropertyNames(module))
                  if (!Object.hasOwn(target, key)) Object.defineProperty(target, key, { get: () => module[key], enumerable: true });
              return target;
            };
            """),
        ("__toCommonJS", "var __toCommonJS = (module) => Object.defineProperties(Object.defineProperty({}, \"__esModule\", { value: true }), Object.getOwnPropertyDescriptors(module));"),
    ];

    [GeneratedRegex("[^A-Za-z0-9_$]")]
    private static partial Regex NotInNames();
}
