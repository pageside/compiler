using System.Text.Json;

namespace Pageside.Compiler.Tests;

/// <summary>What a program that builds an app again and again needs besides the files.</summary>
public sealed class AppTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pageside-compiler").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task OnlyWhatHasChangedIsReadAgain()
    {
        Write("node_modules/lib/package.json", """{ "main": "a.js" }""");
        Write("node_modules/lib/a.js", "exports.a = require('./b')");
        Write("node_modules/lib/b.js", "module.exports = 'b'");
        Write("main.tsx", "import { a } from 'lib'; import { c } from './c'; import './main.css'; import text from './text.txt'; log(a, c as string, text)");
        Write("c.ts", "export const c: string = 'c'");
        Write("main.css", "a { b: url(logo.svg) }");
        Write("logo.svg", "<svg/>");
        Write("text.txt", "\"text\"\n");
        var options = Options("main.tsx") with { Cache = new(), IsScript = true };
        var first = await Bundler.BundleAsync(options);
        Assert.Equal("b,c,\"text\"\n", BundlerTests.Run(first.Files[0].Code));
        Assert.Equal(first.Files[0].Code, (await Bundler.BundleAsync(options)).Files[0].Code);

        // The same cache can be used with other options.
        var small = await Bundler.BundleAsync(options with { IsMinified = true });
        Assert.Equal((await Bundler.BundleAsync(options with { IsMinified = true, Cache = null })).Files[0].Code, small.Files[0].Code);

        Write("c.ts", "import { d } from './d'; export const c: string = 'changed' + d");
        Write("d.ts", "export const d = 'd'");
        Write("logo.svg", "<svg></svg>");
        Write("text.txt", "");
        var next = await Bundler.BundleAsync(options);
        Assert.Equal("b,changedd,", BundlerTests.Run(next.Files[0].Code));
        Assert.NotEqual(first.Assets.Single().Name, next.Assets.Single().Name);
        Assert.Contains(next.Assets.Single().Name, next.Styles.Single().Code);
        Assert.Equal((await Bundler.BundleAsync(options with { Cache = null })).Files[0].Code, next.Files[0].Code);
    }

    [Theory]
    [InlineData("@some/lib/parts/state.js")]
    [InlineData("@some/lib/parts/../parts/state.js")]
    [InlineData("parts/state")]
    [InlineData("parts/../parts/state")]
    public async Task AFileIsOnlyThereOnceHoweverItIsImported(string name)
    {
        // On Windows, the names have other slashes than the paths.
        Write("tsconfig.json", """{ "compilerOptions": { "baseUrl": "./app" } }""");
        foreach (var folder in new[] { "node_modules/@some/lib", "app" })
        {
            Write($"{folder}/parts/state.js", "export const state = { count: 0 }");
            Write($"{folder}/index.js", "import { state } from './parts/state.js'; export const add = () => ++state.count");
        }

        Write("main.ts", $"import {{ add }} from '{(name[0] == '@' ? "@some/lib" : "./app/index.js")}'; import {{ state }} from '{name}'; add(); log(state.count)");
        var bundle = await Bundler.BundleAsync(Options("main.ts") with { IsScript = true });
        Assert.Equal("1", BundlerTests.Run(bundle.Files[0].Code));
        Assert.Equal(3, bundle.Modules.Count);
        Assert.All(bundle.Modules.Keys, path => Assert.Equal(Path.GetFullPath(path), path));
    }

    [Fact]
    public async Task ManyBundlesCanBeMadeAtTheSameTime()
    {
        foreach (var i in Enumerable.Range(0, 20))
        {
            Write($"m{i}.ts", $"export const m{i} = {i}");
        }

        Write("main.ts", string.Concat(Enumerable.Range(0, 20).Select(i => $"import {{ m{i} }} from './m{i}'; log(m{i})\n")));
        // More than there are processors, many times, so that all threads are busy with bundles.
        foreach (var _ in Enumerable.Range(0, 20))
        {
            var bundles = Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => Bundler.BundleAsync(Options("main.ts")));
            await Task.WhenAll(bundles).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AFileCanBeThereTwiceWithOtherCode()
    {
        Write("main.ts", "import { a } from './a'; log(a)");
        Write("a.ts", "export const a = 'a'");
        var code = "import * as all from './a?real'; export const a = 'not ' + all.a";
        var options = Options("main.ts") with { IsScript = true, Cache = new(), Load = path => path.EndsWith("a.ts") ? code : null };
        var bundle = await Bundler.BundleAsync(options);
        Assert.Equal("not a", BundlerTests.Run(bundle.Files[0].Code));
        Assert.Equal(["a.ts", "a.ts?real", "main.ts"], bundle.Modules.Keys.Select(m => Path.GetFileName(m)).Order(StringComparer.Ordinal));
        Assert.Equal([PathOf("a.ts?real")], bundle.Modules[PathOf("a.ts")]);
        Assert.Equal([PathOf("a.ts")], bundle.Modules[PathOf("main.ts")]);

        code = "export const a = 'other'";
        bundle = await Bundler.BundleAsync(options);
        Assert.Equal("other", BundlerTests.Run(bundle.Files[0].Code));
        Assert.Equal(2, bundle.Modules.Count);
    }

    [Fact]
    public async Task APackageCanBeThereInPlaceOfAnother()
    {
        // The first one has an own version of what the app has, but everything has to use the same.
        foreach (var folder in new[] { "node_modules/", "node_modules/lib/node_modules/" })
        {
            Write($"{folder}small/index.js", $"export const name = 'small {folder.Length}'");
            Write($"{folder}small/part.js", "export const part = 'part'");
        }

        Write("node_modules/lib/index.js", "export { name } from 'big'; export { part } from 'big/part'; export { client } from 'big/client'");
        Write("client.js", "export const client = 'client'");
        Write("main.js", "import { name, part, client } from 'lib'; import { name as own } from 'big'; log(name, part, client, own)");
        var aliases = new Dictionary<string, string> { ["big"] = "small", ["big/client$"] = PathOf("client.js") };
        Assert.Equal("small 13,part,client,small 13", BundlerTests.Run((await Bundler.BundleAsync(Options("main.js") with { IsScript = true, Aliases = aliases })).Files[0].Code));
    }

    [Fact]
    public async Task ShortNamesComeFromTheTypeScriptConfig()
    {
        Write("tsconfig.json", """
            {
              // Comments and commas at the end are allowed.
              "extends": "./config/base",
              "compilerOptions": { "paths": { "@/*": ["../missing/*", "../Pages/*"], "@/exact": ["../exact.ts"] }, },
            }
            """);
        Write("config/base.json", """{ "extends": ["own-config"], "compilerOptions": { "jsxImportSource": "own", "paths": { "gone": ["./gone.ts"] } } }""");
        Write("node_modules/own-config/tsconfig.json", """{ "compilerOptions": { "jsxImportSource": "other", "baseUrl": "${configDir}/base" } }""");
        Write("node_modules/own/jsx-runtime.js", "export const jsx = type => `own ${type}`");
        Write("node_modules/special/jsx-runtime.js", "export const jsx = type => `special ${type}`");
        Write("node_modules/@/a/index.js", "export const a = 'package'");
        Write("node_modules/lib/index.js", "export { a as fromPackage } from '@/a'");
        Write("Pages/a.ts", "export const a = 'a'");
        Write("exact.ts", "export const exact = 'exact'");
        Write("base/shared.ts", "export const shared = 'shared'");
        Write("b.tsx", "/** @jsxImportSource special */\nexport const b = <b />");
        Write("main.tsx", """
            import { a } from '@/a'
            import { exact } from '@/exact'
            import { shared } from 'shared'
            import { fromPackage } from 'lib'
            import { b } from './b'
            log(a, exact, shared, fromPackage, <i />, b)
            """);
        Assert.Equal("a,exact,shared,package,own i,special b", BundlerTests.Run((await Bundler.BundleAsync(Options("main.tsx") with { IsScript = true })).Files[0].Code));

        Write("tsconfig.json", "{\n  \"compilerOptions\": [\n}");
        var error = Assert.Single((await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(Options("main.tsx")))).Errors);
        Assert.Equal((PathOf("tsconfig.json"), 3, 1, "}"), (error.Path, error.Line, error.Column, error.LineText));
    }

    [Fact]
    public async Task AllErrorsAreFoundAtOnce()
    {
        Write("main.tsx", """
            import type { Gone } from './gone'
            import { a } from './a'
            import b, { Nope } from "./b"
            const c = import('missing/part')
            require('./required'); try { require('./optional') } catch { }
            export const all = [a, b, <Nope />] satisfies Gone[]
            """);
        Write("node_modules/react/jsx-runtime.js", "export const jsx = () => 1");
        Write("a.ts", "export const a: string = 1 +");
        Write("b.json", "{\n  \"a\": ]\n}");
        Write("main.css", "@import './none.css';\n@import url(https://example.com/a.css);\na { }");
        var options = Options("main.tsx", "main.css");
        var errors = (await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options))).Errors;
        Assert.Equal(
            [
                ("a.ts", 1, 29, null),
                ("b.json", 2, 8, null),
                ("main.css", 1, 9, "./none.css"),
                ("main.tsx", 4, 18, "missing/part"),
                ("main.tsx", 5, 9, "./required"),
            ],
            errors.Select(e => (Path.GetFileName(e.Path)!, e.Line, e.Column, e.Import)));
        Assert.Equal("  \"a\": ]", errors[1].LineText);
        Assert.StartsWith($"{PathOf("main.tsx")}(4,18): error : 'missing/part' can't be found. Is the package installed?", errors[3].ToString());
    }

    [Fact]
    public async Task WhatAModuleDoesNotExportIsAnError()
    {
        // Types that are exported again without saying so are left out, as in TypeScript.
        Write("types.ts", "export type T = 1; export const x = 1");
        Write("again.ts", "import { T } from './types'; export { T, x } from './types'; export { T as U }");
        Write("lib.cjs", "exports.a = 1");
        Write("main.ts", "import { x } from './again'\nimport { missing } from './lib.cjs'\nimport def, {\n  y as z\n} from './again'\nlog(x, missing)");
        var options = Options("main.ts") with { IsScript = true };
        Assert.Equal("1,", BundlerTests.Run((await Bundler.BundleAsync(options)).Files[0].Code));

        File.AppendAllText(PathOf("main.ts"), "\nlog(def, z)");
        var errors = (await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options))).Errors;
        Assert.Equal([(3, 8, "'./again' has no default export."), (4, 3, "'./again' doesn't export 'y'.")], errors.Select(e => (e.Line, e.Column, e.Message)));
    }

    [Fact]
    public async Task AwaitOutsideFunctionsIsAnErrorWhereNobodyCanWait()
    {
        Write("main.ts", "import { a } from './a'; log(a)");
        Write("a.ts", "type A = number\nconst f = async () => { await 1 }\nexport const a: A = 1 + await 2\nfor await (const b of []) { }");
        var options = Options("main.ts");
        Assert.Contains("await 2", (await Bundler.BundleAsync(options)).Files.Single().Code);

        var error = Assert.Single((await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options with { IsScript = true }))).Errors);
        Assert.Equal(("a.ts", 3, 25), (Path.GetFileName(error.Path), error.Line, error.Column));
        Assert.StartsWith("'await' has to be in an async function here, since all is put in one script", error.Message);

        // A module that is loaded with require is in a function.
        Write("main.ts", "import a from './lib.cjs'; log(a)");
        Write("lib.cjs", "module.exports = require('./a')");
        error = Assert.Single((await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options))).Errors);
        Assert.Contains("somebody loads this file with require", error.Message);
    }

    [Fact]
    public async Task FilesThatNoBundleHasAreErrors()
    {
        const string code = """
            const name: string = 'a'
            new Worker(new URL('./worker.ts', import.meta.url))
            log(new URL('images/a.svg', import.meta.url).href, <b />)
            log(new URL(`./${name}.svg`, import.meta.url), import(`./pages/${name}.ts`), import(('./pages/' + name) as string))
            """;
        const string right = """
            const address = 'https://example.com/a.js'
            log(import(address), import(`${address}?b`), import('/static/' + address), import(`https://example.com/${address}`))
            log(new URL('.', import.meta.url), new URL('../', import.meta.url), new URL('/a.svg', import.meta.url), new URL('./a.svg', document.baseURI))
            """;
        Write("node_modules/react/jsx-runtime.js", "export const jsx = () => 1");
        Write("main.tsx", code);
        var errors = (await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(Options("main.tsx")))).Errors;
        Assert.Equal([(2, 12), (3, 5), (4, 5), (4, 48), (4, 78)], errors.Select(e => (e.Line, e.Column)));
        Assert.Equal("The bundle doesn't have './worker.ts', so the browser won't find it.", errors[0].Message);
        Assert.Equal("The bundle doesn't have 'images/a.svg', so the browser won't find it. Import it instead: import url from './images/a.svg'", errors[1].Message);

        Write("main.tsx", right);
        await Bundler.BundleAsync(Options("main.tsx"));

        // A package can do without them, or be told where they are.
        Write("main.tsx", "import 'lib'");
        Write("node_modules/lib/index.js", "log(new URL('./worker.js', import.meta.url))");
        await Bundler.BundleAsync(Options("main.tsx"));
    }

    [Fact]
    public async Task SourceMapsLeadToWhatWasWritten()
    {
        const string source = "type A = { a: string }\nexport const Title = ({ a }: A) => <h1\n  title={a}>{fail(a)}</h1>\n";
        Write("Pages/Title.tsx", source);
        Write("node_modules/react/jsx-runtime.js", "export const jsx = () => 1");
        Write("main.js", "import { Title } from './Pages/Title'\n\n  log(Title)");
        var file = Assert.Single((await Bundler.BundleAsync(Options("main.js"))).Files);
        Assert.Equal(("Pages/Title.tsx", 3, 14), PlaceOf(file, "fail(a)"));
        Assert.Equal(("Pages/Title.tsx", 2, 36), PlaceOf(file, "/* @__PURE__ */"));
        Assert.Equal(("main.js", 3, 3), PlaceOf(file, "log(Title)"));
        var map = JsonDocument.Parse(file.Map!).RootElement;
        var sources = map.GetProperty("sources").EnumerateArray().Select(s => s.GetString()).ToList();
        Assert.Equal(source, map.GetProperty("sourcesContent")[sources.IndexOf("Pages/Title.tsx")].GetString());
    }

    [Fact]
    public async Task APackageThatIsALinkIsOnlyThereOnce()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only an administrator can make links on Windows.");
        Write("store/shared/index.js", "export { shared } from '../state.js'");
        Write("store/state.js", "log('runs'); export const shared = {}");
        foreach (var name in new[] { "a", "b" })
        {
            Write($"node_modules/{name}/index.js", "export { shared } from 'shared'");
            Directory.CreateDirectory(PathOf($"node_modules/{name}/node_modules"));
            Directory.CreateSymbolicLink(PathOf($"node_modules/{name}/node_modules/shared"), PathOf("store/shared"));
        }

        Write("main.js", "import { shared as a } from 'a'; import { shared as b } from 'b'; log(a === b)");
        Assert.Equal("runs,true", BundlerTests.Run((await Bundler.BundleAsync(Options("main.js") with { IsScript = true })).Files[0].Code));
    }

    [Fact]
    public async Task APackageCanUseItsOwnName()
    {
        Write("node_modules/lib/package.json", """{ "name": "lib", "exports": { ".": "./index.js", "./part": "./src/part.js" } }""");
        Write("node_modules/lib/index.js", "export { part } from 'lib/part'");
        Write("node_modules/lib/src/part.js", "export const part = 'part'");
        Write("main.js", "import { part } from 'lib'; log(part)");
        Assert.Equal("part", BundlerTests.Run((await Bundler.BundleAsync(Options("main.js") with { IsScript = true })).Files[0].Code));
    }

    [Theory]
    [InlineData("export { a } from '../../secret.json'", "{}")]
    [InlineData("export const a = require('./parts/../../../secret')", "{}")]
    [InlineData("export const a = await import('../..')", "{}")]
    [InlineData("export { a } from '{root}/secret.json'", "{}")]
    [InlineData("export { a } from '../../secret.json?raw'", "{}")]
    [InlineData("export { a } from '../.tool/../../secret.json'", "{}")]
    [InlineData("export { a } from 'other/../../secret.json'", "{}")]
    [InlineData("export { a } from '@some/../../../../secret.json'", "{}")]
    [InlineData("export { a } from 'alias/../secret.json'", "{}")]
    [InlineData("export { a } from '.tool/entry.js'", "{}")]
    [InlineData("export { a } from './node_modules/.tool/entry.js'", "{}")]
    [InlineData("export { a } from '#a'", """{ "imports": { "#a": "./../../secret.json" } }""")]
    [InlineData("export { a } from '#a'", """{ "imports": { "#a": "../../secret.json" } }""")]
    [InlineData("export { a } from '#a/../../secret.json'", """{ "imports": { "#a/*": "./*" } }""")]
    [InlineData("export { a } from 'b'", """{ "browser": { "b": "../../secret.json" } }""")]
    [InlineData("", """{ "main": "../../secret.json" }""")]
    [InlineData("", """{ "main": "../.." }""")]
    [InlineData("", """{ "exports": "./../../secret.json" }""")]
    [InlineData("", """{ "exports": { "default": ["../../secret.json"] } }""")]
    [InlineData("import './a.css'", "{}", "@import '../../secret.css';")]
    [InlineData("import './a.css'", "{}", "a { b: url(../../secret.png) }")]
    [InlineData("import './a.css'", "{}", "a { b: url('./../../secret.json?#a') }")]
    public async Task APackageCantReadTheFilesOfTheApp(string code, string package, string css = "")
    {
        Write("secret.json", """{ "a": "the secret" }""");
        Write("secret.css", ".secret { a: b }");
        Write("secret.png", "the secret");
        Write("package.json", """{ "main": "secret.json" }""");
        Write("node_modules/other/index.js", "");
        Write("node_modules/@some/lib/index.js", "");
        foreach (var folder in new[] { "node_modules", "node_modules/lib/node_modules" })
        {
            Write($"{folder}/.tool/entry.js", $"export {{ a }} from '{PathOf("secret.json").Replace('\\', '/')}'");
        }

        if (code != "")
        {
            Write("node_modules/lib/index.js", code.Replace("{root}", _folder.Replace('\\', '/')));
        }

        Write("node_modules/lib/a.js", "");
        Write("node_modules/lib/a.css", css);
        Write("node_modules/lib/package.json", package);
        Write("main.js", "import * as lib from 'lib'; log(lib)");
        var options = Options("main.js") with { Aliases = new Dictionary<string, string> { ["alias"] = PathOf("Pages") } };
        var error = Assert.Single((await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options))).Errors);
        Assert.Matches(package == "{}" ? "^'.+' isn't in a package. A package can only import files that are in packages.$" : "^'.+' can't be found.", error.Message);
    }

    [Fact]
    public async Task OnlyTheAppAndItsToolsCanImportAllFiles()
    {
        Write("a.json", """{ "a": 1 }""");
        Write("node_modules/.tool/entry.js", $"import a from '{PathOf("a.json").Replace('\\', '/')}'; import b from '../../a.json'; import '../lib/a.css'; import {{ c }} from 'lib'; log(a === b, c)");
        Write("node_modules/lib/package.json", """{ "browser": { "./a.json": "./a.json", "./b.js": "../../a.json" } }""");
        Write("node_modules/lib/a.json", """{ "a": 2 }""");
        Write("node_modules/lib/b.js", "export const a = 3");
        Write("node_modules/lib/a.css", "@import '../other/a.css';");
        Write("node_modules/lib/index.js", """
            import { a } from '../other/parts'
            import b from './a.json'
            import * as d from './b.js'
            let c = 'none'
            try { c = require('../../a.json') } catch { }
            export { c }
            log(a, b.a, d.a)
            """);
        Write("node_modules/other/parts/package.json", """{ "main": "../a.js" }""");
        Write("node_modules/other/a.js", "export const a = 1");
        Write("node_modules/other/a.css", ".a { b: c }");
        var options = Options("node_modules/.tool/entry.js") with { Cache = new(), IsScript = true };
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var bundle = await Bundler.BundleAsync(options);
            Assert.Equal("1,2,3,true,none", BundlerTests.Run(bundle.Files[0].Code));
            Assert.Contains(".a", bundle.Styles[0].Code);
        }

        // It isn't an entry of this one, even if it is known what it imports.
        Write("node_modules/lib/index.js", "import '.tool/entry.js'");
        Write("main.js", "import 'lib'");
        var error = await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options with { Entries = Options("main.js").Entries }));
        Assert.All(error.Errors, e => Assert.Equal(PathOf("node_modules/.tool/entry.js"), e.Path));
        Assert.Equal(2, error.Errors.Count);

        // An entry that npm has put there is still a package.
        Write("node_modules/lib/index.js", "import '../../a.json'");
        await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(Options("node_modules/lib/index.js")));
    }

    /// <summary>Where some code in the bundle comes from, by its source map.</summary>
    private static (string File, int Line, int Column) PlaceOf(BundledFile file, string code)
    {
        var before = file.Code[..file.Code.IndexOf(code, StringComparison.Ordinal)];
        var (line, column) = (before.Count(c => c == '\n'), before.Length - before.LastIndexOf('\n') - 1);
        var map = JsonDocument.Parse(file.Map!).RootElement;
        var (at, found) = (new int[4], new int[4]);
        foreach (var (number, segments) in map.GetProperty("mappings").GetString()!.Split(';').Index())
        {
            at[0] = 0;
            foreach (var segment in segments.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var (part, value, shift) = (0, 0, 0);
                foreach (var digit in segment.Select(c => "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".IndexOf(c)))
                {
                    value |= (digit & 31) << shift;
                    shift += 5;
                    if (digit < 32)
                    {
                        at[part++] += (value & 1) == 0 ? value >> 1 : -(value >> 1);
                        (value, shift) = (0, 0);
                    }
                }

                if (number == line && at[0] <= column)
                {
                    at.CopyTo(found, 0);
                }
            }
        }

        // What is copied goes on for a while.
        return (map.GetProperty("sources")[found[1]].GetString()!, found[2] + 1, found[3] + 1 + column - found[0]);
    }

    private BundleOptions Options(params string[] entries) => new() { Root = _folder, Entries = entries.ToDictionary(e => e.Replace('.', '-'), PathOf) };

    private string PathOf(string name) => Path.Combine(_folder, name.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string name, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
        File.WriteAllText(PathOf(name), content);
    }
}
