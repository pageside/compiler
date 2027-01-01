using System.Globalization;
using Pageside.Engine.Node;

namespace Pageside.Compiler.Tests;

public class NodeEngineTests
{
    /// <summary>The same scripts as for our own engine. The answers are from Node 22, and Node 26 has other spaces in what formatRange writes.</summary>
    [Fact]
    public void ScriptsGiveTheSameAsInOurEngine()
    {
        using var engine = new NodeEngine();
        engine.Execute("globalThis.keep = value => void Promise.resolve(value).then(v => { globalThis.kept = String(v) }, e => { globalThis.kept = `Error: ${e}` }); globalThis.answer = () => kept");
        var different = new List<string>();
        foreach (var row in EngineTests.Scripts().Where(row => !row.Data.Item1.Contains("formatRange", StringComparison.Ordinal)))
        {
            var (script, expected) = row.Data;
            string? given;
            try
            {
                // Each has its own names, and the answer can be a promise.
                engine.Execute($"keep((0, eval)({System.Text.Json.JsonSerializer.Serialize("{" + script + "\n}")}))");
                given = engine.Invoke("answer") as string;
            }
            catch (ScriptException e)
            {
                given = e.Message;
            }

            if (given != expected)
            {
                different.Add($"{script}\n=> {given}\nnot {expected}");
            }
        }

        Assert.Empty(different);
    }

    [Fact]
    public void ValuesGoBothWays()
    {
        using var engine = new NodeEngine();
        object?[]? got = null;
        engine.SetFunction("ask", 2, a =>
        {
            got = a;
            return 42;
        });
        engine.Execute("globalThis.test = (...args) => [ask(...args, 'å😀', [1, ['b']]), ask.name, ask.length, typeof args[3], null]");

        var answer = Assert.IsType<object?[]>(engine.Invoke("test", "a\0b", 1.5, true, null));

        Assert.Equal(["a\0b", 1.5, true, null, "å😀", new object[] { 1.0, new object[] { "b" } }], got);
        Assert.Equal([42.0, "ask", 2.0, "undefined", null], answer);
    }

    [Fact]
    public void ErrorsTellWhereTheyAre()
    {
        using var engine = new NodeEngine();
        engine.Execute("globalThis.fail = () => { throw new TypeError('no customer') }\nglobalThis.text = () => { throw 'a text' }", "server.js");

        var error = Assert.Throws<ScriptException>(() => engine.Invoke("fail"));

        Assert.Equal("no customer", error.Message);
        Assert.Matches(@"^TypeError: no customer\n    at .*server\.js:1:\d+", error.Details);
        Assert.Equal("a text", Assert.Throws<ScriptException>(() => engine.Invoke("text")).Message);
        Assert.Contains("Unexpected", Assert.Throws<ScriptException>(() => engine.Execute("let = ;")).Message);
        Assert.Contains("isn't there", Assert.Throws<ScriptException>(() =>
        {
            engine.SetFunction("read", 0, _ => throw new FileNotFoundException("It isn't there."));
            engine.Execute("read()");
        }).Message);
    }

    [Theory]
    [InlineData("while (true);")]
    [InlineData("for (;;) try { for (;;); } catch {}")]
    [InlineData("(' '.repeat(1e6) + 'x').replace(/\\s+$/, '')")]
    public void WhatTakesTooLongCanBeStopped(string script)
    {
        using var engine = new NodeEngine { Timeout = TimeSpan.FromMilliseconds(200) };
        engine.Execute($"globalThis.stuck = () => {{ {script} }}");

        Assert.Throws<TimeoutException>(() => engine.Execute(script));
        Assert.Throws<TimeoutException>(() => engine.Invoke("stuck"));
        Assert.Equal(2.0, engine.Execute("1 + 1"));
    }

    [Fact]
    public void WhatGoesTooDeepIsAnError()
    {
        using var engine = new NodeEngine();

        Assert.Equal("Maximum call stack size exceeded", Assert.Throws<ScriptException>(() => engine.Execute("(function f() { return f() + 1 })()")).Message);
        Assert.Equal(2.0, engine.Execute("1 + 1"));
    }

    [Fact]
    public void ScriptsOnlySeeTheLanguage()
    {
        using var engine = new NodeEngine();

        Assert.Equal("", engine.Execute("['process', 'require', 'fetch', 'Buffer', 'setTimeout', '__engine'].filter(name => name in globalThis).join()"));
    }

    [Fact]
    public async Task ScriptsCanHaveAllOfNode()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(folder.FullName, "node_modules", "own"));
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "node_modules", "own", "index.js"), "module.exports = 'a package'", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "data.txt"), "a file", TestContext.Current.CancellationToken);
            using var engine = new NodeEngine(folder.FullName);
            engine.Execute("""
                globalThis.read = async file => {
                  const { readFile } = await import('node:fs/promises')
                  await new Promise(done => setTimeout(done, 20))
                  return [await readFile(file, 'utf8'), require('own'), typeof fetch, require('node:crypto').createHash('md5').update('a').digest('hex')]
                }
                globalThis.fail = async () => { throw new Error('no customer') }
                globalThis.never = () => new Promise(() => {})
                """);

            Assert.Equal(["a file", "a package", "function", "0cc175b9c0f1b6a831c399e269772661"],
                Assert.IsType<object?[]>(await engine.InvokeAsync("read", Path.Combine(folder.FullName, "data.txt"))));
            Assert.Equal("no customer", (await Assert.ThrowsAsync<ScriptException>(() => engine.InvokeAsync("fail"))).Message);
            engine.Timeout = TimeSpan.FromMilliseconds(100);
            await Assert.ThrowsAsync<TimeoutException>(() => engine.InvokeAsync("never"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("setInterval(() => {}, 5)")]
    [InlineData("require('node:http').createServer().listen(0, '127.0.0.1')")]
    [InlineData("setTimeout(() => { throw new Error('later') }, 1)")]
    [InlineData("Promise.reject(new Error('later'))")]
    [InlineData("try { process.exit(3) } catch {}")]
    public void WhatAScriptLeavesBehindDoesNotStopTheProgram(string script)
    {
        using var engine = new NodeEngine(AppContext.BaseDirectory);
        engine.Execute($"{script}; 1");
        Thread.Sleep(50);

        Assert.Equal(2.0, engine.Execute("1 + 1"));
    }

    [Fact]
    public async Task SeveralRunAtTheSameTime()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(at => Task.Run(() =>
        {
            using var engine = new NodeEngine();
            engine.Execute(string.Create(CultureInfo.InvariantCulture, $"globalThis.own = {at}; globalThis.get = () => own"));
            return engine.Invoke("get");
        })));

        Assert.Equal([0.0, 1.0, 2.0, 3.0], answers);
    }
}
