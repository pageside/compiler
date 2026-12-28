using System.Text.Json;
using Pageside.Engine;

namespace Pageside.Compiler.Tests;

public class EngineTests
{
    /// <summary>Scripts, and what Node says that they give. An empty line is between them.</summary>
    public static TheoryData<string, string> Scripts()
    {
        var data = new TheoryData<string, string>();
        foreach (var script in File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Cases", "engine.txt")).ReplaceLineEndings("\n").TrimEnd('\n').Split("\n\n"))
        {
            var parts = script.Split("\n=> ");
            data.Add(parts[0], JsonSerializer.Deserialize<string>(parts[1])!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void ScriptsGiveTheSameAsInNode(string script, string expected) => Assert.Equal(expected, Runtime.ToStr(new JsEngine().Execute(script)));

    [Fact]
    public void ScriptsAndCSharpCallEachOther()
    {
        var engine = new JsEngine();
        engine.SetFunction("twice", 1, a => Runtime.ToNumber(a[0]) * 2);
        engine.Execute("globalThis.run = (a, b) => twice(a) + b");
        Assert.Equal(7.0, engine.Invoke("run", 3.0, 1.0));
    }

    [Fact]
    public void WhatAScriptThrowsIsAnException()
    {
        var error = Assert.Throws<JsException>(() => new JsEngine().Execute("throw new TypeError('no')"));
        Assert.Equal("TypeError: no", error.Message);
    }

    [Fact]
    public async Task AScriptThatNeverEndsCanBeStopped()
    {
        var engine = new JsEngine();
        var script = Task.Run(() => engine.Execute("for (;;) { try { for (;;) { } } catch { } }"), TestContext.Current.CancellationToken);
        engine.Interrupt();
        await Assert.ThrowsAsync<TimeoutException>(() => script.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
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

    [Fact]
    public void WhatIsNotSupportedIsAnErrorWhenItIsCalled()
    {
        var engine = new JsEngine();
        engine.Execute("globalThis.later = async () => 1");
        Assert.Contains("An async function isn't supported", Assert.Throws<JsException>(() => engine.Invoke("later")).Message);
    }
}
