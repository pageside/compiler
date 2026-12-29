namespace Pageside.Compiler;

public sealed partial class Bundler
{
    private const string PackagesFile = "node_modules", PackagesVariable = "packages", PackagesInScript = "globalThis.__packages", Loaded = "import()";

    /// <summary>
    /// What the app's own modules use from each module in packages that they import. * is all of it. <see cref="Loaded"/> is all of it too, but
    /// not until the code runs.
    /// </summary>
    private readonly Dictionary<Module, SortedSet<string>> _fromPackages = [];

    /// <summary>What there is in packages, and what that imports. Aliases can lead from there to the app's own files.</summary>
    private readonly HashSet<Module> _inPackages = [];
    private Packages? _packages;

    /// <summary>The file with packages, and what it was made for.</summary>
    /// <param name="Uses">What the app used, by what the modules are called.</param>
    /// <param name="Files">What it was made of.</param>
    /// <param name="Included">The modules that are in it.</param>
    /// <param name="Name">What it is called.</param>
    /// <param name="Bundle">The file, and what it loads when it runs.</param>
    internal sealed record Packages(Dictionary<string, SortedSet<string>> Uses, Dictionary<string, ModuleFile> Files, HashSet<string> Included, string Name, Bundle Bundle);

    /// <summary>Finds the modules that aren't in packages. What those import from packages is only known by its names.</summary>
    private HashSet<Module> FindOwn(List<Root> roots)
    {
        _inPackages.UnionWith(_modules.Values.Where(m => Resolver.IsInPackage(m.Id) && !_entries.Contains(m.Id)));
        AddAll(_inPackages, d => !_entries.Contains(d.Id));
        var own = roots.Select(r => r.Module).ToHashSet();
        AddAll(own, d => !_inPackages.Contains(d));
        foreach (var module in own.SelectMany(m => m.Dependencies.Values).Where(_inPackages.Contains))
        {
            // Nothing is known about when it runs.
            (module.IsApart, module.IsLazy) = (true, !module.IsCommonJs);
        }

        return own;

        static void AddAll(HashSet<Module> modules, Func<Module, bool> isOne)
        {
            var work = new Stack<Module>(modules);
            while (work.TryPop(out var module))
            {
                foreach (var dependency in module.Dependencies.Values.Where(d => isOne(d) && modules.Add(d)))
                {
                    work.Push(dependency);
                }
            }
        }
    }

    /// <param name="module">A module in the file with packages.</param>
    /// <param name="name">What is used of it, if it doesn't only have to run.</param>
    private void UsePackage(Module module, string? name)
    {
        if (!_fromPackages.TryGetValue(module, out var names))
        {
            _fromPackages[module] = names = new(StringComparer.Ordinal);
        }

        if (name != Loaded && (module.IsCommonJs || !_options.IsScript))
        {
            names.Add("*");
        }

        if (name == Loaded || name is not null && !module.IsCommonJs)
        {
            names.Add(name);
        }
    }

    /// <summary>The code for a function that gives a module in the file with packages.</summary>
    private string FromPackages(Chunk chunk, Module module, string? how = null)
    {
        chunk.Packages ??= _options.IsScript ? PackagesInScript : Unique($"__{PackagesVariable}");
        return $"{chunk.Packages}[{Text.Quote(KeyOf(module, how))}]";
    }

    private string KeyOf(Module module, string? how = null) => how is null ? NameOf(module.Id) : $"{how} {NameOf(module.Id)}";

    /// <summary>Gives the file with packages, which is the same as the last time unless something in it has to be another.</summary>
    private Packages GetPackages()
    {
        foreach (var (module, names) in _fromPackages.Where(p => p.Value.Contains("*") && p.Value.Count > 1))
        {
            // What is left is what a script gives through the module, which nobody knows the names of.
            names.ExceptWith(module.AllExports());
        }

        // A script only runs what is asked for, so there can be more in it. ES modules run at once, also those that are wrong.
        var uses = _fromPackages.ToDictionary(p => p.Key.Id, p => p.Value);
        if (_files.Packages is { } last && (_options.IsScript || last.Uses.Count == uses.Count)
            && uses.All(u => last.Uses.TryGetValue(u.Key, out var names) && (_options.IsScript ? names.IsSupersetOf(u.Value) : names.SetEquals(u.Value)))
            && last.Files.All(f => !_modules.TryGetValue(f.Key, out var module) || module.File == f.Value))
        {
            return last;
        }

        // In the same order whoever imports them, so that the name of the file is the same too.
        var (starts, properties) = (new List<string>(), new List<string>());
        var dependencies = new Dictionary<string, Module>();
        var bundler = new Bundler(_options with { Entries = new Dictionary<string, string>(), HasPackagesApart = false });
        foreach (var (module, names) in _fromPackages.OrderBy(p => NameOf(p.Key.Id), StringComparer.Ordinal))
        {
            var copy = bundler.Copy(module, _modules);
            if (names.Contains(Loaded))
            {
                Add(copy, KeyOf(module, Loaded), name => $"import({name})");
            }

            var known = names.Where(n => n is not ("*" or Loaded)).ToList();
            if (known.Count > 0 || !names.Contains("*") && !names.Contains(Loaded))
            {
                copy = bundler.Choose(copy, known, names.Contains("*"));
            }
            else if (!names.Contains("*"))
            {
                continue;
            }

            Add(copy, KeyOf(module), _options.IsScript || module.IsCommonJs ? name => $"require({name})" : name =>
            {
                starts.Add($"import * as {PackagesVariable}{starts.Count} from {name};\n");
                return $"{PackagesVariable}{starts.Count - 1}";
            });
        }

        var target = _options.IsScript ? PackagesInScript : $"export const {PackagesVariable}";
        var entry = bundler.Write(Path.Combine(_root, "node_modules", ".packages.js"), $"{string.Concat(starts)}{target} = {{{string.Concat(properties)}\n}};\n", dependencies);
        var bundle = bundler.Make([new(PackagesFile, entry)]);
        return _files.Packages = new(uses, bundler._modules.Values.Where(m => _modules.ContainsKey(m.Id)).ToDictionary(m => m.Id, m => m.File),
            [.. bundler._modules.Values.Where(m => m.IsIncluded).Select(m => m.Id)], bundle.Files.Single(f => f.Entry is not null).Name,
            bundle with { Files = [.. bundle.Files.Select(f => f with { Entry = null })] });

        void Add(Module module, string key, Func<string, string> code)
        {
            var name = $"{dependencies.Count}";
            dependencies[name] = module;
            properties.Add($"\n  {Text.Quote(key)}: () => {code($"\"{name}\"")},");
        }
    }

    /// <summary>Takes a module from another bundle, with all that it imports. Only what files say by themselves can be in several.</summary>
    private Module Copy(Module module, IReadOnlyDictionary<string, Module> others)
    {
        var work = new Stack<Module>();
        var copy = Get(module);
        while (work.TryPop(out var next))
        {
            foreach (var (name, dependency) in others[next.Id].Dependencies)
            {
                next.Dependencies[name] = Get(dependency);
            }
        }

        return copy;

        Module Get(Module other)
        {
            if (!_modules.TryGetValue(other.Id, out var known))
            {
                _modules[other.Id] = known = new(other.File, other.Id);
                work.Push(known);
            }

            return known;
        }
    }

    /// <summary>A module that only exports what is used of another one.</summary>
    /// <param name="module">The other module.</param>
    /// <param name="names">What is used.</param>
    /// <param name="hasAll">Whether all else that is known to be there is used too.</param>
    private Module Choose(Module module, List<string> names, bool hasAll)
    {
        // * doesn't have the default export.
        var exports = (hasAll && module.Find("default") is not null ? names.Prepend("default") : names).Select(n => Text.IsIdentifier(n) ? n : Text.Quote(n)).ToList();
        return Write($"{module.Id}.used.js", (hasAll ? "export * from \"0\";\n" : "import \"0\";\n") + (exports.Count > 0 ? $"export {{ {string.Join(", ", exports)} }} from \"0\";\n" : ""),
            new Dictionary<string, Module> { ["0"] = module });
    }

    /// <summary>Adds a module that isn't a file.</summary>
    private Module Write(string path, string source, Dictionary<string, Module> dependencies)
    {
        var file = new ModuleFile
        {
            Path = path, Original = new(NameOf(path), source), Source = source, Tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false)), IsCommonJs = false,
            // It imports in place of the app's own files.
            IsNodeModule = _files.Imports.PackageOf(Path.Combine(_root, "index.js"))?.IsModule == true, HasSideEffects = true,
        };
        file.Scan(_options.Constants, hasMeta: false);
        var module = _modules[path] = new(file, path);
        foreach (var (name, dependency) in dependencies)
        {
            module.Dependencies[name] = dependency;
        }

        return module;
    }

    /// <summary>Finds out which modules have to be looked through for CSS. Most packages have none.</summary>
    private Func<Module, bool> FindStyles()
    {
        if (!_options.HasPackagesApart)
        {
            return _ => true;
        }

        var found = _inPackages.Where(m => m.Sheet is not null).ToHashSet();
        if (found.Count > 0)
        {
            var importers = _inPackages.SelectMany(m => m.Dependencies.Values.Select(d => (Module: m, Dependency: d))).ToLookup(p => p.Dependency, p => p.Module);
            var work = new Stack<Module>(found);
            while (work.TryPop(out var module))
            {
                foreach (var importer in importers[module].Where(found.Add))
                {
                    work.Push(importer);
                }
            }

            foreach (var module in found)
            {
                module.IsIncluded |= _packages?.Included.Contains(module.Id) == true;
            }
        }

        return module => !_inPackages.Contains(module) || found.Contains(module);
    }
}
