namespace Pageside.Compiler.Tests;

/// <summary>Bundles small apps with their packages in a file of its own, and checks that they do the same as without it.</summary>
public sealed class PackagesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pageside-compiler").FullName;

    public PackagesTests()
    {
        Write("node_modules/lib/package.json", """{ "module": "index.js", "sideEffects": ["./effect.js", "*.css"] }""");
        Write("node_modules/lib/index.js", "export * from './a.js'; export { default as b, unused } from './b.js'; export * from './old.cjs'; export { default } from './b.js'");
        Write("node_modules/lib/a.js", "log('a'); export let a = 1; export const more = () => ++a; export function Alone() { 'use strict'; return this === undefined }");
        Write("node_modules/lib/b.js", "import { a } from './a.js'; log('b'); export default () => a; export const unused = 'not used'");
        Write("node_modules/lib/effect.js", "log('effect')");
        Write("node_modules/lib/old.cjs", "log('old'); exports.old = 'old'");
        Write("node_modules/lib/later.js", "import { a } from './a.js'; log('later'); export default a; export const x = 'x'");
        Write("node_modules/script/index.js", "log('script'); module.exports = { ...require('./part.js'), name: 'script' }");
        Write("node_modules/script/part.js", "exports.part = 'part'");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("import { b, a, more } from 'lib'; more(); log(b(), a)", "a,b,2,2")]
    [InlineData("import f from 'lib'; import * as lib from 'lib'; log(f === lib.b, lib.default === f)", "a,b,true,true")]
    [InlineData("import { Alone } from 'lib'\nlog(1)\nAlone() && log(2)", "a,1,2")]
    [InlineData("import { old } from 'lib'; import * as lib from 'lib'; log(old, lib.old, ['a', 'default', 'more', 'none'].filter(n => n in lib).join('+'))", "a,b,old,old,old,a+default+more")]
    [InlineData("import script, { part } from 'script'; import * as all from 'script'; log(script.name, part, all.name, all.default === script)", "script,script,part,script,true")]
    [InlineData("import 'lib/effect.js'; import 'lib'; import 'script'; log('main')", "effect,script,main")]
    [InlineData("import { b } from './own.js'; import * as own from './own.js'; log(b(), own.a, own.part, 'unused' in own)", "a,b,script,1,1,part,true")]
    [InlineData("import { b } from 'lib'; log('main'); import('lib/later.js').then(m => { log(m.default, m.x, b()); return import('script') }).then(m => log(m.default.part, m.part))", "a,b,main,later,1,x,1,script,part,part")]
    [InlineData("const packages = 1, exports = 2; import { a as __packages } from 'lib'; { const import_lib = 3; log(packages, exports, import_lib, __packages) }", "a,1,2,3,1")]
    public async Task PackagesDoTheSameInAFileOfTheirOwn(string main, string expected)
    {
        Write("main.js", main);
        Write("own.js", "export * from 'lib'; export { part } from 'script'");
        foreach (var isMinified in new[] { false, true })
        {
            var script = Options() with { IsScript = true, IsMinified = isMinified };
            Assert.Equal(expected, RunScripts(await Bundler.BundleAsync(script with { HasPackagesApart = false })));
            var bundle = await Bundler.BundleAsync(script);
            Assert.Equal(["node_modules.js", "main.js"], bundle.Files.Select(f => f.Name));
            Assert.Equal(["node_modules.js"], bundle.Files[1].Imports);
            Assert.All(bundle.Files[1].Sources, s => Assert.DoesNotContain("node_modules", s));
            Assert.Equal(expected, RunScripts(bundle));

            // In the browser, all of a package that isn't loaded later runs first.
            var modules = await Bundler.BundleAsync(Options() with { IsMinified = isMinified });
            Assert.Equal([null, "main"], modules.Files.Where(f => f.Entry is not null || f.Name.StartsWith("node_modules-", StringComparison.Ordinal)).Select(f => f.Entry));
            Assert.Equal(expected.Split(',').Order(), RunModules(modules).Split(',').Where(l => l != "old" || expected.Contains("old")).Where(l => l != "b" || expected.Contains(",b")).Order());
        }
    }

    [Fact]
    public async Task OnlyWhatTheAppUsesIsThereInAScript()
    {
        Write("main.js", "import { a } from 'lib'; log(a)");
        var bundle = await Bundler.BundleAsync(Options() with { IsScript = true });
        Assert.DoesNotContain("not used", bundle.Files[0].Code);
        Assert.Equal("a,1", RunScripts(bundle));
        Write("main.js", "log(1)");
        Assert.Equal("main.js", Assert.Single((await Bundler.BundleAsync(Options() with { IsScript = true })).Files).Name);
    }

    [Fact]
    public async Task TheFileWithPackagesIsTheSameUntilTheAppNeedsAnother()
    {
        Write("main.js", "import { a, b } from 'lib'; log(a, b())");
        var options = Options() with { IsScript = true, Cache = new() };
        var first = (await Bundler.BundleAsync(options)).Files[0];
        Write("main.js", "import { a } from 'lib'; log('changed', a)");
        var bundle = await Bundler.BundleAsync(options);
        Assert.Same(first.Code, bundle.Files[0].Code);
        Assert.Equal("a,b,changed,1", RunScripts(bundle));

        Write("main.js", "import { a, unused } from 'lib'; log(a, unused)");
        bundle = await Bundler.BundleAsync(options);
        Assert.NotEqual(first.Code, bundle.Files[0].Code);
        Assert.Equal("a,b,1,not used", RunScripts(bundle));

        Write("node_modules/lib/a.js", "export let a = 'another'");
        Assert.Equal("b,another,not used", RunScripts(await Bundler.BundleAsync(options)));
    }

    [Fact]
    public async Task APageThatIsOpenKeepsThePackagesWhenTheAppUsesMoreOfThem()
    {
        Write("main.js", "import { a } from 'lib'; import { part } from 'script'; log(a, part)");
        var options = Options() with { Cache = new() };
        var first = (await Bundler.BundleAsync(options)).Files[0];
        Write("main.js", "import { name } from 'script'; import { b, unused } from 'lib'; log(b(), name, unused)");
        var bundle = await Bundler.BundleAsync(options);
        Assert.Equal(first.Name, bundle.Files[0].Name);
        Assert.Equal(first.Name, (await Bundler.BundleAsync(options with { Cache = null })).Files[0].Name);
        Assert.Equal("a,b,script,1,script,not used", RunModules(bundle));

        // What isn't imported any longer doesn't run.
        Write("main.js", "import { a } from 'lib'; log(a)");
        bundle = await Bundler.BundleAsync(options);
        Assert.NotEqual(first.Name, bundle.Files[0].Name);
        Assert.DoesNotContain("'script'", bundle.Files[0].Code);
    }

    [Fact]
    public async Task APackageThatGoesWrongOnlyStopsThoseWhoAskForIt()
    {
        Write("main.js", "const ask = page => { try { log(page().default) } catch (e) { log(e.message) } }; [() => require('./bad.js'), () => require('./good.js'), () => require('./bad.js')].forEach(ask)");
        Write("bad.js", "import { a } from 'lib'; import { x } from 'wrong'; export default a + x");
        Write("good.js", "import { a } from 'lib'; export default a");
        Write("node_modules/wrong/index.js", "log('tries'); export const x = nothing.here");
        Assert.Equal("a,tries,nothing is not defined,1,nothing is not defined", RunScripts(await Bundler.BundleAsync(Options() with { IsScript = true })));
    }

    [Fact]
    public async Task WhatPackagesHaveFromTheAppIsOnlyThereOnce()
    {
        Write("main.js", "import { name } from './events.js'; import { all } from './all.js'; import { events } from 'uses'; import 'events'; log(events.name === name, events.all === all, name)");
        Write("events.js", "import { all } from './all.js'; log('events'); export const name = {}; export { all }");
        Write("all.js", "log('all'); export const all = {}");
        Write("node_modules/uses/index.js", "export * as events from 'events'");
        var options = Options() with { Aliases = new Dictionary<string, string> { ["events"] = "./events.js" } };
        Assert.Equal("all,events,true,true,[object Object]", RunScripts(await Bundler.BundleAsync(options with { IsScript = true })));
        Assert.Equal("all,events,true,true,[object Object]", RunModules(await Bundler.BundleAsync(options)));
    }

    [Fact]
    public async Task ErrorsAreTheSame()
    {
        foreach (var main in new[] { "import { none } from 'lib/a.js'; log(none)", "import { x } from 'wrong'; log(x)", "import { a } from 'waits'; log(a)" })
        {
            Write("main.js", main);
            Write("node_modules/wrong/index.js", "import { none } from './other.js'; export const x = none");
            Write("node_modules/wrong/other.js", "export const other = 1");
            Write("node_modules/waits/index.js", "export const a = await 1");
            var options = Options() with { IsScript = true };
            var expected = await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options with { HasPackagesApart = false }));
            Assert.Equal(expected.Errors, (await Assert.ThrowsAsync<BundleException>(() => Bundler.BundleAsync(options))).Errors);
        }

        // It can wait in the browser.
        Assert.Equal("1", RunModules(await Bundler.BundleAsync(Options())));
    }

    [Fact]
    public async Task StylesAndImagesInPackagesAreThereToo()
    {
        Write("main.js", "import { Button } from 'ui'; import 'ui/base.css'; import logo from 'ui/logo.svg'; import names from 'ui/button.module.css'; import './main.css'; log(Button(), logo, names.button)");
        Write("main.css", "@import 'ui/theme.css'; .main { color: red }");
        Write("node_modules/ui/package.json", """{ "sideEffects": ["*.css"] }""");
        Write("node_modules/ui/index.js", "export { Button } from './button.js'; export { Table } from './table.js'");
        Write("node_modules/ui/button.js", "import './button.css'; import image from './image.png'; export const Button = () => image");
        Write("node_modules/ui/table.js", "import './table.css'; export const Table = 1");
        Write("node_modules/ui/button.css", ".button { background: url(./back.png) }");
        Write("node_modules/ui/table.css", ".table { color: red }");
        Write("node_modules/ui/base.css", ".base { color: red }");
        Write("node_modules/ui/theme.css", ".theme { color: red }");
        Write("node_modules/ui/button.module.css", ".button { color: blue }");
        new List<string> { "logo.svg", "image.png", "back.png" }.ForEach(name => Write($"node_modules/ui/{name}", name));
        var options = Options() with { IsScript = true };
        var expected = await Bundler.BundleAsync(options with { HasPackagesApart = false });
        var style = Assert.Single(expected.Styles);
        Assert.Contains(".button {", style.Code);
        Assert.DoesNotContain(".table", style.Code);
        var bundle = await Bundler.BundleAsync(options);
        Assert.Equal((style.Code, style.Map), (Assert.Single(bundle.Styles).Code, bundle.Styles[0].Map));
        Assert.Equal(expected.Assets, bundle.Assets);
        Assert.Equal(expected.Modules.Keys.Order(), bundle.Modules.Keys.Order());
        Assert.Equal(RunScripts(expected), RunScripts(bundle));

        // The same without the JavaScript.
        bundle = await Bundler.BundleAsync(options with { HasPackagesApart = false, HasOnlyStyles = true });
        Assert.Empty(bundle.Files);
        Assert.Equal(style.Code, Assert.Single(bundle.Styles).Code);
        Assert.Equal(expected.Assets, bundle.Assets);

        // In the browser there is all that the packages have.
        bundle = await Bundler.BundleAsync(Options());
        Assert.Contains(".table", Assert.Single(bundle.Styles).Code);
        Assert.Equal(3, bundle.Assets.Count);
        Assert.StartsWith("./image-", RunModules(bundle));
    }

    private BundleOptions Options() => new()
    {
        Entries = new Dictionary<string, string> { ["main"] = Path.Combine(_folder, "main.js") }, Root = _folder, HasPackagesApart = true,
    };

    private void Write(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string RunScripts(Bundle bundle) => BundlerTests.Run(string.Concat(bundle.Files.Select(f => f.Code)));

    private string RunModules(Bundle bundle)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, $"out{Guid.NewGuid():n}")).FullName;
        foreach (var file in bundle.Files)
        {
            File.WriteAllText(Path.Combine(folder, file.Name), file.Code);
        }

        return BundlerTests.RunModule(folder, bundle.Files.Single(f => f.Entry == "main").Name);
    }
}
