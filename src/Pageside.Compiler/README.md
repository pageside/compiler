# Pageside.Compiler

A compiler and a bundler for the web, written in C#. It turns TypeScript, TSX and JSX into ES modules, and puts modules, npm packages, CSS
and images together into small files for the browser or the server. There is no Node and no other program in it.

> **Experimental.** All versions are previews, and things can change from one to the next.

```csharp
using Pageside.Compiler;

var module = Compiler.Compile(source, "Index.tsx");
// module.Code, module.Map

var bundle = await Bundler.BundleAsync(new()
{
    Entries = new Dictionary<string, string> { ["main"] = "/app/Pages/main.tsx" },
    IsMinified = true
});
// bundle.Files, bundle.Styles, bundle.Assets
```

What it can do is in the [repository](https://github.com/pageside/compiler), and so is
[what isn't supported](https://github.com/pageside/compiler#what-isnt-supported).
