using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Pageside.Engine;

namespace Pageside.Compiler.Tests;

public class EngineTests
{
    /// <summary>Scripts, and what Node says that they give, or the standard when Node 22 doesn't have it yet. An empty line is between them.</summary>
    public static TheoryData<string, string> Scripts() => ScriptsIn("engine*.txt");

    public static TheoryData<string, string> ScriptsWithEval() => ScriptsIn("engine-eval.txt");

    private static TheoryData<string, string> ScriptsIn(string files)
    {
        var data = new TheoryData<string, string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Cases"), files).Order(StringComparer.Ordinal))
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
    public void ScriptsGiveTheSameAsInNode(string script, string expected) => GivesTheSame(new JsEngine().Execute(script), expected);

    // Numbers are faster there, since no other script can give it a BigInt.
    [Theory]
    [MemberData(nameof(Scripts))]
    public void ScriptsThatAreAloneGiveTheSameAsInNode(string script, string expected) =>
        GivesTheSame(new JsEngine().Execute(Script.Load(Script.Compile(script, hasGlobals: false))), expected);

    // What with and eval look for has to be called the same when the code is made short.
    [Theory]
    [MemberData(nameof(ScriptsWithEval))]
    public void WithAndEvalGiveTheSameWhenTheCodeIsShort(string script, string expected)
    {
        GivesTheSame(new JsEngine().Execute(Minifier.Minify(script, isInside: false)), expected);
        GivesTheSame(new JsEngine().Execute(Script.Load(Script.Compile(Minifier.Minify(script), hasGlobals: false))), expected);
    }

    private static void GivesTheSame(object? result, string expected)
    {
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
        Assert.Equal("undefinedundefined1", Runtime.ToStr(new JsEngine().Execute(Script.Load(Script.Compile(Source, hasGlobals: false)))));
    }

    // Each is run after the others. What it gives is the same in Node, where each is run with vm.runInContext.
    [Fact]
    public void ScriptsSeeWhatOthersHaveOutermost()
    {
        const string Taken = "SyntaxError", Constant = "TypeError: Assignment to constant variable.";
        var engine = new JsEngine();
        foreach (var (script, expected) in new[]
        {
            ("let a = 1, calls = 0; const b = 2; class C { static x = 3 } function up() { return ++calls }", "undefined"),
            ("[a, b, C.x, typeof a, typeof c, 'a' in globalThis, globalThis.b].join()", "1,2,3,number,undefined,false,"),
            ("a = 5; for (let i = 0; i < 20; i++) calls++; [a, delete a, up(), calls].join()", "5,false,21,21"),
            ("b = 3", Constant), ("'use strict'; b = 3", Constant), ("eval('b = 3')", Constant), ("new Function('return a + b')()", "7"),
            ("let d, a", Taken), ("var ok = 1, b", Taken), ("class C {}", Taken), ("let up", Taken), ("let undefined", Taken), ("eval('var a')", Taken),
            ("typeof ok + typeof d", "undefinedundefined"),
            ("eval('let b = 1; b') + (0, eval)('a = 10') + a", "21"),
            ("{ function a() {} function inBlock() {} } typeof a + typeof inBlock", "numberfunction"),
            // What is on the global object is hidden, also for the code that has found it there.
            ("const double = x => 2 * x; function most() { return Math.max(1, 2) + double(2) } most()", "6"),
            ("let Math = { max() { return 5 } }; most()", "9"), ("most() + globalThis.Math.max(3, 4)", "13"),
            // A text that grows stays as it was for the script that has kept it.
            ("let text = ''; function grow() { for (let i = 0; i < 400; i++) text += 'ab'; return text.length } grow()", "800"),
            ("let kept = text; grow(); text += 'c'; grow(); const last = text; text += 'd'; [kept, last, text].map(t => t.length + t.slice(-1)).join()", "800b,2401b,2402d"),
            ("grow(); [kept, last, text].map(t => t.length + t.slice(-1)).join()", "800b,2401b,3202b"),
            ("let bad = missing", "ReferenceError: missing is not defined"), ("bad", "ReferenceError: Cannot access 'bad' before initialization"),
            ("typeof bad", "ReferenceError: Cannot access 'bad' before initialization"), ("bad = 1", "ReferenceError: Cannot access 'bad' before initialization"),
        })
        {
            Assert.Equal((script, expected), (script, Run(script)));
        }

        Assert.Equal("undefined", Runtime.ToStr(engine.Execute(Script.Load(Script.Compile("let a; typeof globalThis.a", hasGlobals: false)))));

        string Run(string script)
        {
            try
            {
                return Runtime.ToStr(engine.Execute(script));
            }
            catch (JsException e)
            {
                return e.Message.StartsWith(Taken, StringComparison.Ordinal) ? Taken : e.Message;
            }
        }
    }

    [Fact]
    public void WaitingEndsWhenSomebodySaysSoOrTheTimeHasGone()
    {
        var engine = new JsEngine();
        Assert.Equal("not-equal,timed-out,true,2,1,0,1", engine.Execute("""
            const a = new Int32Array(new SharedArrayBuffer(16)), b = new BigInt64Array(a.buffer), log = [];
            const wait = (name, ...x) => { const r = Atomics.waitAsync(...x); if (r.async) r.value.then(v => log.push(`${name} ${v}`)); return r.async || r.value };
            [wait('', a, 0, 1), wait('', a, 0, 0, 0), ['first', 'second', 'third'].every(n => wait(n, a, 0, 0)) && wait('big', b, 1, 0n) && wait('time', a, 1, 0, 300) && wait('later', a, 1, 0),
                Atomics.notify(a, 0, 2), Atomics.notify(a, 0), Atomics.notify(a, 0), Atomics.notify(a, 2)].join()
            """));
        Assert.Equal("first ok,second ok,third ok,big ok", engine.Execute("log.join()"));
        Thread.Sleep(400);
        engine.Execute("0");
        Assert.Equal("time timed-out,1", engine.Execute("[log[4], Atomics.notify(a, 1)].join()"));
        Assert.Equal("later ok", engine.Execute("log[5]"));
    }

    // Regular expressions have a table of their own. Those that aren't letters are only tried next to letters.
    [Theory]
    [InlineData("ID_Start", "", "$_")]
    [InlineData("ID_Continue", "a", "$\u200c\u200d")]
    public void NamesCanHaveTheLettersThatUnicodeSays(string property, string before, string others)
    {
        var ranges = Runtime.ToStr(new JsEngine().Execute($$"""
            const ranges = [], isRight = /[\p{{{property}}}{{others}}]/u;
            for (let i = 0, from = -1; i <= 0x110000; i++) {
                const is = i < 0x110000 && isRight.test(String.fromCodePoint(i));
                if (is && from < 0) from = i;
                if (!is && from >= 0) { ranges.push(from, i - 1); from = -1 }
            }
            ranges.join()
            """)).Split(',').Select(int.Parse).Chunk(2).ToList();
        foreach (var some in ranges.SelectMany(r => Enumerable.Range(r[0], r[1] - r[0] + 1)).Chunk(2000))
        {
            var names = string.Concat(some.Select(c => $"x.{before}{char.ConvertFromUtf32(c)};"));
            Assert.Equal(names.Length, Compiler.Compile(names, "a.js").Code.Length);
        }

        foreach (var c in ranges.SelectMany(r => (int[])[r[0] - 1, r[1] + 1]).Where(c => c is > 127 and < 0x110000 and not (>= 0xd800 and < 0xe000)))
        {
            Assert.Throws<SyntaxException>(() => Compiler.Compile($"x.{before}{char.ConvertFromUtf32(c)}{before}", "a.js"));
        }
    }

    // The first ones stay, and so do those that somebody still has a function from.
    [Fact]
    public void CodeThatIsMadeWhenTheProgramRunsLeavesTheMemory()
    {
        var engine = new JsEngine();
        var sum = engine.Execute("""
            globalThis.kept = [];
            globalThis.types = [];
            let sum = 0;
            for (let i = 0; i < 1300; i++) {
                const make = new Function('a', `let n = a; return { next: () => n += ${i}, async later() { await null; return (() => n)() }, tag: () => (x => x)\`${i}\`, fail() { null.x } }`);
                sum += make(1).next();
                if (i % 100 == 99) kept.push(make(i)), types.push(new Function(`return class  T${i} { }`)());
            }
            sum
            """);
        Assert.Equal(1300.0 * 1299 / 2 + 1300, sum);
        for (var i = 0; i < 5; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.InRange(AppDomain.CurrentDomain.GetAssemblies().Count(a => a.IsCollectible), 1, 700);
        var kept = Assert.IsType<JsPromise>(engine.Execute("""
            Promise.all(kept.map(async (k, i) => [k.next(), await k.later(), k.tag()[0], k.tag() === k.tag()].join() === [i * 200 + 198, i * 200 + 198, i * 100 + 99, true].join())).then(all => all.join())
            """));
        Assert.Equal(string.Join(',', Enumerable.Repeat("true", 13)), Runtime.ToStr(kept.Value));
        Assert.Equal(true, engine.Execute("types.every((t, i) => String(t) === `class  T${i * 100 + 99} { }`) && String(kept[9].next) === '() => n += 999'"));
        Assert.Matches("^TypeError: [^\n]+\n    at fail \\(Script\\d+:3:", Assert.Throws<JsException>(() => engine.Execute("kept[9].fail()")).Details);
    }

    [Fact]
    public void ModulesCannotBeImportedInAScript()
    {
        var promise = Assert.IsType<JsPromise>(new JsEngine().Execute("import('./other.js').catch(e => e.message)"));
        Assert.Equal("Cannot find module './other.js'", promise.Value);
    }

    [Fact]
    public void TheProgramSaysWhatImportGives()
    {
        var asked = new List<string>();
        var engine = new JsEngine();
        engine.Import = (name, type) =>
        {
            asked.Add($"{name} {type}");
            return name switch
            {
                "./sv.js" => engine.Execute("({ hello: 'Hej', again: () => import('./sv.js') })"),
                "./later.js" => engine.Execute("(async () => { await null; return { later: true } })()"),
                "./bad.js" => engine.Execute("throw new RangeError('bad')"),
                "./wrong.js" => engine.Execute("let a; let a"),
                "./data.json" when type == "json" => engine.Execute("({ default: [1, 2] })"),
                _ => null,
            };
        };
        var result = Assert.IsType<JsPromise>(engine.Execute("""
            const log = [], name = 'sv';
            const error = promise => promise.then(() => 'no error', e => `${e.name}: ${e.message}`);
            (async () => {
              const first = import(`./${name}.js`).then(m => (log.push('loaded'), m));
              log.push('after');
              const messages = await first;
              log.push(messages.hello, messages === await import('./sv.js'), messages === await messages.again(), (await import('./later.js')).later);
              log.push((await import('./data.json', { with: { type: 'json' } })).default.length);
              log.push(await error(import('./data.json')), await error(import('./bad.js')), await error(import('./wrong.js')));
              log.push(await error(import('./sv.js', 1)), await error(import('./sv.js', { with: { type: 1 } })), await error(import('./sv.js', { with: { lang: 'sv' } })));
              log.push(await error(import({ toString() { throw new URIError('name') } })));
              return log.join('|');
            })()
            """));
        Assert.Equal("after|loaded|Hej|true|true|true|2|TypeError: Cannot find module './data.json'|RangeError: bad|SyntaxError: 'a' is declared already.|"
            + "TypeError: The second argument of import() must be an object|TypeError: The import attribute 'type' must be a string|TypeError: The import attribute 'lang' is not supported|URIError: name", result.Value);
        Assert.Equal(["./sv.js ", "./later.js ", "./data.json json", "./data.json ", "./bad.js ", "./wrong.js "], asked);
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
    public void NamesThatNobodyHasAnyMoreAreForgotten()
    {
        var engine = new JsEngine();
        engine.Execute("function read(json) { return JSON.parse(json) }");
        var kept = Read("""{"forgotten":1,"a":2,"b":3}""");
        var (shapes, names) = (new List<WeakReference>(), new List<WeakReference>());
        for (var i = 0; i < 10; i++)
        {
            ReadOthers();
            GC.Collect();
        }

        Assert.InRange(shapes.Count(s => s.IsAlive), 0, 5);
        // They are taken away now and then, not each time.
        Assert.InRange(names.Count(n => n.IsAlive), 0, 500);
        Assert.Same(kept.Shape, Read("""{"forgotten":4,"a":5,"b":6}""").Shape);

        JsObject Read(string json) => (JsObject)engine.Invoke("read", json)!;

        // On its own, so that nothing here still has them. The names are as in a Dictionary<Guid, T>, first or after one that is the same.
        [MethodImpl(MethodImplOptions.NoInlining)]
        void ReadOthers()
        {
            for (var i = 0; i < 100; i++)
            {
                shapes.Add(new(Read($$"""{"{{Guid.NewGuid()}}":1,"a":2}""").Shape));
                var shape = Read($$"""{"forgotten":1,"{{Guid.NewGuid()}}":2}""").Shape;
                shapes.Add(new(shape));
                names.Add(new(shape.KeyAt(1)));
            }
        }
    }

    [Fact]
    public void WhatIsKnownAboutCopiesOfObjectsIsForgotten()
    {
        var engine = new JsEngine();
        engine.Execute("function copy(json) { const from = JSON.parse(json), { a, ...rest } = from; return [from, rest, { b: 1, ...from }] }");
        var shapes = new List<WeakReference>();
        for (var i = 0; i < 10; i++)
        {
            CopyOthers();
            GC.Collect();
        }

        // The places that copy know the last few, and the one that reads a up to 70.
        Assert.InRange(shapes.Count(s => s.IsAlive), 0, 100);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void CopyOthers()
        {
            for (var i = 0; i < 100; i++)
            {
                var all = (JsArray)engine.Invoke("copy", $$"""{"a":1,"{{Guid.NewGuid()}}":1,"b":2}""")!;
                shapes.AddRange(all.Items.Take(all.Count).Select(o => new WeakReference(((JsObject)o!).Shape)));
            }
        }
    }

    [Fact]
    public void WhatAScriptThrowsIsAnException()
    {
        var error = Assert.Throws<JsException>(() => new JsEngine().Execute("throw new TypeError('no')"));
        Assert.Equal("TypeError: no", error.Message);
    }

    [Theory]
    [InlineData("[", "]")]
    [InlineData("""{"a":""", "}")]
    [InlineData("""[{"a":""", "}]")]
    public void JsonThatIsTooDeepIsAnErrorAndDoesNotEndTheProcess(string start, string end)
    {
        var engine = new JsEngine();
        engine.Execute("""
            function read(start, end, depth) {
              try { return typeof JSON.parse(start.repeat(depth) + '1' + end.repeat(depth)) } catch (e) { return `${e}` }
            }
            """);

        Assert.Equal("RangeError: Maximum call stack size exceeded", engine.Invoke("read", start, end, 1_000_000));
        Assert.Equal("object", engine.Invoke("read", start, end, 1000));
    }

    [Theory]
    // The property, and not what has it.
    [InlineData("price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:1")]
    // Functions without a name, and built in ones in between.
    [InlineData("[{}].map(row => price(row))", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:17|page.js:16:6")]
    [InlineData("((a, b) => a.c + b)(undefined, 1)", "TypeError: Cannot read properties of undefined (reading 'c')|page.js:16:14|page.js:16:20")]
    [InlineData("new Cart()", "Error: empty|Cart (page.js:6:11)|page.js:16:1")]
    [InlineData("`${{ toString() { return missing } }}`", "ReferenceError: missing is not defined|toString (page.js:16:26)|page.js:16:4")]
    [InlineData("const lines = lazy(); lines.next()", "Error: lazy|lazy (page.js:11:13)|page.js:16:29")]
    // What is over doesn't show, however it ended.
    [InlineData("try { new Cart() } catch { } price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:30")]
    [InlineData("try { new Cart() } finally { price({}) }", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:30")]
    [InlineData("load().catch(() => 0); price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:24")]
    [InlineData("new Promise(() => price({})).catch(() => 0); price({})", "TypeError: Cannot read properties of undefined (reading 'amount')|price (page.js:2:20)|page.js:16:46")]
    // Only the ten last ones.
    [InlineData("down(6000)", "Error: bottom|down (page.js:14:39)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)|down (page.js:14:67)")]
    [InlineData("const own = { name: 'Own', message: 'text' }; Error.captureStackTrace(own); throw new Error(own.stack)", "Error: Own: text|page.js:16:53|page.js:16:83")]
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
    // Loops that read nothing that can change. After a while .NET optimizes them, and must not move the check out of them.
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
    [InlineData("new Array(2 ** 32 - 1).fill(0)")]
    [InlineData("[].includes.call({ length: 2 ** 53 - 1 }, 1)")]
    [InlineData("[].reverse.call({ length: 2 ** 53 - 1 })")]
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

    /// <summary>.NET can't be stopped while it does these. So twice as much text may not take four times as long.</summary>
    [Theory]
    [InlineData("parseInt('9'.repeat(1e7))", double.PositiveInfinity)]
    [InlineData("parseInt('-' + 'z'.repeat(1e7), 36)", double.NegativeInfinity)]
    [InlineData("parseInt('9'.repeat(1e7), 37)", double.NaN)]
    [InlineData("parseInt('0'.repeat(1e6) + '12')", 12.0)]
    [InlineData("('a' + '\\u0300\\u0316'.repeat(1e6)).normalize('NFD').lastIndexOf('\\u0316')", 1e6)]
    [InlineData("('a' + '\\u0300\\u0316'.repeat(1e6)).normalize('NFKC').length", 2e6)]
    [InlineData("'\\u0300\\u0316'.repeat(1e6).localeCompare('\\u0316\\u0300'.repeat(1e6))", 0.0)]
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
    [InlineData("1n << 1048576n")]
    [InlineData("const a = 1n << 600000n; a * a")]
    [InlineData("BigInt('9'.repeat(1e7))")]
    [InlineData("BigInt('0x' + 'f'.repeat(262145))")]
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
