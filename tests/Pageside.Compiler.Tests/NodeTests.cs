using System.Numerics;
using Pageside.Engine;

namespace Pageside.Compiler.Tests;

/// <summary>What the engine can do because there is a Node in it.</summary>
public class NodeTests
{
    [Fact]
    public void WithoutAFolderScriptsOnlySeeTheLanguage()
    {
        using var engine = new JsEngine();

        Assert.Equal("", engine.Execute("['process', 'require', 'fetch', 'Buffer', 'setTimeout', 'console', 'folder'].filter(name => name in globalThis).join()"));
        Assert.Equal("object", engine.Execute("typeof Temporal"));
    }

    [Fact]
    public async Task WithAFolderScriptsHaveAllOfNode()
    {
        var folder = Directory.CreateTempSubdirectory("å \"");
        try
        {
            Directory.CreateDirectory(Path.Combine(folder.FullName, "node_modules", "own"));
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "node_modules", "own", "index.js"), "module.exports = 'a package'", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "data.txt"), "a file", TestContext.Current.CancellationToken);
            using var engine = new JsEngine(folder: folder.FullName);
            engine.Execute("""
                globalThis.read = async file => {
                  const { readFile } = await import('node:fs/promises')
                  await new Promise(done => setTimeout(done, 20))
                  return [await readFile(file, 'utf8'), require('own'), typeof fetch, require('node:crypto').createHash('md5').update('a').digest('hex')].join()
                }
                globalThis.fail = async () => { throw new TypeError('no customer') }
                globalThis.never = () => new Promise(() => {})
                globalThis.now = () => 1
                """);

            Assert.Equal("a file,a package,function,0cc175b9c0f1b6a831c399e269772661", await engine.InvokeAsync("read", Path.Combine(folder.FullName, "data.txt")));
            Assert.Equal(1.0, await engine.InvokeAsync("now"));
            var error = await Assert.ThrowsAsync<JsException>(() => engine.InvokeAsync("fail"));
            Assert.Equal("TypeError: no customer", error.Message);
            Assert.Matches(@"^TypeError: no customer\n    at .*script:\d+:\d+", error.Details);
            Assert.Equal("TypeError: scope[name] is not a function", (await Assert.ThrowsAsync<JsException>(() => engine.InvokeAsync("missing"))).Message);

            // The engine can do other things meanwhile.
            var never = engine.InvokeAsync("never");
            Assert.Equal(1.0, engine.Invoke("now"));
            engine.Interrupt();
            await Assert.ThrowsAsync<TimeoutException>(() => never.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
            engine.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.InvokeAsync("now"));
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
        using var engine = new JsEngine(folder: AppContext.BaseDirectory);
        engine.Execute($"{script}; 1");
        Thread.Sleep(50);

        Assert.Equal(2.0, engine.Execute("1 + 1"));
    }

    [Fact]
    public void AnEngineThatIsStuckCanBeDisposed()
    {
        using var started = new SemaphoreSlim(0);
        var engine = new JsEngine(folder: AppContext.BaseDirectory);
        engine.SetFunction("started", 0, _ => started.Release());
        var script = Task.Run(() => engine.Execute("setTimeout(() => { started(); while (true); }, 1); 1"), TestContext.Current.CancellationToken);
        started.Wait(TestContext.Current.CancellationToken);

        engine.Dispose();

        Assert.True(script.IsCompletedSuccessfully);
    }

    [Fact]
    public void AllKindsOfValuesGoBothWays()
    {
        using var engine = new JsEngine();
        object?[]? got = null;
        engine.SetFunction("ask", 2, a =>
        {
            got = a.ToArray();
            return new object?[] { "x", new object?[] { 42, null } };
        });
        engine.Execute("globalThis.test = (...args) => { const answer = ask(...args, 'å😀', 2n ** 70n); return [answer instanceof Array, answer[1][0], ask.name, ask.length, null, -0, 2n ** 70n, args[4]] }");

        var answer = Assert.IsType<JsArray>(engine.Invoke("test", "a\0b", 1.5, true, null, -BigInteger.Pow(3, 50)));

        Assert.Equal(["a\0b", 1.5, true, null, -BigInteger.Pow(3, 50), "å😀", BigInteger.Pow(2, 70)], got);
        Assert.Equal([true, 42.0, "ask", 2.0, Null.Value, -0.0, BigInteger.Pow(2, 70), -BigInteger.Pow(3, 50)], answer.Values);
    }

    [Fact]
    public void WhatCSharpThrowsIsAnErrorInTheScript()
    {
        using var engine = new JsEngine();
        engine.SetFunction("read", 0, _ => throw new FileNotFoundException("It isn't there."));
        engine.SetFunction("again", 0, _ => engine.Execute("throw Object.assign(new RangeError('inner'), { code: 7 })"));

        Assert.Equal("true It isn't there.", engine.Execute("try { read() } catch (e) { `${e instanceof Error} ${e.message}` }"));
        Assert.Equal("RangeError inner 7", engine.Execute("try { again() } catch (e) { `${e.name} ${e.message} ${e.code}` }"));
    }

    [Fact]
    public void WhatIsWrongInAScriptHasItsPlace()
    {
        var error = Assert.Throws<JsException>(() => Script.Compile("const a = 1\nlet b = ;", "page.js", hasGlobals: false));
        Assert.Equal("SyntaxError: Unexpected token ';'\n    at page.js:2:9", error.Details);
        error = Assert.Throws<JsException>(() => Script.Compile("let b = ;", "page.js", hasGlobals: false));
        Assert.Equal("SyntaxError: Unexpected token ';'\n    at page.js:1:9", error.Details);
    }
}
