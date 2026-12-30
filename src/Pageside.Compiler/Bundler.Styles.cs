using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Pageside.Compiler;

/// <param name="Name">The name of the file, with a hash of what is in it.</param>
/// <param name="Path">Where it is copied from.</param>
public sealed record Asset(string Name, string Path);

/// <summary>What the CSS and the JavaScript use besides each other.</summary>
public sealed partial class Bundler
{
    private static readonly HashSet<string> s_assets = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aac", ".apng", ".avif", ".bmp", ".cur", ".eot", ".flac", ".gif", ".ico", ".jpeg", ".jpg", ".mp3", ".mp4", ".ogg", ".otf", ".pdf", ".png", ".svg", ".ttf", ".wasm", ".wav",
        ".webm", ".webmanifest", ".webp", ".woff", ".woff2",
    };

    private readonly ConcurrentDictionary<string, Task<Asset>> _assets = new();
    private readonly HashSet<Asset> _used = [];

    /// <summary>Whether a file is an image, a font or such, and is copied as it is.</summary>
    internal static bool IsAsset(string path) => s_assets.Contains(Path.GetExtension(path));

    private Task<Asset> AssetAsync(string path) => _assets.GetOrAdd(path, async p =>
        new($"{Path.GetFileNameWithoutExtension(p)}-{Hash(await File.ReadAllBytesAsync(p))}{Path.GetExtension(p)}", p));

    private string UrlOf(Asset asset, string otherwise) =>
        (_options.PublicPath is { Length: > 0 } folder ? folder.TrimEnd('/') + "/" : otherwise) + Uri.EscapeDataString(asset.Name);

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content))[..8];

    /// <summary>Reads a CSS file, and gives what JavaScript gets when it imports it.</summary>
    private async Task<(Stylesheet Sheet, List<StyleImport> Imports, List<Asset> Assets, string Script)> ReadStylesAsync(string path, string source)
    {
        var (sheet, script) = path.EndsWith(".module.css", StringComparison.Ordinal) ? ReadModule() : (CssParser.Parse(NameOf(path), source), "");
        if (FindTailwind(sheet.Nodes) is { } rule)
        {
            // Browsers would only leave it out, and the page would have no classes.
            throw new BundleException(BundleError.At(path, source, rule.Start, $"'@{rule.Name}' is for Tailwind, which hasn't made CSS of this file."));
        }

        var imports = new List<StyleImport>();
        var isBefore = true;
        sheet.Nodes = sheet.Nodes.FindAll(node =>
        {
            // Those that come after other rules do nothing.
            isBefore &= node is CssAtRule { Name: "charset" or "import" } or CssAtRule { Name: "layer", Items: null };
            if (isBefore && node is CssAtRule { Name: "import" } import && Import(import) is { } found)
            {
                imports.Add(found);
            }

            return node is not CssAtRule { Name: "charset" or "import" };
        });

        var assets = new List<Asset>();
        foreach (var token in UrlsIn(sheet.Nodes))
        {
            var end = token.Text.AsSpan().IndexOfAny('?', '#');
            var name = end < 0 ? token.Text : token.Text[..end];
            if (name == "" || IsOutside(name))
            {
                continue;
            }

            var file = Find(_files.Styles, name, path)
                ?? throw new BundleException(BundleError.At(path, source, token.Start, WhyNot(_files.Styles, name, path)) with { Import = name });
            if (!IsAsset(file.Split('?')[0]))
            {
                // Everybody can read what is copied, and tools such as Tailwind put CSS from packages in the app's own.
                if (Resolver.IsInPackage(path))
                {
                    continue;
                }

                throw new BundleException(BundleError.At(path, source, token.Start, $"'{name}' isn't an image, a font or such, so it isn't copied for the browser.") with { Import = name });
            }

            var asset = await AssetAsync(file.Split('?')[0]);
            assets.Add(asset);
            token.Text = UrlOf(asset, "") + (end < 0 ? "" : token.Text[end..]);
        }

        sheet.Nodes = CssLowerer.Lower(sheet.Nodes);
        sheet.Nodes = _options.IsMinified ? CssMinifier.Minify(sheet.Nodes) : sheet.Nodes;
        return (sheet, imports, assets, script);

        (Stylesheet, string) ReadModule()
        {
            try
            {
                return CssModule.Read(NameOf(path), source, PrefixOf(path));
            }
            catch (SyntaxException e)
            {
                throw new BundleException(BundleError.At(path, source, e.Position, e.Message));
            }
        }
    }

    private string PrefixOf(string path)
    {
        var name = NotInNames().Replace(NameOf(path)[..^".css".Length], "_") + "_";
        return char.IsAsciiDigit(name[0]) ? $"_{name}" : name;
    }

    /// <summary>Whether it is an address for the browser, and not a file here.</summary>
    internal static bool IsOutside(string url) => url[0] is '/' or '#' || url.IndexOf(':') is > 1 and var colon && url.AsSpan(0, colon).IndexOfAny('/', '.') < 0;

    /// <summary>The first rule that only Tailwind understands. @apply --name is something else, which some old packages have.</summary>
    private static CssAtRule? FindTailwind(IEnumerable<CssNode> nodes) => nodes.Select(n => n switch
    {
        CssAtRule { Name: "tailwind" or "theme" } rule => rule,
        CssAtRule { Name: "apply", Prelude: [{ Kind: not C.Parens } first, ..] } rule when !first.Text.StartsWith("--", StringComparison.Ordinal) => rule,
        CssAtRule { Items: { } items } => FindTailwind(items),
        CssRule rule => FindTailwind(rule.Items),
        _ => null,
    }).FirstOrDefault(r => r is not null);

    private static IEnumerable<CssToken> UrlsIn(IEnumerable<CssNode> nodes) => nodes.SelectMany(n => n switch
    {
        CssDeclaration declaration => In(declaration.Value),
        CssRule rule => UrlsIn(rule.Items),
        CssAtRule { Items: { } items } => UrlsIn(items),
        _ => [],
    });

    private static IEnumerable<CssToken> In(List<CssToken> tokens) => tokens.SelectMany(t => t.Kind == C.Url ? [t] : t.Items is null ? [] : In(t.Items));

    /// <summary>@import './a.css' layer(a) supports(display: grid) screen</summary>
    private static StyleImport? Import(CssAtRule import)
    {
        if (import.Prelude is not [{ Kind: C.String or C.Url, Text: var name, Start: var start }, .. var rest] || name == "")
        {
            return null;
        }

        var around = new List<CssAtRule>();
        if (rest is [{ Kind: C.Ident or C.Function } layer, ..] && layer.Text.Equals("layer", StringComparison.OrdinalIgnoreCase))
        {
            around.Add(Rule("layer", layer.Items ?? []));
            rest = rest[1..];
        }

        if (rest is [{ Kind: C.Function } supports, ..] && supports.Is(C.Function, "supports"))
        {
            // The parentheses can be left out around one property.
            around.Insert(0, Rule("supports", supports.Items!.Exists(t => t.Kind == C.Colon) ? [new(C.Parens, "") { Items = supports.Items }] : supports.Items));
            rest = rest[1..];
        }

        if (rest.Count > 0)
        {
            around.Insert(0, Rule("media", rest));
        }

        return new(name, start, IsOutside(name), around);

        CssAtRule Rule(string name, List<CssToken> prelude) => new() { Sheet = import.Sheet, Start = import.Start, Name = name, Prelude = prelude, Items = [] };
    }

    /// <summary>Puts the CSS that an entry imports in one file.</summary>
    /// <param name="root">The entry.</param>
    /// <param name="enters">Whether a module, or something that it imports, can have CSS.</param>
    private BundledFile? WriteStyles(Root root, Func<Module, bool> enters)
    {
        // The JavaScript tells the order, and each file is there once, after the ones that it imports.
        var order = new List<Module>();
        Order(root.Module, [], order, withLoaded: true, enters);
        var wanted = order.Where(m => m.IsIncluded).SelectMany(m => m.Dependencies.Values).Append(root.Module).ToHashSet();
        var pieces = new List<(Module Module, List<CssNode> Nodes, List<CssAtRule> Around)>();
        var outside = new List<CssNode>();
        foreach (var module in order.Where(m => m.Sheet is not null && wanted.Contains(m)))
        {
            Add(module, [], []);
        }

        if (pieces.Count + outside.Count == 0)
        {
            return null;
        }

        // If CSS is imported twice, the last time counts. The order of layers comes from the first time, so then both stay.
        var seen = new HashSet<string>();
        for (var i = pieces.Count - 1; i >= 0; i--)
        {
            var (module, nodes, around) = pieces[i];
            if (!seen.Add($"{module.Path}{CssPrinter.TextOf(around)}{nodes == module.Sheet!.Nodes}") && !around.Concat(nodes).Any(HasLayer))
            {
                pieces.RemoveAt(i);
            }
        }

        _used.UnionWith(pieces.SelectMany(p => p.Module.Assets));
        var output = new Output();
        var printer = new CssPrinter(output, _options.IsMinified, hasMap: !_options.IsMinified);
        printer.Print(outside);
        foreach (var (module, nodes, around) in pieces)
        {
            if (!_options.IsMinified)
            {
                output.Write($"/* {NameOf(module.Path)} */\n{string.Concat(module.Sheet!.Licenses.Select(l => l + "\n"))}");
            }

            printer.Print(around.AsEnumerable().Reverse().Aggregate(nodes, (inside, rule) =>
                [new CssAtRule { Sheet = rule.Sheet, Start = rule.Start, Name = rule.Name, Prelude = rule.Prelude, Items = inside }]));
        }

        var code = output.ToString();
        if (_options.IsMinified)
        {
            code = string.Join('\n', pieces.SelectMany(p => p.Module.Sheet!.Licenses).Distinct().Prepend(code)) + "\n";
        }

        // The page can have another encoding.
        var charset = code.AsSpan().ContainsAnyExceptInRange('\0', '\u007f') ? "@charset \"utf-8\";\n" : "";
        code = charset + code;
        return new(_options.IsScript ? $"{root.Name}.css" : $"{root.Name}-{Hash(Encoding.UTF8.GetBytes(code))}.css", root.Name, code,
            _options.IsMinified ? null : output.Map(charset == "" ? 0 : 1), [], [.. pieces.Select(p => p.Module.Path).Distinct()]);

        void Add(Module module, List<CssAtRule> around, List<Module> inside)
        {
            if (inside.Contains(module))
            {
                return;
            }

            // Layers can get their order before the imports.
            var sheet = module.Sheet!;
            var layers = module.StyleImports.Count == 0 ? [] : sheet.Nodes.TakeWhile(n => n is CssAtRule { Name: "layer", Items: null }).ToList();
            if (layers.Count > 0)
            {
                pieces.Add((module, layers, around));
            }

            foreach (var import in module.StyleImports)
            {
                if (!import.IsOutside)
                {
                    Add(module.Dependencies[import.Name], [.. around, .. import.Around], [.. inside, module]);
                    continue;
                }

                // These have to be first in the file.
                List<CssToken> prelude = [new(C.Url, import.Name)];
                foreach (var rule in import.Around.AsEnumerable().Reverse())
                {
                    prelude.AddRange(rule.Name == "media" ? rule.Prelude : [new(rule.Name == "layer" && rule.Prelude.Count == 0 ? C.Ident : C.Function, rule.Name) { Items = rule.Prelude, HasSpace = true }]);
                }

                outside.Add(new CssAtRule { Sheet = sheet, Name = "import", Prelude = prelude });
            }

            pieces.Add((module, layers.Count == 0 ? sheet.Nodes : sheet.Nodes[layers.Count..], around));
        }

        static bool HasLayer(CssNode node) => node is CssAtRule at && (at.Name == "layer" || at.Items?.Exists(HasLayer) == true);
    }
}
