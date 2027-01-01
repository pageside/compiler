namespace Pageside.Compiler.Tests;

public class CompilerTests
{
    [Theory]
    // Types
    [InlineData("let a: string = b as any", "let a = b")]
    [InlineData("function f<T>(this: X, a?: T, ...b: T[]): a is string { return a! }", "function f( a, ...b) { return a }")]
    [InlineData("const f = <T,>(a: T): Map<T, () => void> => g<T>(a)", "const f = (a) => g(a)")]
    [InlineData("const f = async (a: { b: string }) => { }", "const f = async (a) => { }")]
    [InlineData("x = a ? (b) : c => d", "x = a ? (b) : c => d")]
    [InlineData("x = a ? (b): c => d : e", "x = a ? (b) => d : e")]
    [InlineData("if (a < b && c > (d)) { }", "if (a < b && c > (d)) { }")]
    [InlineData("type A<T> = T extends infer U extends string ? U : never; a()", " a()")]
    [InlineData("interface A { b(): void; readonly [c: string]: any } a()", " a()")]
    [InlineData("declare module 'x' { export function f(): void } a()", " a()")]
    [InlineData("function f(a: string): void; function f(a: any) { }", " function f(a) { }")]
    [InlineData("a satisfies B; type = 1; as = 2", "a; type = 1; as = 2")]
    // What was a type must not make two statements one, or one two.
    [InlineData("a = b as T\n(c)", "a = b\n;(c)")]
    [InlineData("class A { get: T\n b() { } }", "class A { get;\n b() { } }")]
    [InlineData("const f = (a):\n T => a", "const f = (a) => a")]
    // Classes
    [InlineData("abstract class A<T> extends B<T> implements C { private readonly a: T; abstract b(): void; static c?: T = 1 }", "class A extends B { a;  static c = 1 }")]
    [InlineData("class A { constructor(private a: string, b = 1) { c() } }", "class A { a; constructor(a, b = 1) { this.a = a; c() } }")]
    [InlineData("class A extends B { constructor(public a: string) { super(a); c() } }", "class A extends B { a; constructor(a) { super(a);; this.a = a; c() } }")]
    public void TypesAreLeftOut(string source, string expected) => Assert.Equal(expected, Compile(source, "a.ts"));

    [Theory]
    [InlineData("import { A, b } from 'x'; let a: A = b", "import { b } from \"x\"; let a = b")]
    [InlineData("import A from 'x'; let a: A", " let a")]
    [InlineData("import type { A } from 'x'; import 'y'", " import 'y'")]
    [InlineData("import { type A, b as c } from 'x'; c()", "import { b as c } from \"x\"; c()")]
    [InlineData("type A = 1; const b = 2; export { A, b }", " const b = 2; export { b };")]
    public void OnlyValuesAreImported(string source, string expected) => Assert.Equal(expected, Compile(source, "a.ts"));

    [Fact]
    public void EnumsBecomeObjects() => Assert.Equal(
        "export var A = /* @__PURE__ */ ((A2) => { A2[A2[\"B\"] = 0] = \"B\"; A2[A2[\"C\"] = 4] = \"C\"; A2[A2[\"D\"] = 5] = \"D\"; A2[\"E\"] = \"e\"; return A2; })(A || {});",
        Compile("export enum A { B, C = 1 << 2, D, E = 'e' }", "a.ts"));

    [Fact]
    public void EnumsAreOnlyExportedOnce() => Assert.Equal(
        "export var A = /* @__PURE__ */ ((A2) => { A2[A2[\"B\"] = 1] = \"B\"; return A2; })(A || {}); var A = /* @__PURE__ */ ((A3) => { A3[A3[\"C\"] = 2] = \"C\"; return A3; })(A || {});",
        Compile("export enum A { B = 1 } export enum A { C = B + 1 }", "a.ts"));

    [Fact]
    public void EnumsInFunctionsCanBeUsedAndAddedTo() => Assert.Equal(
        "() => { let A; ((A2) => { A2[A2[\"B\"] = 1] = \"B\"; })(A || (A = {})); ;((A3) => { A3[A3[\"C\"] = 2] = \"C\"; })(A || (A = {})); }",
        Compile("() => { enum A { B = 1 } enum A { C = B + 1 } }", "a.ts"));

    [Theory]
    [InlineData("<a href='/' data-x={1}>b &amp; {c}</a>", "_jsxs(\"a\", { href: \"/\", \"data-x\": 1, children: [\"b & \", c] })")]
    [InlineData("<A key={1} {...b} c />", "_jsx(A, { ...b, c: true }, 1)")]
    [InlineData("<><A.B>{...c}</A.B></>", "_jsx(_Fragment, { children: /* @__PURE__ */ _jsxs(A.B, { children: [...c] }) })")]
    [InlineData("<p>\n  a\n  b{' '}\n  {/* c */}\n</p>", "_jsxs(\"p\", { children: [\"a b\", ' '] })")]
    [InlineData("<A {...b} key={1} />", "_createElement(A, { ...b, key: 1 })")]
    [InlineData("<A b=<i /> c={(d as any) && <u />} />", "_jsx(A, { b: /* @__PURE__ */ _jsx(\"i\", {}), c: (d) && /* @__PURE__ */ _jsx(\"u\", {}) })")]
    public void ElementsBecomeCalls(string source, string expected) =>
        Assert.EndsWith($"x = /* @__PURE__ */ {expected}", Compile($"x = {source}", "a.tsx"));

    [Fact]
    public void ImportsForJsxComeAfterUseClient() => Assert.Equal(
        "'use client'; import { jsx as _jsx2 } from \"preact/jsx-runtime\"; \nlet _jsx = /* @__PURE__ */ _jsx2(\"a\", {})",
        Compiler.Compile("'use client'\nlet _jsx = <a />", "a.jsx", new() { JsxImportSource = "preact" }).Code);

    [Theory]
    [InlineData("a = b / c / d; e = /[/]\\//g.test(f)")]
    [InlineData("a = `b${`c${{ d: 1 }.d}`}e`")]
    [InlineData("for (const a of b) for (var c in d) for (;;) break")]
    [InlineData("class A { static #b = 1; static { this.c = #b in d } get e() { return 1 } static async *f() { } 'g' = 2 }")]
    [InlineData("a?.b?.[c]?.(d) ?? e; (async () => { for await (const f of g) await h })()")]
    [InlineData("({ a, b: [c = 1, ...d], ...e } = f); let get = 1, of = 2, async = 3; async(of)")]
    [InlineData("{ using a = b, c = d; for (using e of f) g; for (using of = h; ;) break } using\n(i); using = 1; for (using of []) j")]
    [InlineData("async () => { await using a = b; for (await using c of d) e; for await (await using f of g) h; await using; await using[0] }")]
    public void JavaScriptStaysAsItIs(string source) => Assert.Equal(source, Compile(source, "a.js"));

    [Theory]
    // Components get a name, and functions with hooks a signature.
    [InlineData("function A() { return 1 }", "function A() { return 1 } _c = A;", "A")]
    [InlineData("export default function A() { useState(0) }", "export default function A() { _s(); useState(0) } _s(A, \"useState{(0)}\"); _c = A;", "A")]
    [InlineData("const A = () => useRef()", "const A = () => { _s(); return useRef(); }; _s(A, \"useRef{}\"); _c = A;", "A")]
    [InlineData("export const A = memo(function () { const [a] = useState(b) });",
        "export const A = _s(memo(_c = _s(function () { _s(); const [a] = useState(b) }, \"useState{[a](b)}\")), \"useState{[a](b)}\"); _c2 = A;", "A$memo", "A")]
    [InlineData("export default React.memo(forwardRef(() => 1))", "export default _c3 = React.memo(_c2 = forwardRef(_c = () => 1))",
        "%default%$React.memo$forwardRef", "%default%$React.memo", "%default%")]
    // Other hooks can change, so their signatures are a part of this one. If they can't be seen here, the state is always lost.
    [InlineData("function useA() { useB(); c.useD() } let useB, c", "function useA() { _s(); useB(); c.useD() } _s(useA, \"useB{}\\nuseD{}\", false, () => [useB, c.useD]); let useB, c")]
    [InlineData("function useA(useB) { useB() }", "function useA(useB) { _s(); useB() } _s(useA, \"useB{}\", true);")]
    [InlineData("function useA() { useId() } // @refresh reset", "function useA() { _s(); useId() } _s(useA, \"useId{}\", true); // @refresh reset")]
    // Something that isn't written as a component, but is used as one.
    [InlineData("const A = styled.a``; const b = <A />", "const A = styled.a``; _c = A; const b = /* @__PURE__ */ _jsx(A, {})", "A")]
    [InlineData("const A = styled.a``; const B = () => () => 1; const C = require('c'), D = () => 1", "const A = styled.a``; const B = () => () => 1; const C = require('c'), D = () => 1")]
    // Signatures of functions in other functions are made each time.
    [InlineData("const f = () => () => useId()", "const f = () => { var _s = _sign(); return _s(() => { _s(); return useId(); }, \"useId{}\"); }")]
    [InlineData("function f() { 'use strict'\nconst a = () => useId() }", "function f() { 'use strict'; var _s = _sign();\nconst a = () => { _s(); return useId(); }; _s(a, \"useId{}\"); }")]
    [InlineData("const f = (a = () => useId()) => a", "const f = (a = _s(() => { _s(); return useId(); }, \"useId{}\")) => a")]
    public void ReactCanReplaceComponents(string source, string expected, params string[] components)
    {
        var code = Compiler.Compile(source, "a.jsx", new() { RefreshSource = "./refresh.js" }).Code;
        var parts = code.Split("\nvar _c");
        // The imports and the signatures come first.
        Assert.Contains(expected, parts[0]);
        Assert.Equal(components.Select((id, i) => $"_register(_c{(i == 0 ? "" : i + 1)}, \"a.jsx {id}\");"),
            parts.Length == 1 ? [] : parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries)[1..]);
        Assert.Equal(expected != source, code.Contains("import { register as _register, sign as _sign } from \"./refresh.js\"; ", StringComparison.Ordinal));
    }

    [Fact]
    public void ComponentsCanHaveTypes() => Assert.Equal(
        "import { register as _register, sign as _sign } from \"r\"; var _s = _sign(); const A = _s(memo(_c = _s((a) => { _s(); return useMemo(() => a); }, \"useMemo{}\")), \"useMemo{}\"); _c2 = A;\n"
        + "var _c, _c2;\n_register(_c, \"a.ts A$memo\");\n_register(_c2, \"a.ts A\");\n",
        Compiler.Compile("const A = memo(<T,>(a: T) => useMemo<T>(() => a)) as B<T>", "a.ts", new() { RefreshSource = "r" }).Code);

    [Fact]
    public void TypeScriptAndJsxCanBeLeftForAnotherTool() => Assert.Equal(
        """
        import { register as _register, sign as _sign } from "r"; var _s = _sign(); import type { Row } from './row'
        export const List = ({ rows }: { rows: Row[] }): ReactNode => { _s(); return <ul key={useId()}>{rows.map(r => <li>{r as string}</li>)}</ul>; }; _s(List, "useId{}"); _c = List;
        var _c;
        _register(_c, "Pages/List.tsx List");

        """,
        Compiler.AddRefresh("""
        import type { Row } from './row'
        export const List = ({ rows }: { rows: Row[] }): ReactNode => <ul key={useId()}>{rows.map(r => <li>{r as string}</li>)}</ul>
        """, "Pages/List.tsx", "r").Code);

    [Fact]
    public void ContentsTellWhatIsInAFile()
    {
        var contents = Contents.Of("""
            import React, { useState, type FC } from 'react'
            import * as Menu from './menu'
            export type A = string
            export const { b, c: [d] } = e, f = 1
            export enum G { }
            export default () => <Menu.Item onSelect={f}><a onClick={() => React.useId()} once={1} on="1" /></Menu.Item>
            export { f as h, A, type A as I }
            export * from 'j'
            export * as k from 'k'
            """, "a.tsx");
        Assert.Equal(["b", "d", "f", "G", "default", "h", "k"], contents.Exports);
        Assert.Equal([new("react", "useState", 1, 17), new("./menu", "Item", 6, 28), new("react", "useId", 6, 70)], contents.Uses);
        Assert.Equal([new("onClick", 6, 49)], contents.Handlers);
    }

    [Theory]
    [InlineData("let a =\n  )", 2, 3)]
    [InlineData("<a><b></a>", 1, 7)]
    [InlineData("let a = 'b\\", 1, 9)]
    // What is exported has to be a declaration.
    [InlineData("export a.b(c)", 1, 8)]
    [InlineData("export 1", 1, 8)]
    [InlineData("export import a from 'a'", 1, 8)]
    public void ErrorsTellWhereTheyAre(string source, int line, int column)
    {
        var error = Assert.Throws<SyntaxException>(() => Compile(source, "a.tsx"));
        Assert.Equal((line, column), (error.Line, error.Column));
    }

    [Fact]
    public void TheMapLeadsBackToTheSource()
    {
        // The second line is copied from the first column of the second line.
        var map = Compiler.Compile("let a: string = b\nlet c = 1", "a.ts").Map;
        Assert.Contains("\"mappings\":\"AAAA,KAAa;AACb\"", map);
    }

    private static string Compile(string source, string path) => Compiler.Compile(source, path).Code;
}
