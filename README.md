# Pageside.Compiler

A compiler and a bundler for the web, written in C#. It turns TypeScript, TSX and JSX into ES modules, and puts modules and npm
packages together into files for the browser or the server. There is no Node, no JavaScript engine and no other program in it.

> **This is an experiment.** It is here to find out if [Pageside](https://github.com/pageside/pageside) can build its pages without
> esbuild, Babel and ClearScript. Pageside doesn't use it yet, and there is no package on NuGet.

## Try it

You need the .NET 10 SDK.

```sh
# One ES module for each file, with a source map
dotnet run --project src/Pageside.Compiler.Tool -- compile Pages out

# One file for each entry, and files for what they share
dotnet run --project src/Pageside.Compiler.Tool -- bundle main=Pages/main.tsx out
```

From C#:

```csharp
var module = Compiler.Compile(source, "Index.tsx");
// module.Code, module.Map

var bundle = await Bundler.BundleAsync(new()
{
    Entries = new Dictionary<string, string> { ["main"] = "/app/Pages/main.tsx" }
});
// bundle.Files
```

## How it works

1. **The parser** reads the source once and makes a tree. It skips the types and only remembers where they were.
2. **The compiler** doesn't print the tree. It cuts and adds in the source text, so everything else stays as you wrote it, and the source map
   follows from what was copied.
3. **The bundler** finds the files that are imported, in the same way as Node does. It leaves out statements that nobody uses, gives names
   that clash new ones, and puts the modules in one scope. CommonJS modules become functions that run when they are needed.

Types are not checked. That is still a job for TypeScript.

## What is missing

- The JSX transform for SolidJS. JSX becomes calls to `jsx` from React, Preact or another library that works in the same way.
- Fast refresh.
- Minifying.
- CSS, images and other files that aren't scripts.
- `import()` as a file of its own. It works, but what it imports ends up in the same file.
- Namespaces with code in them, decorators, `accessor` and `export =`. They give an error that tells where they are.
