using System.Text;
using System.Text.Json;
using Pageside.Engine;

namespace Pageside.Compiler.Tests;

public class EngineTests
{
    /// <summary>Scripts, and what Node says that they give. An empty line is between them. V8 has newer texts for some languages than Node.</summary>
    public static TheoryData<string, string> Scripts()
    {
        var data = new TheoryData<string, string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Cases"), "engine*.txt").Order(StringComparer.Ordinal))
        {
            foreach (var script in File.ReadAllText(file).Replace("\r\n", "\n").TrimEnd('\n').Split("\n\n"))
            {
                var parts = script.Split("\n=> ");
                data.Add(parts[0], JsonSerializer.Deserialize<string>(parts[1])!);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void ScriptsGiveTheSameAsInNode(string script, string expected)
    {
        var result = new JsEngine().Execute(script);
        if (result is JsPromise promise)
        {
            Assert.True(promise.IsSettled && !promise.IsRejected);
            result = promise.Value;
        }

        Assert.Equal(expected, Runtime.ToStr(result));
    }

    [Fact]
    public void ScriptsHaveTheirVariablesOnTheGlobalObjectWhenTheyAreToHaveThem()
    {
        const string Source = "var a = 1; function f() { return a } typeof globalThis.a + typeof globalThis.f + f()";
        Assert.Equal("numberfunction1", Runtime.ToStr(new JsEngine().Execute(Script.Load(Script.Compile(Source)))));

        var engine = new JsEngine();
        engine.Execute(Script.Load(Script.Compile("var a = 1; function f() { return a } globalThis.seen = typeof globalThis.a + typeof globalThis.f + f()", hasGlobals: false)));
        Assert.Equal("undefinedundefined1", engine.Execute("seen"));
    }

    [Fact]
    public void ModulesCannotBeImportedInAScript()
    {
        var promise = Assert.IsType<JsPromise>(new JsEngine().Execute("import('./other.js').catch(e => e.message)"));
        Assert.Equal("Not supported", promise.Value);
    }

    [Fact]
    public void ScriptsAndCSharpCallEachOther()
    {
        var engine = new JsEngine();
        engine.SetFunction("twice", 1, a => Runtime.ToNumber(a[0]) * 2);
        engine.Execute("globalThis.run = (a, b) => twice(a) + b");
        Assert.Equal(7.0, engine.Invoke("run", 3.0, 1.0));
    }

    [Fact]
    public void ValuesFromDotNetAreTheSameAsInScripts()
    {
        var engine = new JsEngine();
        engine.SetFunction("give", 1, a => Runtime.ToStr(a[0]) switch { "no" => false, "count" => 3, _ => 4L });
        engine.Execute("""
            function look(value) { return [typeof value, value ? 'yes' : 'no', value === false || value === 2 || value === undefined].join() }
            function given() { return [give('no') ? 1 : 2, give('no') === false, give('count') + give('size')].join() }
            """);

        Assert.Equal("boolean,no,true", engine.Invoke("look", false));
        Assert.Equal("number,yes,true", engine.Invoke("look", 2));
        Assert.Equal("undefined,no,true", engine.Invoke("look", [null]));
        Assert.Equal("object,no,false", engine.Invoke("look", Null.Value));
        Assert.Equal("2,true,7", engine.Invoke("given"));
    }

    [Fact]
    public void AScriptCalculatesWithABigIntFromAnother()
    {
        var engine = new JsEngine();
        engine.Execute("globalThis.big = 5n; function negate(x) { return -x }");

        Assert.Equal("-5,3,10,true", engine.Execute("[negate(big), big - negate(-2n), big * give(), big > 4].join(); function give() { return big - big / big - big / big - big / big }"));
    }

    [Fact]
    public void WhatAScriptThrowsIsAnException()
    {
        var error = Assert.Throws<JsException>(() => new JsEngine().Execute("throw new TypeError('no')"));
        Assert.Equal("TypeError: no", error.Message);
    }

    [Theory]
    [InlineData("function f() { return f() + 1 } f()")]
    [InlineData("(0, eval)('('.repeat(1e6) + '1' + ')'.repeat(1e6))")]
    public void WhatIsTooDeepIsAnErrorAndDoesNotEndTheProcess(string script)
    {
        var engine = new JsEngine();
        Assert.Throws<InsufficientExecutionStackException>(() => engine.Execute(script));
        Assert.Equal("RangeError: Maximum call stack size exceeded", engine.Execute($"try {{ eval({JsonSerializer.Serialize(script)}) }} catch (e) {{ `${{e}}` }}"));
    }

    [Theory]
    [InlineData("const a = []; for (;;) a.push(new Array(1e5).fill(1.5))", "The scripts use more than 200 MB.")]
    [InlineData("const a = []; for (;;) a.push(new Uint8Array(1e7).fill(1))", "RangeError: Array buffer allocation failed")]
    public void TooMuchMemoryIsAnErrorAndDoesNotEndTheProcess(string script, string expected)
    {
        using var engine = new JsEngine(maxMemory: 200 << 20);
        Assert.Equal(expected, Assert.Throws<JsException>(() => engine.Execute($"(() => {{ {script} }})()")).Message);
        Assert.Equal(2.0, engine.Execute("1 + 1"));
    }

    [Theory]
    // The property, and not what has it.
    [InlineData("price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:1|page.js:17:3")]
    // Functions without a name, and built in ones in between. The last line is the function that the script is in, since it isn't to have globals.
    [InlineData("[{}].map(row => price(row))", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:17|Array.map (<anonymous>)|page.js:16:6|page.js:17:3")]
    [InlineData("((a, b) => a.c + b)(undefined, 1)", "TypeError: Cannot read properties of undefined (reading 'c')|page.js:16:14|page.js:16:20|page.js:17:3")]
    [InlineData("new Cart()", "Error: empty|new Cart (page.js:6:11)|page.js:16:1|page.js:17:3")]
    [InlineData("`${{ toString() { return missing } }}`", "ReferenceError: missing is not defined|Object.toString (page.js:16:19)|page.js:16:6|page.js:17:3")]
    [InlineData("const lines = lazy(); lines.next()", "Error: lazy|lazy (page.js:11:13)|lazy.next (<anonymous>)|page.js:16:29|page.js:17:3")]
    // What is over doesn't show, however it ended.
    [InlineData("try { new Cart() } catch { } price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:30|page.js:17:3")]
    [InlineData("try { new Cart() } finally { price({}) }", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:30|page.js:17:3")]
    [InlineData("load().catch(() => 0); price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:24|page.js:17:3")]
    [InlineData("new Promise(() => price({})).catch(() => 0); price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:46|page.js:17:3")]
    // Only the ten last ones.
    [InlineData("down(6000)", "Error: bottom|down (page.js:14:39)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)")]
    [InlineData("const own = { name: 'Own', message: 'text' }; Error.captureStackTrace(own); throw new Error(own.stack)", "Error: Own: text|page.js:16:53|page.js:17:3|page.js:16:83|page.js:17:3")]
    public void ErrorsTellWhereTheyComeFrom(string script, string expected)
    {
        const string Start = """
            function price(row) {
              return row.price.amount;
            }
            class Cart {
              constructor() {
                throw new Error('empty');
              }
            }
            function* lazy() {
              if (globalThis)
                  throw new Error('lazy');
            }
            async function load() { price({}) }
            function down(n) { if (n === 0) throw new Error('bottom'); return down(n - 1) + 1 }


            """;
        var code = Start.ReplaceLineEndings("\n");
        var error = Assert.Throws<JsException>(() => new JsEngine().Execute(Script.Load(Script.Compile(code + script, "page.js", hasGlobals: false))));
        Assert.Equal(expected.Replace("|", "\n    at "), error.Details);
    }

    [Fact]
    public void AnErrorInAPromiseTellsWhereItComesFrom()
    {
        var engine = new JsEngine();
        engine.Execute(Script.Load(Script.Compile("""
            const wait = async () => {
              await null;
              null.x;
            };
            wait().catch(e => { globalThis.error = e.stack });
            """.ReplaceLineEndings("\n"), "page.js")));
        Assert.Equal("TypeError: Cannot read properties of null (reading 'x')\n    at wait (page.js:3:8)", engine.Execute("error"));
    }

    [Fact]
    public void WhatIsThrownWithoutAnErrorHasOnlyAMessage() =>
        Assert.Equal("text", Assert.Throws<JsException>(() => new JsEngine().Execute("throw 'text'")).Details);

    [Fact]
    public async Task AScriptThatNeverEndsCanBeStopped()
    {
        var engine = new JsEngine();
        var script = Task.Run(() => engine.Execute("for (;;) { try { for (;;) { } } catch { } }"), TestContext.Current.CancellationToken);
        engine.Interrupt();
        await Assert.ThrowsAsync<TimeoutException>(() => script.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    /// <summary>What would take minutes, years or forever.</summary>
    [Theory]
    // Loops that read nothing that can change.
    [InlineData("while (true);")]
    [InlineData("for (;;);")]
    [InlineData("do { } while (true)")]
    [InlineData("(() => { let n = 0; while (true) n++ })()")]
    [InlineData("(() => { for (let i = 0; i < 1;); })()")]
    [InlineData("(() => { a: while (true) for (;;) continue a })()")]
    [InlineData("(function* () { while (true); })().next()")]
    [InlineData("(async () => { while (true); })()")]
    // The time grows with the square of the text, but each try is short.
    [InlineData("('x' + ' '.repeat(1e6) + 'y').replace(/\\s+$/, '')")]
    [InlineData("('ab'.repeat(5e5) + 'y').search(/(?:ab?)+$/)")]
    [InlineData("('a'.repeat(1e6) + 'b').replace(/a(?=.*b)/g, '')")]
    [InlineData("('a'.repeat(1e6) + 'b').replace(/a(?!(?:a|b)*c)/g, '')")]
    [InlineData("('a'.repeat(1e6) + 'b').search(/(a+)\\1c/)")]
    [InlineData("('a'.repeat(1e6) + 'b').search(/^(a+)+$/)")]
    // Each match is short.
    [InlineData("[...'a'.repeat(1e7).matchAll(/a/g)]")]
    [InlineData("(function f(n) { return n < 2 ? n : f(n - 1) + f(n - 2) })(90)")]
    [InlineData("const a = Array.from({ length: 1e5 }, (_, i) => i); a.forEach(() => a.forEach(() => a.forEach(() => { })))")]
    [InlineData("for (const x of new Array(2 ** 32 - 1).values().filter(x => x)) { }")]
    [InlineData("Object.fromEntries({ [Symbol.iterator]: () => ({ next: () => ({ value: [1, 1] }) }) })")]
    [InlineData("let a = [1]; for (let i = 0; i < 90; i++) a = [a, a]; JSON.stringify(a)")]
    [InlineData("const f = () => Promise.resolve().then(f); f()")]
    public async Task ScriptsStopWhateverTheyAreDoing(string source)
    {
        var engine = new JsEngine();
        using var started = new SemaphoreSlim(0);
        engine.SetFunction("started", 0, _ => started.Release());
        var script = Task.Run(() => engine.Execute($"started(); {source}"), TestContext.Current.CancellationToken);
        await started.WaitAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(script.IsCompleted);

        engine.Interrupt();

        await Assert.ThrowsAsync<TimeoutException>(() => script.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(script.IsFaulted);
    }

    /// <summary>V8 can't be stopped while it does these.</summary>
    [Theory]
    [InlineData("parseInt('9'.repeat(1e7))", double.PositiveInfinity)]
    [InlineData("parseInt('-' + 'z'.repeat(1e7), 36)", double.NegativeInfinity)]
    [InlineData("parseInt('0'.repeat(1e6) + '12')", 12.0)]
    [InlineData("('a' + '\\u0300\\u0316'.repeat(1e4)).normalize('NFD').lastIndexOf('\\u0316')", 1e4)]
    public async Task LongTextsAreFast(string source, double expected)
    {
        var script = Task.Run(() => new JsEngine().Execute(source), TestContext.Current.CancellationToken);
        Assert.Equal(expected, await script.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("NFC", NormalizationForm.FormC)]
    [InlineData("NFD", NormalizationForm.FormD)]
    [InlineData("NFKC", NormalizationForm.FormKC)]
    [InlineData("NFKD", NormalizationForm.FormKD)]
    public void ManyAccentsGetTheSameOrderAsInDotNet(string name, NormalizationForm form)
    {
        // Below, above, inside and beside the letter, some that are the same as two others, one that isn't in the first 65,536, and some that
        // have no order, which the others don't go past.
        string[] accents = ["\u0316", "\u0300", "\u0301", "\u0334", "\u0345", "\u0344", "\u0f73", "\u3099", "\uff9e", "\U0001d165", "\u0e31", "\ufe0f"];
        var random = new Random(1);
        for (var i = 0; i < 100; i++)
        {
            var text = string.Concat(Enumerable.Range(0, 3).Select(_ => $"{"eé가か"[random.Next(4)]}{string.Concat(random.GetItems(accents, random.Next(40, 200)))}"));
            Assert.Equal(text.Normalize(form), new JsEngine().Execute($"'{text}'.normalize('{name}')"));
        }
    }

    [Theory]
    [InlineData("3n ** 1000000000n")]
    [InlineData("1n << 1073741824n")]
    [InlineData("const a = 1n << 600000000n; a * a")]
    public void ABigIntHasAGreatestSize(string script)
    {
        var error = Assert.Throws<JsException>(() => new JsEngine().Execute(script));
        Assert.Equal("RangeError: Maximum BigInt size exceeded", error.Message);
    }

    [Fact]
    public async Task LongSumsAreFastToCompile()
    {
        var sum = string.Join(" + ", Enumerable.Repeat("a", 2000));
        var script = Task.Run(() => new JsEngine().Execute($"(() => {{ let a = [1][0]; return {sum} }})()"), TestContext.Current.CancellationToken);
        Assert.Equal(2000.0, await script.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    /// <summary>Threads have less room on Windows, and .NET stops the whole process when it ends.</summary>
    [Theory]
    [InlineData("a", " + a", "")]
    [InlineData("a", " ? a : a", "")]
    [InlineData("1", "(", ")")]
    [InlineData("1", "[", "]")]
    [InlineData("1", "{a:", "}")]
    [InlineData("1", "!", "")]
    [InlineData("1", "a=>", "")]
    [InlineData("1", "f(", ")")]
    [InlineData("1", "`${", "}`")]
    [InlineData("1", "()=>{return ", "}")]
    public void CodeInsideOtherCodeFitsOnASmallStack(string middle, string before, string after)
    {
        foreach (var length in new[] { 5000, 40_000 })
        {
            var count = length / (before.Length + after.Length);
            var isAfter = before[0] == ' ';
            var code = "const x = " + (isAfter ? middle + string.Concat(Enumerable.Repeat(before, count))
                : string.Concat(Enumerable.Repeat(before, count)) + middle + string.Concat(Enumerable.Repeat(after, count)));
            Exception? error = null;
            var thread = new Thread(
                () =>
                {
                    try
                    {
                        Compiler.Compile(code, "a.ts");
                        Contents.Of(code, "a.ts");
                        Minifier.Minify(code);
                        Script.Compile(code);
                    }
                    catch (InsufficientExecutionStackException)
                    {
                        // V8 has less room than the compiler, but it tells so.
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                },
                maxStackSize: 1536 * 1024);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "It takes too long.");
            Assert.Null(error);
        }
    }

    [Fact]
    public void EnginesShareTheCodeButNotTheVariables()
    {
        var script = Script.Load(Script.Compile("let count = 0; globalThis.next = () => { let a = { count }; a.b = ++count; return a.b }"));
        var results = new double[8];
        Parallel.For(0, results.Length, i =>
        {
            var engine = new JsEngine();
            engine.Execute(script);
            for (var n = 0; n < 5000; n++)
            {
                results[i] = (double)engine.Invoke("next")!;
            }
        });
        Assert.All(results, r => Assert.Equal(5000, r));
    }
}
