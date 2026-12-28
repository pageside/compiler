using System.Diagnostics;
using Pageside.Compiler;

switch (args)
{
    // Writes each file as JavaScript, in the same folders.
    case ["compile", var from, var to, .. var more]:
        var files = File.Exists(from) ? [from] : Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".ts" or ".tsx" or ".mts" or ".js" or ".jsx" or ".mjs" or ".cjs" && !f.EndsWith(".d.ts", StringComparison.Ordinal) && !f.EndsWith(".d.mts", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        var options = more is ["--jsx-import-source", var source] ? new CompileOptions { JsxImportSource = source } : new();
        var root = File.Exists(from) ? Path.GetDirectoryName(from)! : from;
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

    default:
        Console.WriteLine("pageside-compiler compile <file or folder> <folder>");
        return 1;
}
