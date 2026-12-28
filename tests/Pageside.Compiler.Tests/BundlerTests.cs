using Jint;

namespace Pageside.Compiler.Tests;

/// <summary>Bundles small apps, and runs what they become.</summary>
public sealed class BundlerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pageside-compiler").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task WhatNobodyUsesIsLeftOut()
    {
        Write("main.js", "import { a } from './lib.js'; log(a)");
        Write("lib.js", "export const a = 1; export function unused() { } export const alsoUnused = { b: [1] }; const c = /* @__PURE__ */ f(); log('runs')");
        var code = await ScriptAsync("main.js");
        Assert.DoesNotContain("nused", code);
        Assert.DoesNotContain("f()", code);
        Assert.Equal("runs,1", Run(code));
    }

    [Fact]
    public async Task ModulesWithoutSideEffectsAreOnlyThereWhenTheyAreUsed()
    {
        Write("node_modules/lib/package.json", """{ "module": "index.js", "sideEffects": false }""");
        Write("node_modules/lib/index.js", "export * from './a.js'; export { default as b } from './b.js'");
        Write("node_modules/lib/a.js", "log('a runs'); export const a = 1");
        Write("node_modules/lib/b.js", "log('b runs'); export default 2");
        Write("main.js", "import { b } from 'lib'; log(b)");
        Assert.Equal("b runs,2", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task NamesThatAreTheSameGetNewOnes()
    {
        Write("main.js", "import { a as b } from './lib.js'; const a = 1; const f = a => [a, b, { a, b }.b]; { const b = 5; log(b) } log(f(a))");
        Write("lib.js", "export let a = 2");
        Assert.Equal("5,1,2,2", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task CommonJsRunsOnceAndWhenItIsNeeded()
    {
        Write("main.js", "import lib, { a } from './lib.cjs'; import * as all from './lib.cjs'; log(a, lib.a, all.a, all.default === lib)");
        Write("lib.cjs", "log('runs'); exports.a = this === exports; if (process.env.NODE_ENV !== 'production') require('./missing.js'); exports.b = require('./other.cjs')()");
        Write("other.cjs", "module.exports = () => require('./lib.cjs').a");
        Assert.Equal("runs,true,true,true,true", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task FunctionsAreCalledWithoutThis()
    {
        Write("main.js", "import { f } from './lib.cjs'\nlog(1)\nf()");
        Write("lib.cjs", "'use strict'; exports.f = function () { log(this === undefined) }");
        Assert.Equal("1,true", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task OnlyComponentsInTheAppAreRegistered()
    {
        Write("node_modules/lib/index.js", "export function A() { }");
        Write("refresh.js", "export const register = (a, id) => log(id.split(/[\\\\/]/).pop()), sign = () => a => a");
        Write("b.jsx", "export const B = () => useId()");
        Write("main.js", "import { A } from 'lib'; import { B } from './b'; function C() { return [A, B] }");
        var options = new BundleOptions { Entries = new Dictionary<string, string> { ["main"] = Path.Combine(_folder, "main.js") }, IsScript = true };
        var bundle = await Bundler.BundleAsync(options with { RefreshSource = "./refresh.js" });
        Assert.Equal("b.jsx B,main.js C", Run(Assert.Single(bundle.Files).Code));
    }

    [Fact]
    public async Task ModulesCanImportEachOther()
    {
        Write("main.js", "import { a } from './a.js'; log(a())");
        Write("a.js", "import { b } from './b.js'; export function a() { return b } export const c = 3");
        Write("b.js", "import * as a from './a.js'; export let b = 2; export default class { static x = () => a }");
        Assert.Equal("2", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task WhatSeveralUseIsInAFileOfItsOwn()
    {
        Write("a.js", "import { shared } from './shared.js'; import { x } from './x.js'; export const a = shared + x");
        Write("b.js", "import { shared } from './shared.js'; export { shared as b }");
        Write("shared.js", "export const shared = 1");
        Write("x.js", "export const x = 2");
        var bundle = await BundleAsync(new() { Entries = new Dictionary<string, string> { ["a"] = PathOf("a.js"), ["b"] = PathOf("b.js") } });
        Assert.Equal([null, "a", "b"], bundle.Files.Select(f => f.Entry));
        Assert.All(bundle.Files.Skip(1), f => Assert.Equal([bundle.Files[0].Name], f.Imports));
        Assert.Contains("export { shared };", bundle.Files[0].Code);
        Assert.DoesNotContain("x = 2", bundle.Files[0].Code);
    }

    [Theory]
    [InlineData("""{ "exports": { ".": { "require": "./no.js", "browser": "./yes.js" } } }""", "lib")]
    [InlineData("""{ "exports": { "./*": "./*.js", "./no/*": null } }""", "lib/yes")]
    [InlineData("""{ "main": "no.js", "module": "yes" }""", "lib")]
    [InlineData("""{ "main": "no.js" }""", "lib/yes.js")]
    public async Task PackagesTellWhichFileItIs(string package, string name)
    {
        Write("node_modules/lib/package.json", package);
        Write("node_modules/lib/yes.js", "export default 'yes'");
        Write("node_modules/lib/no.js", "export default 'no'");
        Write("main.js", $"import a from '{name}'; log(a)");
        Assert.Equal("yes", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task ComponentsAreRendered()
    {
        Write("node_modules/react/package.json", """{ "exports": { "./jsx-runtime": "./jsx-runtime.js" } }""");
        Write("node_modules/react/jsx-runtime.js", "export const jsx = (type, { children }) => typeof type === 'function' ? type({ children }) : `<${type}>${children}</${type}>`; export const jsxs = jsx");
        Write("main.tsx", "import { Title, type Props } from './Title'; const props: Props = { children: 'Hej' }; log(<Title {...props} />)");
        Write("Title.tsx", "export type Props = { children: string }; export const Title = ({ children }: Props) => <h1>{children}</h1>");
        Assert.Equal("<h1>Hej</h1>", Run(await ScriptAsync("main.tsx")));
    }

    [Fact]
    public async Task AMissingFileIsAnError()
    {
        Write("main.js", "import './missing.js'");
        var error = await Assert.ThrowsAsync<BundleException>(() => ScriptAsync("main.js"));
        Assert.Contains("'./missing.js' can't be found", error.Message);
    }

    private string PathOf(string name) => Path.Combine(_folder, name);

    private void Write(string name, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
        File.WriteAllText(PathOf(name), content);
    }

    private static Task<Bundle> BundleAsync(BundleOptions options) => Bundler.BundleAsync(options);

    private async Task<string> ScriptAsync(string name) =>
        (await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf(name) }, IsScript = true })).Files[0].Code;

    /// <summary>What the script logs, with commas between.</summary>
    private static string Run(string code) => new Jint.Engine()
        .Execute("const logged = []; const log = (...values) => { logged.push(...values) }")
        .Execute(code)
        .Evaluate("logged.join()")
        .AsString();
}
