using System.Diagnostics;
using Pageside.Compiler;

switch (args)
{
    // Writes each file as JavaScript, in the same folders.
    case ["compile", var from, var to, .. var more]:
        var files = File.Exists(from) ? [from] : Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".ts" or ".tsx" or ".mts" or ".js" or ".jsx" or ".mjs" or ".cjs" && !f.EndsWith(".d.ts", StringComparison.Ordinal) && !f.EndsWith(".d.mts", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        var options = new CompileOptions();
        for (var n = 0; n < more.Length - 1; n += 2)
        {
            options = more[n] switch
            {
                "--jsx-import-source" => options with { JsxImportSource = more[n + 1] },
                "--refresh-source" => options with { RefreshSource = more[n + 1] },
                _ => options,
            };
        }

        var root = File.Exists(from) ? Path.GetDirectoryName(Path.GetFullPath(from))! : from;
        var (failed, characters) = (0, 0L);
        var clock = new Stopwatch();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            try
            {
                clock.Start();
                var result = Compiler.Compile(text, file, options);
                clock.Stop();
                characters += text.Length;
                var path = Path.Combine(to, Path.GetRelativePath(root, file));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".js", result.Code);
                File.WriteAllText(path + ".js.map", result.Map);
            }
            catch (SyntaxException e)
            {
                clock.Stop();
                failed++;
                Console.WriteLine($"{file}({e.Line},{e.Column}): error : {e.Message}");
            }
        }

        Console.WriteLine($"{files.Count - failed} of {files.Count} files, {characters / 1e6:0.0} MB in {clock.ElapsedMilliseconds} ms.");
        return failed > 0 ? 1 : 0;

    // Puts what each file needs together: bundle [--script] [--development] [--minify] [--conditions a,b] [--main-fields a,b] [--jsx-import-source x] [--refresh-source x] [--public-path x] [--root x] name=file ... folder
    case ["bundle", .. var rest]:
        var entries = new Dictionary<string, string>();
        var bundle = new BundleOptions { Entries = entries };
        for (var i = 0; i < rest.Length - 1; i++)
        {
            switch (rest[i])
            {
                case "--development":
                    bundle = bundle with
                    {
                        Conditions = ["module", "browser", "development"],
                        Constants = new Dictionary<string, string> { ["process.env.NODE_ENV"] = "development" },
                    };
                    break;
                case "--minify": bundle = bundle with { IsMinified = true }; break;
                case "--script": bundle = bundle with { IsScript = true }; break;
                case "--conditions": bundle = bundle with { Conditions = rest[++i].Split(',') }; break;
                case "--main-fields": bundle = bundle with { MainFields = rest[++i].Split(',') }; break;
                case "--jsx-import-source": bundle = bundle with { JsxImportSource = rest[++i] }; break;
                case "--refresh-source": bundle = bundle with { RefreshSource = rest[++i] }; break;
                case "--public-path": bundle = bundle with { PublicPath = rest[++i] }; break;
                case "--root": bundle = bundle with { Root = rest[++i] }; break;
                case var entry: entries[entry.Split('=')[0]] = entry.Split('=')[1]; break;
            }
        }

        try
        {
            for (var run = 0; run < (Environment.GetEnvironmentVariable("RUNS") is { } runs ? int.Parse(runs) : 1); run++)
            {
                clock = Stopwatch.StartNew();
                var made = await Bundler.BundleAsync(bundle);
                clock.Stop();
                Directory.CreateDirectory(rest[^1]);
                foreach (var file in made.Files.Concat(made.Styles))
                {
                    var path = Path.Combine(rest[^1], file.Name);
                    File.WriteAllText(path, file.Map is null ? file.Code : file.Name.EndsWith(".css", StringComparison.Ordinal) ? $"{file.Code}/*# sourceMappingURL={file.Name}.map */\n" : $"{file.Code}//# sourceMappingURL={file.Name}.map\n");
                    if (file.Map is not null)
                    {
                        File.WriteAllText($"{path}.map", file.Map);
                    }
                }

                foreach (var asset in made.Assets)
                {
                    File.Copy(asset.Path, Path.Combine(rest[^1], asset.Name), overwrite: true);
                }

                Console.WriteLine($"{string.Join(", ", made.Files.Concat(made.Styles).Select(f => $"{f.Name} {f.Code.Length / 1000.0:0.0} kB"))} in {clock.ElapsedMilliseconds} ms.");
            }

            return 0;
        }
        catch (BundleException e)
        {
            Console.WriteLine(e.Message);
            return 1;
        }

    default:
        Console.WriteLine("pageside-compiler compile <file or folder> <folder>");
        return 1;
}
