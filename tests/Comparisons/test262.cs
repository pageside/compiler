// Runs Test262, the standard's own tests of JavaScript, in the engine. test262.txt has those that are known not to pass, and it is an error
// if any other doesn't. Git gets the tests the first time.
//
//   dotnet run --no-cache -c Release tests/Comparisons/test262.cs
//   dotnet run --no-cache -c Release tests/Comparisons/test262.cs -- built-ins/Array      Only those with this in their names. Tells why they don't pass.
//   dotnet run --no-cache -c Release tests/Comparisons/test262.cs -- --update             Writes test262.txt again.
//
// Without --no-cache, .NET doesn't see that the engine has changed.
#:project ../../src/Pageside.Engine/Pageside.Engine.csproj
#:property PublishAot=false

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Pageside.Compiler;
using Pageside.Engine;

// Of https://github.com/tc39/test262. Run with --update when it is another one.
const string Commit = "3bdf15a6e251c469fea90cc613486b84272785a7";

if (args is ["--run", var from])
{
    while (Console.ReadLine() is { } path)
    {
        Console.WriteLine(Runner.Run(from, Test.Read(from, path)));
    }

    return 0;
}

var here = FolderOf();
var root = Path.Combine(here, "..", "..", "artifacts", "test262");
var knownPath = Path.Combine(here, "test262.txt");
if (!Git("rev-parse", "HEAD").Trim().Equals(Commit, StringComparison.Ordinal))
{
    Console.WriteLine("Getting the tests.");
    Directory.CreateDirectory(root);
    Git("init", "--quiet");
    Git("fetch", "--quiet", "--depth", "1", "https://github.com/tc39/test262", Commit);
    // Some of the tests are about how lines end.
    Git("-c", "core.autocrlf=false", "checkout", "--quiet", "--force", Commit);
}

var isUpdate = args.Contains("--update");
var part = args.FirstOrDefault(a => a != "--update");
var clock = Stopwatch.StartNew();
var tests = new[] { "language", "built-ins", "annexB", "intl402" }
    .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, "test", d), "*.js", SearchOption.AllDirectories))
    .Select(f => Path.GetRelativePath(Path.Combine(root, "test"), f).Replace('\\', '/'))
    .Where(f => !f.Contains("_FIXTURE", StringComparison.Ordinal) && (part is null || f.Contains(part, StringComparison.Ordinal)))
    .Order(StringComparer.Ordinal).ToList().AsParallel().AsOrdered().Select(f => Test.Read(root, f)).ToList();
var toRun = tests.Where(t => t.Missing is null).ToList();
if (toRun.Count == 0)
{
    Console.WriteLine($"There are no tests to run{(part is null ? "" : $" with {part} in their names")}.");
    return 1;
}

// Other processes run them, a few hundred each. So a test that ends its process doesn't end the others, and the memory for all the code is given back.
var faults = new ConcurrentDictionary<string, string>();
var batches = new ConcurrentQueue<Test[]>(toRun.Chunk(400));
await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount).Select(_ => Task.Run(async () =>
{
    while (batches.TryDequeue(out var batch))
    {
        await RunAsync(batch);
    }
})));

string[] goals = ["The language", "Modules, which are only read", "Old parts of it", "What is built in", "Regular expressions", "`Intl`"];
Console.WriteLine("| Tests | Pass | Of | Left out |");
Console.WriteLine("| --- | --- | --- | --- |");
foreach (var group in tests.GroupBy(t => t.Group).OrderBy(g => Array.IndexOf(goals, g.Key)))
{
    var ran = group.Where(t => t.Missing is null).ToList();
    Console.WriteLine($"| {group.Key} | {ran.Count(t => !faults.ContainsKey(t.Path)):N0} | {ran.Count:N0} | {group.Count() - ran.Count:N0} |");
}

Console.WriteLine($"It took {clock.Elapsed.TotalSeconds:0} seconds.");

if (isUpdate && part is null)
{
    File.WriteAllLines(knownPath, [.. File.ReadLines(knownPath).TakeWhile(l => l.StartsWith('#')), .. faults.Keys.Order(StringComparer.Ordinal)]);
    return 0;
}

var known = File.ReadLines(knownPath).Where(l => !l.StartsWith('#')).ToHashSet();
var worse = toRun.Where(t => faults.ContainsKey(t.Path) && !known.Contains(t.Path)).ToList();
var better = toRun.Where(t => !faults.ContainsKey(t.Path) && known.Contains(t.Path)).ToList();
if (part is not null)
{
    Tell("These don't pass, as is known:", toRun.Where(t => faults.ContainsKey(t.Path) && known.Contains(t.Path)));
}

Tell("These pass now. Run with --update to have them pass from now on too:", better);
Tell("These should pass, but don't:", worse);
return worse.Count > 0 ? 1 : 0;

void Tell(string about, IEnumerable<Test> which)
{
    var list = which.ToList();
    if (list.Count > 0)
    {
        Console.WriteLine($"\n{about}\n{string.Join('\n', list.Take(200).Select(t => faults.TryGetValue(t.Path, out var fault) ? $"  {t.Path}\n    {fault}" : $"  {t.Path}"))}");
        Console.WriteLine(list.Count > 200 ? $"  and {list.Count - 200} more" : "");
    }
}

async Task RunAsync(ReadOnlyMemory<Test> left)
{
    while (left.Length > 0)
    {
        using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--run", root])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        var isRunning = true;
        while (isRunning && left.Length > 0)
        {
            var test = left.Span[0];
            left = left[1..];
            string? fault = null;
            try
            {
                await process.StandardInput.WriteLineAsync(test.Path);
                await process.StandardInput.FlushAsync();
                // Longer than the test has in the process.
                fault = await process.StandardOutput.ReadLineAsync().WaitAsync(Runner.Limit * 3);
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                // It has ended, or doesn't answer.
            }

            // The few that take too long have used so much memory that others could fail after them.
            if (fault is null || fault.Contains(nameof(TimeoutException), StringComparison.Ordinal))
            {
                isRunning = false;
                process.Kill(entireProcessTree: true);
                fault ??= Runner.OnOneLine($"The process ended. {await errors}");
            }

            if (fault != "")
            {
                faults[test.Path] = fault;
            }
        }

        process.StandardInput.Close();
    }
}

string Git(params string[] arguments)
{
    if (!Directory.Exists(root))
    {
        return "";
    }

    // Without --git-dir, it would be the repo around the folder when the folder is empty.
    using var process = Process.Start(new ProcessStartInfo("git", ["--git-dir", Path.Combine(root, ".git"), "--work-tree", root, .. arguments]) { RedirectStandardOutput = true, WorkingDirectory = root })!;
    var text = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode == 0 || arguments[0] == "rev-parse" ? text : throw new InvalidOperationException($"git {string.Join(' ', arguments)} didn't work.");
}

static string FolderOf([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

/// <summary>A test, and what is said about it first in its file.</summary>
/// <param name="Path">Where it is, in the folder with all tests.</param>
/// <param name="Source">The code.</param>
/// <param name="Flags">How it is to be run.</param>
/// <param name="Includes">The files from the folder harness that it needs.</param>
/// <param name="Features">What it is about.</param>
/// <param name="Phase">When there should be an error, if there should.</param>
/// <param name="Type">What kind of error that is.</param>
internal sealed record Test(string Path, string Source, HashSet<string> Flags, List<string> Includes, HashSet<string> Features, string Phase, string Type)
{
    /// <summary>What the engine doesn't have at all. What it only has a part of is in test262.txt instead.</summary>
    private static readonly HashSet<string> s_missing =
    [
        // These are in the standard.
        "tail-call-optimization",
        // These are on their way into it.
        "ShadowRealm", "decorators", "source-phase-imports", "source-phase-imports-module-source", "import-defer", "export-defer", "import-text", "import-bytes", "immutable-arraybuffer",
        "await-dictionary", "joint-iteration", "iterator-chunking", "iterator-includes", "Iterator.prototype.join", "error-stack-accessor", "regexp-buffer-boundaries", "legacy-regexp",
        // These need something from a browser, or that the memory is cleaned up when a script says so.
        "IsHTMLDDA", "host-gc-required",
    ];

    // Nothing else runs at the same time as a script here, so there is nobody to wait for.
    private bool NeedsThreads => Includes.Contains("atomicsHelper.js") || Flags.Contains("CanBlockIsTrue") || Source.Contains("$262.agent", StringComparison.Ordinal);

    public string? Missing => Features.FirstOrDefault(s_missing.Contains) ?? (NeedsThreads ? "threads" : null);

    public string Group => Path.Split('/') switch
    {
        _ when Flags.Contains("module") => "Modules, which are only read",
        ["built-ins", "RegExp", ..] => "Regular expressions",
        ["built-ins", ..] => "What is built in",
        ["annexB", ..] => "Old parts of it",
        ["intl402", ..] => "`Intl`",
        _ => "The language",
    };

    public static Test Read(string root, string path)
    {
        var source = File.ReadAllText(System.IO.Path.Combine(root, "test", path));
        // It is in YAML, but always written in one of a few ways.
        var about = Regex.Match(source, @"/\*---(.*?)---\*/", RegexOptions.Singleline).Groups[1].Value.ReplaceLineEndings("\n");
        return new(path, source, [.. List("flags")], [.. List("includes")], [.. List("features")], Expected("phase"), Expected("type"));

        IEnumerable<string> List(string name)
        {
            var found = Regex.Match(about, $@"^{name}:[ ]*(?:\[([^\]]*)\]|((?:\n[ ]*-[ ]*[^\n]+)+))", RegexOptions.Multiline);
            return found.Groups[1].Value.Split(',').Concat(found.Groups[2].Value.Split('\n').Select(l => l.Trim().TrimStart('-'))).Select(l => l.Trim()).Where(l => l != "");
        }

        string Expected(string name) => Regex.Match(about, $@"^negative:(?:\n[ ]+[^\n]+)*?\n[ ]+{name}:[ ]*(\w+)", RegexOptions.Multiline).Groups[1].Value;
    }
}

/// <summary>Runs one test at a time.</summary>
internal static class Runner
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private const string Host = """
        var $262 = {
            global: globalThis,
            createRealm: __createRealm,
            evalScript(code) {
                var error = __evalScript(String(code));
                if (error !== undefined) throw new SyntaxError(error);
                return __result;
            },
            detachArrayBuffer(buffer) { ArrayBuffer.prototype.transfer.call(buffer); },
            gc() { throw new Error("The engine can't do this."); },
        };
        """;

    private static readonly Dictionary<string, Script> s_harness = [];

    /// <summary>Gives what is wrong, or an empty text.</summary>
    public static string Run(string root, Test test)
    {
        if (test.Flags.Contains("module"))
        {
            return Read(test);
        }

        var fault = test.Flags.Contains("onlyStrict") ? "" : Run(root, test, test.Source);
        return fault != "" || test.Flags.Contains("noStrict") || test.Flags.Contains("raw") ? fault
            : Run(root, test, $"\"use strict\";\n{test.Source}") is { Length: > 0 } strict ? $"With \"use strict\": {strict}" : "";
    }

    /// <summary>The engine has no modules. But the compiler has the same parser, and finds the same errors in them.</summary>
    private static string Read(Test test)
    {
        try
        {
            Compiler.Compile(test.Source, "test.mjs");
            return test.Phase == "parse" ? "There should be an error in the code." : "";
        }
        catch (SyntaxException e) when (test.Phase == "parse")
        {
            return OnOneLine(e.Message) is "" ? "The error has no message." : "";
        }
        catch (Exception e)
        {
            return OnOneLine(e.ToString());
        }
    }

    private static string Run(string root, Test test, string source)
    {
        var engine = new JsEngine();
        using var timer = new Timer(_ => engine.Interrupt(), null, Limit, Timeout.InfiniteTimeSpan);
        var printed = new List<string>();
        var phase = "";
        try
        {
            AddHost(engine, printed);
            var folder = Path.GetDirectoryName(Path.Combine(root, "test", test.Path))!;
            engine.Import = (name, type) => Module(engine, Path.GetFullPath(Path.Combine(folder, name)), type);
            if (!test.Flags.Contains("raw"))
            {
                foreach (var file in (IEnumerable<string>)["assert.js", "sta.js", "doneprintHandle.js", .. test.Includes])
                {
                    engine.Execute(Harness(file, () => File.ReadAllText(Path.Combine(root, "harness", file))));
                }
            }

            phase = "parse";
            var script = Script.Load(Script.Compile(source));
            phase = "runtime";
            engine.Execute(script);
            // The engine only looks at the time when something runs in it.
            while (printed.Count == 0 && test.Flags.Contains("async") && test.Features.Contains("Atomics.waitAsync"))
            {
                Thread.Sleep(1);
                engine.Execute("0");
            }
        }
        catch (SyntaxException e) when (phase == "parse" && phase == test.Phase && !e.Message.StartsWith("The engine doesn't support", StringComparison.Ordinal))
        {
            return "";
        }
        catch (JsException e) when (phase == test.Phase && e.Value is JsObject error && error.Get("constructor") is JsObject type && Equals(type.Get("name"), test.Type))
        {
            return "";
        }
        catch (Exception e)
        {
            return OnOneLine(e is JsException ? e.Message : e.ToString());
        }

        return test.Phase != "" ? $"There should be a {test.Type}."
            : !test.Flags.Contains("async") || printed is ["Test262:AsyncTestComplete"] ? ""
            : OnOneLine(printed.Count == 0 ? "It never said that it was done." : string.Join(' ', printed));
    }

    /// <summary>The engine has no modules, so the bundler makes a script of each. It runs when a test imports it.</summary>
    private static object? Module(JsEngine engine, string path, string? type)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        if (type == "json")
        {
            engine.SetFunction("__text", 0, _ => File.ReadAllText(path));
            return engine.Execute("({ default: JSON.parse(__text()) })");
        }

        var folder = Directory.CreateTempSubdirectory("test262-").FullName;
        try
        {
            var main = Path.Combine(folder, "main.mjs");
            File.WriteAllText(main, $"import * as module from '{Path.GetRelativePath(folder, path).Replace('\\', '/')}'; globalThis.__module = module;");
            engine.Execute(Bundler.BundleAsync(new() { Entries = new Dictionary<string, string> { ["main"] = main }, IsScript = true }).GetAwaiter().GetResult().Files[0].Code);
            return engine.Realm.Global.Get("__module");
        }
        catch (BundleException e)
        {
            throw new SyntaxException(e.Message, "", 0);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void AddHost(JsEngine engine, List<string> printed)
    {
        engine.SetFunction("print", 1, a =>
        {
            printed.Add(Runtime.ToStr(a[0]));
            return null;
        });
        engine.SetFunction("__createRealm", 0, _ =>
        {
            var other = new JsEngine();
            AddHost(other, printed);
            return other.Realm.Global.Get("$262");
        });
        engine.SetFunction("__evalScript", 1, a =>
        {
            try
            {
                engine.Realm.Global.Define("__result", engine.Execute((string)a[0]!), P.Hidden);
                return null;
            }
            catch (SyntaxException e)
            {
                return e.Message;
            }
        });
        engine.Execute(Harness("", () => Host));
    }

    /// <summary>Scripts don't see what others have outermost with let, const or class. So the tests couldn't use it, if it wasn't made to var here.</summary>
    private static Script Harness(string name, Func<string> read) => s_harness.TryGetValue(name, out var script) ? script : s_harness[name] = Script.Load(Script.Compile(
        Regex.Replace(Regex.Replace(read(), "^(?:const|let) ", "var ", RegexOptions.Multiline), @"^class (\w+)", "var $1 = class $1", RegexOptions.Multiline)));

    public static string OnOneLine(string text) => Regex.Replace(text, @"\s+", " ") is var line && line.Length > 300 ? line[..300] : line;
}
