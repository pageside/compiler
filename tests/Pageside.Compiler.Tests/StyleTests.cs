namespace Pageside.Compiler.Tests;

/// <summary>Bundles CSS, and what CSS uses.</summary>
public sealed class StyleTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pageside-compiler").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("a { color: #FF0000; margin: 0px 0.50em 0px 0.5em; }", "a{color:red;margin:0 .5em}")]
    [InlineData("a::before, a:hover > * + b.c { content: '\"'; color: rgba(255, 0, 0, 50%) }", "a:before,a:hover>*+b.c{content:'\"';color:#ff000080}")]
    [InlineData(".a { color: red } .b { color: red } .b { margin: 0 } .c { }", ".a,.b{color:red}.b{margin:0}")]
    [InlineData(".a { color: red } .a::-moz-x { color: red }", ".a{color:red}.a::-moz-x{color:red}")]
    [InlineData(".a { color: red } .b { color: blue } .a { color: red }", ".b{color:blue}.a{color:red}")]
    [InlineData("a { margin-top: 1px; margin-left: 2px; margin-bottom: 1px; color: red; margin-right: 2px }", "a{color:red;margin:1px 2px}")]
    [InlineData("a { margin-top: 1px; margin-left: 2px; margin-bottom: 1px; margin-right: var(--x) }", "a{margin-top:1px;margin-left:2px;margin-bottom:1px;margin-right:var(--x)}")]
    [InlineData("a { --x: { a: b } ; --y:; --Z: #FF0000 0px }", "a{--x:{a: b};--y: ;--Z:#FF0000 0px}")]
    [InlineData("a { width: calc( 1px + 2 * ( 3px - 0px ) ); flex: 1 1 0px; transform: translate(0px, 0px) }", "a{width:calc(1px + 2*(3px - 0px));flex:1 1 0px;transform:translate(0)}")]
    [InlineData("a { background: url( \"a b.png\" ) no-repeat, url('data:x,(') }", "a{background:url(a\\ b.png) no-repeat,url(data:x,\\()}")]
    [InlineData("@media screen and ( min-width : 100px ) and (max-width:200.0px) { a { b: c } }", "@media screen and (min-width:100px)and (max-width:200px){a{b:c}}")]
    [InlineData("@media print { a { } } @font-face { font-family: 'A B'; unicode-range: U+0025-00FF, u+4?? }", "@font-face{font-family:A B;unicode-range:U+0025-00FF,u+4??}")]
    [InlineData("@keyframes a { from { top: 0px } 100% { top: 1px } }", "@keyframes a{0%{top:0}to{top:1px}}")]
    [InlineData("li:nth-child( 2n + 1 ), li:nth-child(even of .a) { b: c }", "li:nth-child(odd),li:nth-child(2n of .a){b:c}")]
    [InlineData("[a=\"b\"], [a='1b' i], .sm\\:x, .\\31 0 { b: c !important }", "[a=b],[a=\"1b\" i],.sm\\:x,.\\31 0{b:c!important}")]
    [InlineData("a { color: red; ; b } c { d: e", "a{color:red}c{d:e}")]
    [InlineData("a { color: hsl(120deg 100% 50%); transition: all 500ms, b 50ms; font-weight: bold }", "a{color:#0f0;transition:all .5s,b 50ms;font-weight:700}")]
    [InlineData("a { user-select: none; background-clip: text; width: stretch }", "a{-webkit-user-select:none;user-select:none;-webkit-background-clip:text;background-clip:text;width:-webkit-fill-available;width:stretch}")]
    [InlineData("a /* x */ b/**/c { /* y */ d: e/**/f }", "a b c{d:e f}")]
    // Browsers leave out a rule when a selector is missing, and all that is in it.
    [InlineData("{ a: b } c, { d: e } f { g: h }", "f{g:h}")]
    public void CssIsMadeShort(string source, string expected) => Assert.Equal(expected, Minifier.MinifyCss(source));

    [Theory]
    [InlineData(".a { b: c; .d { e: f } g: h }", ".a{b:c}.a .d{e:f}.a{g:h}")]
    [InlineData(".a { &:hover, & > .d, .e & { b: c } }", ".a:hover,.a>.d,.e .a{b:c}")]
    [InlineData(".a, .b > c { &.d { e: f } + g { h: i } }", ":is(.a,.b>c).d{e:f}:is(.a,.b>c)+g{h:i}")]
    [InlineData(".a .b { .c & { d: e } & .f { g: h } }", ".c :is(.a .b){d:e}.a .b .f{g:h}")]
    [InlineData(".a { @media print { b: c; d { e: f } } @layer x { b: c } }", "@media print{.a{b:c}.a d{e:f}}@layer x{.a{b:c}}")]
    [InlineData("a { &.b { c: d } :not(&) { e: f } && { g: h } }", "a.b{c:d}:not(:is(a)){e:f}a:is(a){g:h}")]
    [InlineData("a { b:hover { c: d } }", "a b:hover{c:d}")]
    [InlineData(".a > * { b: c; &:hover { d: e } }", ".a>*{b:c}.a>:hover{d:e}")]
    [InlineData(".a, .b c { @scope (& > .d) to (& > .e) { & .f { g: h; .i { j: k } } } }", "@scope (:is(.a,.b c)>.d) to (&>.e){& .f{g:h}& .f .i{j:k}}")]
    [InlineData(".a { { b: c } , .d { b: c } .e { f: g } } { .h { b: c } }", ".a .e{f:g}")]
    public void RulesInsideOthersAreMovedOut(string source, string expected) => Assert.Equal(expected, Minifier.MinifyCss(source));

    [Fact]
    public async Task EachEntryHasTheCssThatItImports()
    {
        Write("a.js", "import './b.js'; import './a.css'");
        Write("b.js", "import './b.css'; import('./c.js')");
        Write("c.js", "import './c.css'");
        Write("a.css", "@import './base.css' screen; .a { x: y }");
        Write("b.css", "@import url(https://example.com/x.css); @import './base.css'; .b { x: å }");
        Write("c.css", ".c { x: y }");
        Write("base.css", ".base { x: y }");
        var bundle = await BundleAsync(new() { Entries = Entries("a.js", "b.js", "c.css"), IsMinified = true });
        Assert.Equal(["a", "b", "c"], bundle.Styles.Select(s => s.Entry));
        Assert.Equal("@charset \"utf-8\";\n@import url(https://example.com/x.css);.base{x:y}.b{x:å}.c{x:y}@media screen{.base{x:y}}.a{x:y}\n", bundle.Styles[0].Code);
        Assert.Equal(".c{x:y}\n", bundle.Styles[2].Code);
        Assert.Matches("^c-[0-9a-f]{8}\\.css$", bundle.Styles[2].Name);
        Assert.DoesNotContain(bundle.Files, f => f.Entry == "c");
    }

    [Fact]
    public async Task ImportsHaveTheirConditions()
    {
        Write("main.css", "@layer x, y; @import './a.css' layer(y) supports(display: grid) print; @import './b.css' layer; b { c: d } @import './missing.css'");
        Write("a.css", "@import './main.css'; a { b: c }");
        Write("b.css", "b { b: c }");
        var bundle = await BundleAsync(new() { Entries = Entries("main.css"), IsMinified = true });
        Assert.Equal("@layer x,y;@media print{@supports (display:grid){@layer y{a{b:c}}}}@layer{b{b:c}}b{c:d}\n", Assert.Single(bundle.Styles).Code);
    }

    [Fact]
    public async Task ClassesInModulesGetTheirOwnNames()
    {
        Write("Pages/Index.module.css", """
            .title, #id, .foo-bar:not(.b) { animation: slide 1s, other 2s } :global(.g) .default { x: y; .nested { x: z } }
            .big { composes: title b; composes: c from './Other.module.css'; composes: h from global; x: w }
            @keyframes slide { from { top: 0 } }
            """);
        Write("Pages/Other.module.css", ".c { x: y }");
        Write("main.js", "import styles, { big } from './Pages/Index.module.css'; import * as all from './Pages/Index.module.css'; log(styles.title, styles['foo-bar'], styles.default, big, all.slide, all.nested, Object.keys(all).length)");
        var bundle = await BundleAsync(new() { Entries = Entries("main.js"), IsScript = true, IsMinified = true });
        Assert.Equal("Pages_Index_module_title,Pages_Index_module_foo-bar,Pages_Index_module_default,"
            + "Pages_Index_module_title Pages_Index_module_b Pages_Other_module_c h Pages_Index_module_big,Pages_Index_module_slide,Pages_Index_module_nested,8", BundlerTests.Run(Assert.Single(bundle.Files).Code));
        Assert.Equal(".Pages_Other_module_c{x:y}.Pages_Index_module_title,#Pages_Index_module_id,.Pages_Index_module_foo-bar:not(.Pages_Index_module_b){animation:Pages_Index_module_slide 1s,other 2s}"
            + ".g .Pages_Index_module_default{x:y}.g .Pages_Index_module_default .Pages_Index_module_nested{x:z}.Pages_Index_module_big{x:w}@keyframes Pages_Index_module_slide{0%{top:0}}\n", Assert.Single(bundle.Styles).Code);
    }

    [Theory]
    [InlineData(":global { .a { b: c } }", 1)]
    [InlineData(".a, :global { b: c }", 5)]
    public async Task GlobalWithoutASelectorIsAnError(string css, int column)
    {
        Write("main.module.css", css);
        var error = await Assert.ThrowsAsync<BundleException>(() => BundleAsync(new() { Entries = Entries("main.module.css") }));
        Assert.EndsWith($"main.module.css(1,{column}): error : There has to be a selector after ':global', such as ':global .title'.", error.Message);
    }

    [Fact]
    public async Task ImagesAndFontsGetNamesFromWhatIsInThem()
    {
        Write("main.js", "import logo from './img/logo.svg'; import unused from './img/unused.png'; import './main.css'; log(logo)");
        Write("main.css", "a { b: url(img/logo.svg#x) url('./font.woff2?v=1') url(/logo.svg) url(#id) url(data:x) url(//x.se/y) }");
        Write("img/logo.svg", "<svg/>");
        Write("img/unused.png", "");
        Write("font.woff2", "font");
        var bundle = await BundleAsync(new() { Entries = Entries("main.js"), IsScript = true, IsMinified = true, PublicPath = "/static" });
        Assert.Equal(["font.woff2", "logo.svg"], bundle.Assets.Select(a => Path.GetFileName(a.Path)));
        var (font, logo) = (bundle.Assets[0].Name, bundle.Assets[1].Name);
        Assert.Matches("^logo-[0-9a-f]{8}\\.svg$", logo);
        Assert.Equal($"/static/{logo}", BundlerTests.Run(bundle.Files[0].Code));
        Assert.Equal($"a{{b:url(/static/{logo}#x) url(/static/{font}?v=1) url(/logo.svg) url(#id) url(data:x) url(//x.se/y)}}\n", bundle.Styles[0].Code);
    }

    [Fact]
    public async Task AMissingImageIsAnError()
    {
        Write("main.css", "a {\n  b: url(missing.png)\n}");
        var error = await Assert.ThrowsAsync<BundleException>(() => BundleAsync(new() { Entries = Entries("main.css") }));
        Assert.EndsWith("main.css(2,6): error : 'missing.png' can't be found.", error.Message);
    }

    [Fact]
    public async Task OnlyImagesFontsAndSuchAreCopied()
    {
        Write("a.json", "{}");
        Write("a.cur", "");
        Write("node_modules/lib/a.htc", "");
        Write("node_modules/lib/a.css", "b { c: url(a.htc) }");
        Write("main.css", "@import 'lib/a.css';\na { b: url(a.cur) }");
        var bundle = await BundleAsync(new() { Entries = Entries("main.css"), IsMinified = true });
        Assert.Equal("a.cur", Path.GetFileName(Assert.Single(bundle.Assets).Path));
        Assert.StartsWith("b{c:url(a.htc)}a{b:url(", bundle.Styles[0].Code);

        Write("main.css", "a { b: url('a.json?#c') }");
        var error = await Assert.ThrowsAsync<BundleException>(() => BundleAsync(new() { Entries = Entries("main.css") }));
        Assert.EndsWith("main.css(1,8): error : 'a.json' isn't an image, a font or such, so it isn't copied for the browser.", error.Message);
    }

    [Theory]
    [InlineData("a { }\n@tailwind utilities;", "(2,1): error : '@tailwind' is for Tailwind, which hasn't made CSS of this file.")]
    [InlineData("@layer theme { @theme default { --a: b } }", "(1,16): error : '@theme' is for Tailwind, which hasn't made CSS of this file.")]
    [InlineData("@media print {\n  .a { color: red; @apply px-4 }\n}", "(2,20): error : '@apply' is for Tailwind, which hasn't made CSS of this file.")]
    [InlineData(".a { @apply --mixin; @apply(--mixin); }", null)]
    public async Task WhatTailwindHasNotReadIsAnError(string css, string? error)
    {
        Write("main.css", css);
        var bundling = BundleAsync(new() { Entries = Entries("main.css") });
        if (error is null)
        {
            await bundling;
        }
        else
        {
            Assert.EndsWith($"main.css{error}", (await Assert.ThrowsAsync<BundleException>(() => bundling)).Message);
        }
    }

    [Fact]
    public async Task CssIsReadableInDevelopment()
    {
        Write("main.css", "/*! MIT */ a,b>c{color:#FF0000;d{e:f}}@media print{a{b:c}}");
        var style = Assert.Single((await BundleAsync(new() { Entries = Entries("main.css") })).Styles);
        Assert.EndsWith("""
            main.css */
            /*! MIT */
            a,
            b > c {
              color: #FF0000;
            }
            :is(a, b>c) d {
              e: f;
            }
            @media print {
              a {
                b: c;
              }
            }

            """.ReplaceLineEndings("\n"), style.Code);
        Assert.Contains("main.css\"]", style.Map);
    }

    private Dictionary<string, string> Entries(params string[] files) => files.ToDictionary(f => Path.GetFileNameWithoutExtension(f), PathOf);

    private string PathOf(string name) => Path.Combine(_folder, name);

    private void Write(string name, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
        File.WriteAllText(PathOf(name), content);
    }

    private Task<Bundle> BundleAsync(BundleOptions options) => Bundler.BundleAsync(options with { Root = _folder });
}
