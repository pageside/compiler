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
    public async Task NamesAreReadFromTheScriptItself()
    {
        Write("main.js", "import { a, f, more, hasOwnProperty as has } from './lib.cjs'; import './alone.cjs'; log(a, more); f(); log(a, more, typeof has); export { 'a b' as b } from './lib.cjs'");
        Write("lib.cjs", "exports.a = 1; exports['a b'] = 2; exports.f = () => { exports.a++; exports.more = 3 }");
        Write("alone.cjs", "log('alone')");
        var code = await ScriptAsync("main.js");
        Assert.DoesNotContain("defineProperty", code);
        Assert.Equal("alone,1,,2,3,function", Run(code));

        // What isn't an object has no names, but can be the default.
        Write("main.js", "import nothing, { a } from './nothing.cjs'; import { length, b } from './text.cjs'; import f, { name } from './function.cjs'; import g, { c } from './marked.cjs'; log(nothing === null, a, length, b, f(), name, g, c)");
        Write("nothing.cjs", "module.exports = null");
        Write("text.cjs", "module.exports = 'abc'");
        Write("function.cjs", "module.exports = function named() { return 1 }");
        Write("marked.cjs", "exports.__esModule = true; exports.default = 2; exports.c = 3");
        Assert.Equal("true,,3,,1,named,2,3", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task FunctionsAreCalledWithoutThis()
    {
        Write("main.js", "import { f } from './lib.cjs'\nlog(1)\nf()");
        Write("lib.cjs", "'use strict'; exports.f = function () { log(this === undefined) }");
        Assert.Equal("1,true", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task CodeThatNeverRunsIsLeftOut()
    {
        Write("main.js", """
            import { a } from './a.js'; import { b } from './b.js'
            const isDevelopment = process.env.NODE_ENV !== 'production'
            const f = x => { if (isDevelopment) { var y = a } y = x; return y }
            log(isDevelopment ? a : 1, log(2) && isDevelopment ? a : 3, isDevelopment && a, f(4), log(5) || !isDevelopment || a)
            if ((log(6), b) && isDevelopment) { a() } else log(b)
            """);
        Write("a.js", "export const a = 'gone'");
        Write("b.js", "export const b = 'here'");
        var code = await ScriptAsync("main.js");
        Assert.DoesNotContain("gone", code);
        Assert.Equal("2,5,1,3,false,4,true,6,here", Run(code));
        Assert.Equal("2,5,1,3,false,4,true,6,here", Run(Minifier.Minify(code)));
        // Packages are often minified already.
        Write("main.js", """
            const env=process.env.NODE_ENV,f=a=>{return"production"===env&&a||1},g=a=>{return"production"!==env||a},h=a=>{return"production"!==env&&a},i=a=>{if(a)return"production"===env?a:2;else"production"===env&&log(3)};
            log(f(4),g(5),h(6),i(7),i(0),typeof"production"===env)
            """);
        code = await ScriptAsync("main.js");
        Assert.Equal("3,4,5,false,7,,false", Run(code));
        Assert.Equal("3,4,5,false,7,,false", Run(Minifier.Minify(code)));
    }

    [Fact]
    public async Task PackagesHaveOtherFilesForBrowsers()
    {
        Write("node_modules/lib/package.json", """{ "main": "./lib/index", "browser": { "./lib/node.js": "./lib/browser.js", "fs": false, "other": "./lib/other.js" } }""");
        Write("node_modules/lib/lib/index.js", "exports.a = [require('./node'), require('fs').read, require('other')]; try { require('missing') } catch { log('missing') }");
        Write("node_modules/lib/lib/node.js", "module.exports = 'node'");
        Write("node_modules/lib/lib/browser.js", "module.exports = 'browser'");
        Write("node_modules/lib/lib/other.js", "module.exports = 'other'");
        Write("main.js", "import { a } from 'lib'; log(...a, import.meta.url)");
        Assert.Equal("missing,browser,,other,", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task PackagesThatNeedNodeGiveWhatTheyHaveForBrowsers()
    {
        // This doesn't need anything that is only there in Node, so nothing else is chosen.
        Write("node_modules/plain/package.json", """{ "module": "index.js", "browser": { "./index.js": "./browser.js" } }""");
        Write("node_modules/plain/index.js", "import { helper } from './helper.js'; import util from 'util'; export default helper + util.mark");
        Write("node_modules/plain/helper.js", "let isHere = true; try { require('fs') } catch { isHere = false } export const helper = `plain ${isHere}`");
        Write("node_modules/plain/browser.js", "export default 'wrong'");
        // These do. One has another file, one another package and one another condition.
        Write("node_modules/other/package.json", """{ "main": "node.js", "browser": "browser.js" }""");
        Write("node_modules/other/node.js", "module.exports = require('node:fs')");
        Write("node_modules/other/browser.js", "module.exports = 'other'");
        Write("node_modules/files/package.json", """{ "exports": "./index.js", "browser": { "./lib/node.js": "./lib/browser.js", "net": false } }""");
        Write("node_modules/files/index.js", "export { default } from './lib/node.js'");
        Write("node_modules/files/lib/node.js", "import { deep } from './deep.js'; export default deep");
        Write("node_modules/files/lib/deep.js", "export const deep = require('fs')");
        Write("node_modules/files/lib/browser.js", "import net from 'net'; export default `files ${Object.keys(net).length}`");
        Write("node_modules/conditions/package.json", """{ "exports": { "browser": "./browser.js", "default": "./node.js" } }""");
        Write("node_modules/conditions/node.js", "import native from './lib.node'; export default native");
        Write("node_modules/conditions/lib.node", "\u0001");
        Write("node_modules/conditions/browser.js", "export default 'conditions'");
        // This one doesn't, but it needs what another one doesn't have for browsers.
        Write("node_modules/together/package.json", """{ "exports": { "browser": "./browser.js", "default": "./node.js" } }""");
        Write("node_modules/together/node.js", "import { inNode } from 'halves'; export default inNode()");
        Write("node_modules/together/browser.js", "import { inBrowser } from 'halves'; export default inBrowser");
        Write("node_modules/halves/package.json", """{ "exports": { "browser": "./browser.js", "default": "./node.js" } }""");
        Write("node_modules/halves/node.js", "import 'net'; export const inNode = () => 'wrong'");
        Write("node_modules/halves/browser.js", "export const inBrowser = 'together'");
        // There is nothing else for this one, and that is installed.
        Write("node_modules/needs/index.js", "import { read } from 'node:fs'; import events from 'events'; export default `${read()} ${events}`");
        Write("node_modules/events/index.js", "module.exports = 'installed'");
        Write("util.js", "module.exports = { mark: '!' }");
        Write("fs.js", "export const read = () => 'fallback'");
        Write("main.js", "import plain from 'plain'; import other from 'other'; import files from 'files'; import conditions from 'conditions'; import together from 'together'; import needs from 'needs'; log(plain, other, files, conditions, together, needs)");
        var options = new BundleOptions
        {
            Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsScript = true, Root = _folder, Cache = new(),
            Conditions = ["module"], MainFields = ["module", "main"],
            Fallbacks = new Dictionary<string, string> { ["events"] = "./fs.js", ["util"] = "./util.js" },
            Stubs = new Dictionary<string, string> { ["fs"] = "./fs.js", ["node:fs"] = "./fs.js", ["net"] = "./fs.js" },
        };
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("plain false!,other,files 0,conditions,together,fallback installed", Run((await BundleAsync(options)).Files.Single().Code));
        }

        // The app itself has to do without.
        Write("main.js", "import fs from 'fs'; log(fs)");
        var error = await Assert.ThrowsAsync<BundleException>(() => BundleAsync(options));
        Assert.EndsWith("main.js(1,16): error : 'fs' can't be found. It is a part of Node.", error.Message);
    }

    [Fact]
    public async Task ARequireOfItsOwnIsLeftAlone()
    {
        Write("main.js", "import a from './a.js'; import b from './b.cjs'; log(a, b)");
        Write("a.js", "function load() { const require = name => `a ${name}`; return require('missing') } export default load()");
        Write("b.cjs", "module.exports = (function (require) { return require('missing') })(name => `b ${name}`)");
        Assert.Equal("a missing,b missing", Run(await ScriptAsync("main.js")));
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

    [Fact]
    public async Task EachEntryHasWhatItExports()
    {
        Write("a.js", "import { x } from './b.js'; export { x as a }; log('a')");
        Write("b.js", "import { used } from './shared.js'; import lib from './lib.cjs'; export const x = used + lib; export * as all from './shared.js'; log('b')");
        Write("shared.js", "import { onlyB } from './other.js'; export const used = 1; export const b = onlyB");
        Write("other.js", "export const onlyB = 2");
        Write("lib.cjs", "module.exports = 3");
        foreach (var isMinified in new[] { false, true })
        {
            var bundle = await BundleAsync(new() { Entries = new Dictionary<string, string> { ["a"] = PathOf("a.js"), ["b"] = PathOf("b.js"), ["lib"] = PathOf("lib.cjs") }, IsMinified = isMinified });
            Assert.Equal("b,a,4,2,3", RunModule(bundle, "import { a } from '{a}'; import { x, all } from '{b}'; import lib from '{lib}'; log(a, all.b, lib)"));
        }
    }

    [Fact]
    public async Task WhatIsImportedLaterIsInAFileOfItsOwn()
    {
        Write("main.js", "import { shared } from './shared.js'; log('main'); export const done = import('./later.js').then(m => { log(m.default, m.b === shared); return import('./lib.cjs') }).then(m => log(m.default.c, m.c))");
        Write("later.js", "import { shared } from './shared.js'; log('later'); export default 1; export { shared as b }");
        Write("shared.js", "export const shared = {}");
        Write("lib.cjs", "exports.c = 2");
        var options = new BundleOptions { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") } };
        foreach (var isMinified in new[] { false, true })
        {
            var bundle = await BundleAsync(options with { IsMinified = isMinified });
            Assert.Equal(4, bundle.Files.Count);
            Assert.DoesNotContain("'later'", bundle.Files.Single(f => f.Entry == "main").Code);
            Assert.Equal("main,later,1,true,2,2", RunModule(bundle, "import { done } from '{main}'; await done"));
        }

        Assert.Equal("main,later,1,true,2,2", Run((await BundleAsync(options with { IsScript = true })).Files.Single().Code));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsInUseIsDisposedOfInAScript(bool isMinified)
    {
        Write("main.js", """
            import { open } from './open.js';
            using one = open('one');
            { using two = open('two'), three = open('three'); log(two.name + three.name) }
            for (using four of [open('four')]) log('loop ' + four.name);
            (async () => { await using five = open('five'); log(five.name) })();
            """);
        Write("open.js", "export const open = name => ({ name, [Symbol.dispose]() { log('-' + name) } })");
        var bundle = await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsScript = true, IsMinified = isMinified });
        Assert.Equal("twothree,-three,-two,loop four,-four,five,-five,-one", new Pageside.Engine.JsEngine().Execute($"{Log};{bundle.Files.Single().Code};logged.join()"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvalAndWithFindTheNamesInTheirFile(bool isMinified)
    {
        Write("main.js", "import old from './old.cjs'; import { hidden } from './other.js'; const secret = 41; log(eval('secret + 1'), hidden, old({ v: 1 }))");
        Write("other.js", "export const secret = 'not this', hidden = secret.length");
        Write("old.cjs", """
            var add = function (x) { return x + 1 }, unused = 7;
            module.exports = function (options) { var local = 2; with (options) { v = add(v) + local } return options.v + eval('unused') };
            """);
        var bundle = await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsScript = true, IsMinified = isMinified });
        Assert.Equal("42,8,11", new Pageside.Engine.JsEngine().Execute($"{Log};{bundle.Files.Single().Code};logged.join()"));
    }

    [Fact]
    public async Task ModulesThatAreRequiredRunWhenTheyAre()
    {
        Write("main.js", "import lib from './lib.cjs'; log('main', lib().default, lib().f(), lib().__esModule)");
        Write("lib.cjs", "log('lib'); module.exports = () => require('./later.js')");
        Write("later.js", "import { b, c } from './b.js'; import other, { d } from './other.cjs'; import * as self from './later.js'; log('later', b, c(), d, other.d); export default b; export function f() { return self.f === f }");
        Write("b.js", "import { f } from './later.js'; log('b', typeof f); export let b = 1; export const c = () => ++b");
        Write("other.cjs", "exports.d = 3");
        Assert.Equal("lib,b,function,later,1,2,3,3,main,2,true,true", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task ModulesThatExportTheSameNameFromEachOtherDontHaveIt()
    {
        Write("main.js", "import { a } from './a.js'; log(a)");
        Write("a.js", "export { a } from './b.js'; export const b = 1");
        Write("b.js", "export { a, b } from './a.js'");
        Assert.Contains("doesn't export 'a'", (await Assert.ThrowsAsync<BundleException>(() => ScriptAsync("main.js"))).Message);
        Write("main.js", "import { b } from './b.js'; log(b)");
        Assert.Equal("1", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task AScriptCanHaveVariablesWithAnyNames()
    {
        Write("main.js", "import f from './lib.cjs'; log(f(1))");
        Write("lib.cjs", "module.exports = load => { const loaded = 2; return [load, loaded, require('./a.js').a] }");
        Write("a.js", "export const a = 3");
        Assert.Equal("1,2,3", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task WhatIsAskedForAtTheSameTimeIsInOneFunction()
    {
        Write("main.js", "const pages = { a: () => require('./a.js'), b: () => require('./b.js'), c: () => require('./c.js') }; log('main', pages.a().default(), pages.b().x, pages.c().b.x, pages.c() === pages.c())");
        Write("a.js", "import { shared } from './shared.js'; import { onlyA } from './only.js'; import { top } from './top.cjs'; log('a'); export default () => [shared(), onlyA, top].join('+')");
        Write("b.js", "import { shared, count } from './shared.js'; log('b'); shared(); export { count as x }");
        Write("c.js", "export * as b from './b.js'; import './effect.js'; log('c')");
        Write("shared.js", "import { top } from './top.cjs'; log('shared'); export let count = 0; export const shared = () => top + ++count; export const unused = 'gone'");
        Write("only.js", "log('only'); export const onlyA = 'A'");
        Write("effect.js", "log('effect')");
        Write("top.cjs", "log('top'); exports.top = 't'");
        var code = await ScriptAsync("main.js");
        // One for each of the three, and one each for what two and three of them import.
        Assert.Equal(4, code.Split("__lazy(function").Length - 1);
        Assert.DoesNotContain("gone", code);
        Assert.Equal("top,shared,only,a,b,effect,c,main,t1+A+t,2,2,true", Run(code));
        Assert.Equal("top,shared,only,a,b,effect,c,main,t1+A+t,2,2,true", Run(Minifier.Minify(code)));
    }

    [Fact]
    public async Task WhatGoesWrongOnlyStopsThoseWhoAskForIt()
    {
        Write("main.js", """
            const ask = page => { try { log(page().default) } catch (e) { log(e.message) } }
            const pages = [() => require('./bad.js'), () => require('./alsoBad.js'), () => require('./good.js'), () => require('./script.cjs')]
            for (const page of [...pages, ...pages]) ask(page)
            """);
        Write("bad.js", "import { a } from './shared.js'; import './breaks.js'; export default a");
        Write("alsoBad.js", "import { a } from './shared.js'; import { b } from './breaks.js'; export default a + b");
        Write("good.js", "import { a } from './shared.js'; export default a");
        Write("shared.js", "export const a = 'fine'");
        Write("breaks.js", "log('tries'); export const b = nothing.here");
        Write("script.cjs", "exports.default = 'half'; log('tries again'); throw new Error('no script')");
        const string module = "nothing is not defined", script = "tries again,no script";
        Assert.Equal($"tries,{module},{module},fine,{script},{module},{module},fine,{script}", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task AllOfAModuleCanComeThroughOthers()
    {
        Write("main.js", "import * as all from './a.js'; log(Object.keys(all).join('+')); import('./a.js').then(a => log(a === undefined, a.x))");
        Write("a.js", "export * from './b.js'");
        Write("b.js", "export { x } from './lib.cjs'; export * from './c.js'");
        Write("c.js", "export { y as z } from './lib.cjs'");
        Write("lib.cjs", "exports.x = 1; exports.y = 2");
        Assert.Equal("x+z,false,1", Run(await ScriptAsync("main.js")));
        Write("only.js", "import('./a.js').then(a => log(a.x, a.z))");
        Assert.Equal("1,2", Run(await ScriptAsync("only.js")));
    }

    [Fact]
    public async Task NamesInANamespaceAreSorted()
    {
        Write("main.js", "import * as all from './a.js'; log(Object.keys(all).join('+')); import('./b.js').then(b => log(Object.keys(b).join('+')))");
        Write("a.js", "export const b = 1, a = 2, Z = 3; export default 4");
        Write("b.js", "export const d = 1; export * from './a.js'; export const c = 2");
        Assert.Equal("Z+a+b+default,Z+a+b+c+d", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task PackagesCanHaveBeenBundledBefore()
    {
        Write("main.js", "import('./a.js').then(a => log(a.x, a.exports)); import * as b from './a.js'; import c from './c.cjs'; log(Object.keys(b).length, c)");
        Write("a.js", "var __export = 1, __toESM = 2; const __lazy = 3, exports = 4; export const x = __export + __toESM + __lazy; export { exports }");
        Write("c.cjs", "module.exports = 'c'");
        Assert.Equal("2,c,6,4", Run(await ScriptAsync("main.js")));
        Write("main.js", "import('./a.js').then(a => log(a.x, a.exports))");
        Assert.Equal("6,4", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task WhatOnlyUnusedCodeLoadsIsLeftOut()
    {
        Write("main.js", "import { used } from './lib.js'; log(used)");
        Write("lib.js", """
            import { other } from './other.js'
            export const used = 1
            export const later = () => import('./later.js')
            export const alsoLater = () => import(`./later.js`)
            export function required() { return [require('./lib.cjs'), require('./module.js'), other] }
            """);
        Write("later.js", "export default 'unused'");
        Write("lib.cjs", "module.exports = 'unused'");
        Write("module.js", "export const a = 'unused'");
        Write("other.js", "export const other = () => import('./later.js')");
        foreach (var isScript in new[] { false, true })
        {
            var bundle = await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsScript = isScript });
            var file = Assert.Single(bundle.Files);
            Assert.DoesNotContain("unused", file.Code);
            Assert.Equal("1", Run(file.Code));
        }

        // The same, when somebody uses it.
        Write("main.js", "import { alsoLater, required } from './lib.js'; log(required()[0], required()[1].a); alsoLater().then(m => log(m.default))");
        Assert.Equal("unused,unused,unused", Run(await ScriptAsync("main.js")));
    }

    [Fact]
    public async Task TheNameOfAFileChangesWithWhatItUses()
    {
        Write("a.js", "import { shared } from './shared.js'; log(shared); import('./later.js')");
        Write("b.js", "import { shared } from './shared.js'; log(shared)");
        Write("shared.js", "export const shared = 1");
        Write("later.js", "import './a.js'; log(1)");
        var options = new BundleOptions { Entries = new Dictionary<string, string> { ["a"] = PathOf("a.js"), ["b"] = PathOf("b.js") } };
        var names = (await BundleAsync(options)).Files.Select(f => f.Name).ToList();
        Assert.Equal(names, (await BundleAsync(options)).Files.Select(f => f.Name));
        Write("later.js", "import './a.js'; log(2)");
        Assert.Equal(["b"], (await BundleAsync(options)).Files.Where(f => f.Entry is not null && names.Contains(f.Name)).Select(f => f.Entry));
    }

    [Fact]
    public async Task AFileThatManyImportAtTheSameTimeIsReadOnce()
    {
        Write("shared.js", "export const shared = 1");
        var names = Enumerable.Range(0, 16).Select(i => $"e{i}").ToList();
        names.ForEach(name => Write($"{name}.js", "import { shared } from './shared.js'; log(shared)"));
        var options = new BundleOptions { Entries = names.ToDictionary(name => name, name => PathOf($"{name}.js")) };
        for (var i = 0; i < 100; i++)
        {
            var bundle = await BundleAsync(options);
            Assert.Equal(17, bundle.Files.Count);
            Assert.All(bundle.Files.Where(f => f.Entry is not null), f => Assert.Contains("log(shared)", f.Code));
        }
    }

    [Fact]
    public async Task LicensesStayWhenTheRestIsMinified()
    {
        Write("main.js", "/* gone */ import { a } from './lib.js'; import { b } from './b.js'; log(a, b)");
        Write("lib.js", "/*! Lib, MIT */\nexport const unused = 1; export const a = 1");
        Write("b.js", "/**\n * @license B\n */\nexport const b = 2 //! Lib, MIT");
        var file = Assert.Single((await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsMinified = true })).Files);
        Assert.EndsWith("/*! Lib, MIT */\n/**\n * @license B\n */\n//! Lib, MIT\n", file.Code);
        Assert.DoesNotContain("gone", file.Code);
        Assert.Null(file.Map);
        Assert.Equal("1,2", Run(file.Code));
    }

    [Theory]
    [InlineData("""{ "exports": { ".": { "require": "./no.js", "browser": "./yes.js" } } }""", "lib")]
    [InlineData("""{ "exports": { "./*": "./*.js", "./no/*": null } }""", "lib/yes")]
    [InlineData("""{ "exports": { "./*": "./*.js", "./*.js": "./*.js" } }""", "lib/yes.js")]
    [InlineData("""{ "exports": { "./": "./" } }""", "lib/yes.js")]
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
    public async Task ExpressionsCanBeVeryDeep()
    {
        Write("main.js", $"const a = 1; log({string.Join('+', Enumerable.Repeat("a", 20_000))})");
        var file = Assert.Single((await BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = PathOf("main.js") }, IsMinified = true })).Files);
        Assert.Equal(20_000, file.Code.Count(c => c == '+') + 1);
    }

    [Fact]
    public async Task AMissingFileIsAnError()
    {
        Write("main.js", "import './missing.js'");
        var error = await Assert.ThrowsAsync<BundleException>(() => ScriptAsync("main.js"));
        Assert.Contains("'./missing.js' can't be found", error.Message);
    }

    [Theory]
    [InlineData("a.js")]
    [InlineData("a.ts")]
    public async Task ErrorsTellWhereTheyAre(string name)
    {
        Write("main.js", $"import './{name}'");
        Write(name, "export let a\nlet a");
        var error = await Assert.ThrowsAsync<BundleException>(() => ScriptAsync("main.js"));
        Assert.EndsWith($"{name}(2,5): error : 'a' is declared already.", error.Message);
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

    /// <summary>What a module logs that uses the files in the bundle. {a} is the name of the file for the entry a.</summary>
    private string RunModule(Bundle bundle, string code)
    {
        var folder = Directory.CreateDirectory(PathOf($"out{Guid.NewGuid():n}")).FullName;
        foreach (var file in bundle.Files)
        {
            File.WriteAllText(Path.Combine(folder, file.Name), file.Code);
            code = code.Replace($"{{{file.Entry}}}", $"./{file.Name}");
        }

        File.WriteAllText(Path.Combine(folder, "test.js"), code);
        return RunModule(folder, "test.js");
    }

    /// <summary>What a module in the folder logs.</summary>
    internal static string RunModule(string folder, string name)
    {
        var engine = new Jint.Engine(options => options.EnableModules(folder)).Execute(Log);
        engine.Modules.Import($"./{name}");
        return engine.Evaluate("logged.join()").AsString();
    }

    private const string Log = "const logged = []; const log = (...values) => { logged.push(...values) }";

    /// <summary>What the script logs, with commas between.</summary>
    internal static string Run(string code) => new Jint.Engine()
        .Execute(Log)
        .Execute(code)
        .Evaluate("logged.join()")
        .AsString();
}
