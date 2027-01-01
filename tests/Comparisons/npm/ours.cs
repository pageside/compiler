// What compare.mjs compares. It writes a line with JSON for each file or app when it is done.
//
//   files <folder>        Compiles and minifies all files there, one by one.
//   apps <folder> <to>    Bundles the apps there in four ways and renders them in the engine.
#:project ../../../src/Pageside.Compiler/Pageside.Compiler.csproj
#:project ../../../src/Pageside.Engine/Pageside.Engine.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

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
            // As Pageside does for the server.
            var bundle = await Bundler.BundleAsync(new()
            {
                Entries = new Dictionary<string, string> { [name] = way.App },
                Root = Path.GetFullPath(Path.Combine(apps, "..")),
                Conditions = ["worker", "module", way.Mode],
                MainFields = ["module", "main"],
                Constants = new Dictionary<string, string> { ["process.env.NODE_ENV"] = way.Mode },
                Fallbacks = new[] { "stream", "tty", "util" }.ToDictionary(n => n, _ => "./missing.cjs"),
                IsScript = true,
                IsMinified = way.IsMinified,
            });
            await File.WriteAllTextAsync(file, bundle.Files[0].Code, CancellationToken.None);
            using var engine = new JsEngine();
            engine.Execute(host);
            engine.Execute(Script.Load(Script.Compile(bundle.Files[0].Code, Path.GetFileName(file), hasGlobals: false)));
            html = engine.Execute("html") as string;
        }
        catch (Exception e)
        {
            error = e is JsException js ? js.Details : e.ToString();
        }

        Write(new { app = name, mode = way.Mode, isMinified = way.IsMinified, file, html, error });
    });
}

void Write(object line) => output.WriteLine(JsonSerializer.Serialize(line));
