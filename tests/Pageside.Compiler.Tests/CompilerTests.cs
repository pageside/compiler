namespace Pageside.Compiler.Tests;

public class CompilerTests
{
    [Theory]
    // Types
    [InlineData("let a: string = b as any", "let a = b")]
    [InlineData("function f<T>(this: X, a?: T, ...b: T[]): a is string { return a! }", "function f( a, ...b) { return a }")]
    [InlineData("const f = <T,>(a: T): Map<T, () => void> => g<T>(a)", "const f =(a) => g(a)")]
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
    public void JavaScriptStaysAsItIs(string source) => Assert.Equal(source, Compile(source, "a.js"));

    [Theory]
    [InlineData("let a =\n  )", 2, 3)]
    [InlineData("<a><b></a>", 1, 7)]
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
