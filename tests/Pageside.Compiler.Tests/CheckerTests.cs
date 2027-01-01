using Pageside.Engine;

namespace Pageside.Compiler.Tests;

public class CheckerTests
{
    // » is where the error is.
    [Theory]
    [InlineData("let a; let »a", "'a' is declared already.")]
    [InlineData("import a from 'a'; const »a = 1", "'a' is declared already.")]
    [InlineData("import { a } from 'a'; function »a() { }", "'a' is declared already.")]
    [InlineData("const a = 1; { var »a }", "'a' is declared already.")]
    [InlineData("{ { var a } let »a }", "'a' is declared already.")]
    [InlineData("function f(a) { let »a }", "'a' is declared already.")]
    [InlineData("const f = (a, { b: »a }) => a", "'a' is declared already.")]
    [InlineData("try { } catch (a) { let »a }", "'a' is declared already.")]
    [InlineData("switch (1) { case 1: let a; case 2: let »a }", "'a' is declared already.")]
    [InlineData("for (const a of []) { var »a }", "'a' is declared already.")]
    [InlineData("class A { #a; »#a() { } }", "'#a' is declared already.")]
    [InlineData("class A { a() { return »this.#a } }", "No class around this has '#a'.")]
    [InlineData("class A { constructor() { } »constructor() { } }", "The class has a constructor already.")]
    [InlineData("class A { constructor() { »super() } }", "'super' can only be called in the constructor of a class that extends another.")]
    [InlineData("function f() { return »super.a }", "'super' can't be here.")]
    [InlineData("class A { a = »arguments }", "'arguments' can't be a name here.")]
    [InlineData("const »a", "This needs a value.")]
    [InlineData("let »{ a }", "This needs a value.")]
    [InlineData("if (a) »let b = 1", "A declaration has to be in a block here.")]
    [InlineData("»a() = 1", "This can't be changed.")]
    [InlineData("»a?.b = 1", "This can't be changed.")]
    [InlineData("[»a + 1] = b", "This can't be changed.")]
    [InlineData("[»...a, b] = c", "'...' has to be last.")]
    [InlineData("a = { »b = 1 }", "A property has ':' before its value.")]
    [InlineData("»a ?? b || c", "'??' needs parentheses when it is together with '||' or '&&'.")]
    [InlineData("»-a ** 2", "This needs parentheses, since it isn't clear if '**' comes first or last.")]
    [InlineData("function f() { »await a }", "'await' can only be in an async function.")]
    [InlineData("const f = () => a(»await b())", "'await' can only be in an async function.")]
    [InlineData("async (a = »await b) => a", "'await' can only be in an async function.")]
    [InlineData("{ using »a }", "This needs a value.")]
    [InlineData("{ using a = b; let »a }", "'a' is declared already.")]
    [InlineData("switch (a) { case 1: »using b = c }", "'using' has to be in a block or a function.")]
    [InlineData("»return 1", "There is no function to return from.")]
    [InlineData("»break", "There is nothing to jump to.")]
    [InlineData("a: { b(() => { »break a }) }", "There is no 'a' to jump to.")]
    [InlineData("a: { »continue a }", "There is no 'a' to jump to.")]
    [InlineData("»with (a) b", "'with' can't be in strict code.")]
    [InlineData("a = »010", "A number can't begin with 0 in strict code. In octal it begins with 0o.")]
    [InlineData("a = '»\\01'", "A number can't be after \\ in strict code. In hexadecimal it is after \\x.")]
    [InlineData("a = »`\\u`", "There is an escape in the template that means nothing.")]
    [InlineData("a = »1_", "The number isn't written in a right way.")]
    [InlineData("a = »3in [4]", "The number isn't written in a right way.")]
    [InlineData("a = »/b/gg", "The regular expression can't have the flags 'gg'.")]
    [InlineData("»package = 1", "'package' can't be a name here.")]
    [InlineData("a = { get b(»c) { } }", "A getter can't have parameters.")]
    [InlineData("»try { }", "'try' needs 'catch' or 'finally'.")]
    [InlineData("{ »import 'a' }", "'import' and 'export' can only be outermost in a module.")]
    [InlineData("export { »a }", "'a' isn't declared.")]
    [InlineData("export const a = 1; export { b as c, »b as a }; let b", "'a' is exported already.")]
    public void ErrorsAreFoundBeforeTheCodeRuns(string code, string message)
    {
        var position = code.IndexOf('»');
        code = code.Remove(position, 1);
        // The empty export makes it a module, and is after the code so that it doesn't move.
        var error = Assert.Throws<SyntaxException>(() => Compiler.Compile(code + "\nexport { }", "a.js"));
        Assert.Equal((message, 1, position + 1), (error.Message, error.Line, error.Column));
    }

    [Theory]
    [InlineData("a.js", "var a; var a; { let a; { let a } function b() { } } function b() { } export { a }")]
    [InlineData("a.js", "function f(a) { var a; function a() { } } try { } catch (a) { var a }")]
    [InlineData("a.js", "const f = function f() { let f }; class A { static { let f } #a; #b = o => #a in o; get #c() { } set #c(a) { } }")]
    [InlineData("a.js", "a: for (; ;) { switch (1) { case 1: continue a; default: break } } export { }")]
    [InlineData("a.js", "[a, b.c, [d], ...e] = { a, ...b } = c; ({ a: b.c = 1, d = 2, ...e.f } = g); (a) = 1; await b; for await (a.b of c) { } export { }")]
    [InlineData("a.js", "import.meta.a; export default class { constructor() { new.target } get a() { return super.a } } export * as b from 'b'")]
    // Not a module, so it can be CommonJS.
    [InlineData("a.js", "function f(a, a) { with (a) { } delete a } if (f) return; else function g() { } f(010, '\\01', package, new.target); { function h() { } function h() { } }")]
    // What only is a type can have the name of something else.
    [InlineData("a.ts", "interface A { } class A { a(b: string): void; a(b: any) { } } enum B { C } enum B { D = 1 } function f(): void; function f() { } export { A, type B as E, f }")]
    [InlineData("a.ts", "import type { A } from 'a'; import { type B } from 'b'; const A = 1, B = 2; (A as any) = 1; (<any>f)!.a = 1; export { A, B, C }")]
    [InlineData("a.tsx", "const A = <T,>({ a, ...b }: P<T>) => <><A.B a={a} {...b}>{...c}{/* */}</A.B></>; export default A")]
    public void WhatIsRightIsNoError(string path, string code) => Compiler.Compile(code, path);

    [Fact]
    public void ScriptsHaveRulesOfTheirOwn()
    {
        Assert.Equal("3", Runtime.ToStr(new JsEngine().Execute("var await = 1; await <!-- 2\n--> 3\n+ 2")));
        Assert.Equal("SyntaxError,ReferenceError,2", Runtime.ToStr(new JsEngine().Execute("""
            [() => new Function("let a; let a"), new Function("Date() = 1"), () => new Function("a, a", "return a")(1, 2)]
                .map(f => { try { return f() } catch (e) { return e.name } }).join()
            """)));
    }
}
