// Renders the apps in npm/apps in our own engine and in Node inside .NET, and compares the HTML, the time and the memory.
//
//   cd tests/Comparisons/npm && npm ci --ignore-scripts
//   dotnet run -c Release tests/Comparisons/node.cs                The HTML of all apps
//   dotnet run -c Release tests/Comparisons/node.cs ours react 4   Time and memory for one app, with 4 engines at the same time. Or node.
#:project ../../src/Pageside.Engine/Pageside.Engine.csproj
#:project ../../src/Pageside.Engine.Node/Pageside.Engine.Node.csproj
#:property PublishAot=false

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Pageside.Compiler;
using Pageside.Engine;
using Pageside.Engine.Node;

var root = Path.Combine(Folder(), "npm");
var host = File.ReadAllText(Path.Combine(root, "host.js"));
if (args is [var kind, var app, var count])
{
    await MeasureAsync(kind == "node", await BundleAsync(app, isAgain: true), int.Parse(count));
    return 0;
}

var differences = 0;
foreach (var name in Directory.EnumerateFiles(Path.Combine(root, "apps"), "*.tsx").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal))
{
    var code = await BundleAsync(name, isAgain: false);
    var ours = new JsEngine();
    ours.Execute(host);
    ours.Execute(Script.Load(Script.Compile(code, $"{name}.js", hasGlobals: false)));
    using var node = new NodeEngine();
    node.Execute(host, "host.js");
    node.Execute(code, $"{name}.js");
    var (a, b) = ((string)ours.Execute("html")!, (string)node.Execute("html")!);
    var at = a.Zip(b).TakeWhile(pair => pair.First == pair.Second).Count();
    differences += a == b ? 0 : 1;
    Console.WriteLine(a == b ? $"{name}: the same, {a.Length} characters" : $"{name}: differs\n  ours: {Around(a, at)}\n  node: {Around(b, at)}");
}

return differences;

static string Around(string html, int at) => html[Math.Max(0, at - 60)..Math.Min(html.Length, at + 60)];

static string Folder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

// As Pageside does for the server. An app renders once when it runs, so to measure it there has to be a function that does it again.
async Task<string> BundleAsync(string name, bool isAgain)
{
    var bundle = await Bundler.BundleAsync(new()
    {
        Entries = new Dictionary<string, string> { [name] = Path.Combine(root, "apps", $"{name}.tsx") },
        Root = Path.GetFullPath(root),
        Conditions = ["worker", "module", "production"],
        MainFields = ["module", "main"],
        Constants = new Dictionary<string, string> { ["process.env.NODE_ENV"] = "production" },
        Fallbacks = new[] { "stream", "tty", "util" }.ToDictionary(n => n, _ => "./missing.cjs"),
        IsScript = true,
        Load = path => isAgain && Path.GetFileName(path) == $"{name}.tsx" ? Again(File.ReadAllText(path)) : null,
    });
    return bundle.Files[0].Code;
}

static string Again(string source)
{
    var at = source.LastIndexOf("\nhtml = ", StringComparison.Ordinal);
    return at < 0 ? throw new NotSupportedException("The app doesn't end with html = ….") : $"{source[..at]}\nglobalThis.render = () => {{ {source[at..]}\nreturn html }}";
}

// With so many engines at the same time, each in a thread of its own, as in an app with many visitors.
async Task MeasureAsync(bool isNode, string code, int count)
{
    var before = Memory();
    var watch = Stopwatch.StartNew();
    var script = isNode ? null : Script.Load(Script.Compile(code, "app.js", hasGlobals: false));
    var compiled = watch.ElapsedMilliseconds;
    var engines = new Func<object?>[count];
    for (var at = 0; at < count; at++)
    {
        engines[at] = Start();
        engines[at]();
        if (at == 0 || at == count - 1)
        {
            Console.WriteLine($"Engine {at + 1} has rendered after {watch.ElapsedMilliseconds} ms, {compiled} of them to compile. {Memory() - before} MB more than before.");
        }
    }

    await RunAsync(TimeSpan.FromSeconds(6));
    Console.WriteLine($"Warm: {await RunAsync(TimeSpan.FromSeconds(3)):0} pages a second. {Memory() - before} MB more than before.");
    watch.Restart();
    var renders = 0;
    for (; watch.Elapsed < TimeSpan.FromSeconds(2); renders++)
    {
        engines[0]();
    }

    Console.WriteLine($"Warm, one at a time: {watch.Elapsed.TotalMilliseconds / renders:0.00} ms");
    Environment.Exit(0);

    Func<object?> Start()
    {
        if (isNode)
        {
            var node = new NodeEngine { Timeout = TimeSpan.FromSeconds(5) };
            node.Execute(host, "host.js");
            node.Execute(code, "app.js");
            return () => node.Invoke("render");
        }

        var engine = new JsEngine();
        engine.Execute(host);
        engine.Execute(script!);
        return () => engine.Invoke("render");
    }

    async Task<double> RunAsync(TimeSpan time)
    {
        var (all, clock) = (0, Stopwatch.StartNew());
        await Task.WhenAll(engines.Select(engine => Task.Factory.StartNew(() =>
        {
            for (; clock.Elapsed < time; Interlocked.Increment(ref all))
            {
                engine();
            }
        }, TaskCreationOptions.LongRunning)));
        return all / clock.Elapsed.TotalSeconds;
    }
}

static long Memory()
{
    using var process = Process.GetCurrentProcess();
    return process.WorkingSet64 / 1_000_000;
}
