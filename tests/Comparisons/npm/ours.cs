// What compare.mjs compares. It writes a line with JSON for each file or app when it is done.
//
//   files <folder>        Compiles and minifies all files there, one by one.
//   apps <folder> <to>    Bundles the apps there in four ways and renders them in the engine.
//   memory <folder>       Renders the apps there many times, and measures how much memory each page takes.
#:project ../../../src/Pageside.Engine/Pageside.Engine.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

using System.Diagnostics;
using System.Text.Json;
using Pageside.Compiler;
using Pageside.Engine;

var output = TextWriter.Synchronized(Console.Out);
if (args is ["files", var folder])
{
    var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetExtension(f) is ".js" or ".mjs" or ".cjs" or ".ts" or ".mts" or ".tsx" or ".css" && !f.Contains(".d.", StringComparison.Ordinal));
    Parallel.ForEach(files, file =>
    {
        var source = File.ReadAllText(file);
        string? code = null, minified = null, error = null;
        try
        {
            if (file.EndsWith(".css", StringComparison.Ordinal))
            {
                minified = Minifier.MinifyCss(source);
            }
            else
            {
                code = Compiler.Compile(source, file).Code;
                minified = Minifier.Minify(code);
            }
        }
        catch (SyntaxException e)
        {
            error = $"({e.Line},{e.Column}) {e.Message}";
        }
        catch (Exception e)
        {
            error = e.ToString();
        }

        // Most files are JavaScript already, and stay the same.
        Write(new { path = Path.GetRelativePath(folder, file).Replace('\\', '/'), code = code == source ? null : code, minified, error });
    });
}
else if (args is ["apps", var apps, var to])
{
    var host = File.ReadAllText(Path.Combine(apps, "..", "host.js"));
    var ways = Directory.EnumerateFiles(apps, "*.tsx")
        .SelectMany(f => new[] { (App: f, Mode: "development"), (App: f, Mode: "production") })
        .SelectMany(a => new[] { (a.App, a.Mode, IsMinified: false), (a.App, a.Mode, IsMinified: true) });
    await Parallel.ForEachAsync(ways, async (way, _) =>
    {
        var name = Path.GetFileNameWithoutExtension(way.App);
        var file = Path.Combine(to, $"{name}.{way.Mode}{(way.IsMinified ? ".min" : "")}.js");
        string? html = null, error = null;
        try
        {
            var code = await BundleAsync(way.App, way.Mode, way.IsMinified);
            await File.WriteAllTextAsync(file, code, CancellationToken.None);
            var engine = new JsEngine();
            engine.Execute(host);
            engine.Execute(Script.Load(Script.Compile(code, Path.GetFileName(file), hasGlobals: false)));
            html = engine.Execute("html") as string;
        }
        catch (Exception e)
        {
            error = e is JsException js ? js.Details : e.ToString();
        }

        Write(new { app = name, mode = way.Mode, isMinified = way.IsMinified, file, html, error });
    });
}

else if (args is ["memory", var pages])
{
    var host = File.ReadAllText(Path.Combine(pages, "..", "host.js"));
    // An app that keeps its styles in a cache is also rendered with a new cache each time, since then all of them are made again.
    const string Cache = "\nconst cache = createCache()";
    var ways = Directory.EnumerateFiles(pages, "*.tsx").SelectMany(f => File.ReadAllText(f).Contains(Cache) ? new[] { (App: f, IsNew: false), (App: f, IsNew: true) } : [(App: f, IsNew: false)]);
    await Parallel.ForEachAsync(ways, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, async (way, _) =>
    {
        // What comes after this is done for each page.
        var source = File.ReadAllText(way.App);
        var at = source.LastIndexOf("\nhtml = ", StringComparison.Ordinal);
        var (before, page) = way.IsNew ? (source[..at].Replace(Cache, ""), Cache + source[at..]) : (source[..at], source[at..]);
        var code = await BundleAsync(way.App, "production", isMinified: false, $"{before}\nglobalThis.render = () => {{{page}\n}}");
        long least = long.MaxValue;
        // On a thread of its own, where nothing else is counted.
        var thread = new Thread(() =>
        {
            var engine = new JsEngine();
            engine.Execute(host);
            engine.Execute(Script.Load(Script.Compile(code, hasGlobals: false)));
            // .NET makes the code better while it runs, and then it can take less.
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 10 || clock.Elapsed.TotalSeconds < 5; i++)
            {
                var from = GC.GetAllocatedBytesForCurrentThread();
                engine.Invoke("render");
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - from);
            }
        }, 16 << 20);
        thread.Start();
        thread.Join();
        Write(new { app = Path.GetFileNameWithoutExtension(way.App), isNew = way.IsNew, bytes = least });
    });
}

// As Pageside does for the server.
static async Task<string> BundleAsync(string app, string mode, bool isMinified, string? source = null) => (await Bundler.BundleAsync(new()
{
    Entries = new Dictionary<string, string> { [Path.GetFileNameWithoutExtension(app)] = app },
    Root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(app)!, "..")),
    Conditions = ["worker", "module", mode],
    MainFields = ["module", "main"],
    Constants = new Dictionary<string, string> { ["process.env.NODE_ENV"] = mode },
    Fallbacks = new[] { "stream", "tty", "util" }.ToDictionary(n => n, _ => "./missing.cjs"),
    IsScript = true,
    IsMinified = isMinified,
    Load = path => source is not null && path == Path.GetFullPath(app) ? source : null,
})).Files[0].Code;

void Write(object line) => output.WriteLine(JsonSerializer.Serialize(line));
