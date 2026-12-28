# Pageside.Compiler

A compiler and a bundler for the web, written in C#. It turns TypeScript, TSX and JSX into ES modules, and puts modules and npm
packages together into files for the browser or the server. There is no Node and no other program in it.

> **This is an experiment.** It is here to find out if [Pageside](https://github.com/pageside/pageside) can build and render its pages
> without esbuild, Babel and ClearScript. Pageside doesn't use it yet, and there is no package on NuGet.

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

### Fast refresh

With `RefreshSource`, React can replace the components in a file while the page is open, and keep what is in their state. It takes the place
of `react-refresh/babel`. The module that you name tells React about the components:

```ts
import * as runtime from 'react-refresh/runtime' // This has to run before React
runtime.injectIntoGlobalHook(window)
export const register = runtime.register
export const sign = runtime.createSignatureFunctionForTransform
```

Import the new version of the file, call `runtime.performReactRefresh()`, and the page is up to date. How the new version gets to the browser
is up to you.

### What is in a file

`Contents.Of(source, "Index.tsx")` gives the names that a file exports, what it uses from other modules, and its event handlers. Tools can use
it to find out what only works in the browser, without running the file.

## How it works

1. **The parser** reads the source once and makes a tree. It skips the types and only remembers where they were.
2. **The compiler** doesn't print the tree. It cuts and adds in the source text, so everything else stays as you wrote it, and the source map
   follows from what was copied.
3. **The bundler** finds the files that are imported, in the same way as Node does. It leaves out statements that nobody uses, gives names
   that clash new ones, and puts the modules in one scope. CommonJS modules become functions that run when they are needed.

Types are not checked. That is still a job for TypeScript.

## The engine

`Pageside.Engine` is a second experiment: it runs JavaScript in .NET, to render React on the server without ClearScript. It uses the
compiler's parser, and turns each function into a .NET method. .NET then makes machine code of it, as it does with C#.

```csharp
byte[] assembly = Script.Compile(File.ReadAllText("server.js")); // Can be done when the app is built
var script = Script.Load(assembly);                              // Once

var engine = new JsEngine();                                     // One for each page that renders at the same time
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

All pages in Pageside's samples for React and SolidJS give the same HTML as in V8. How long it takes to render one, in milliseconds:

| React | V8 | Pageside.Engine | Jint 4.19 |
| --- | --- | --- | --- |
| Orders, 4 rows | 0.10 | 0.3 | 2.7 |
| Orders, 200 rows | 2.6 | 8.5 | 74 |
| Home, 200 rows with an island | 0.9 | 3.5 | 15 |

It is not a whole JavaScript engine. These are missing, and give an error when they are used: `async` functions, generators, `with`, `eval`,
and `return` or `break` out of `finally`. `Intl` isn't there. Arrays have no holes, and using a `let` too early gives `undefined` instead
of an error.

## What is missing

- The JSX transform for SolidJS. JSX becomes calls to `jsx` from React, Preact or another library that works in the same way.
- Minifying.
- CSS, images and other files that aren't scripts.
- `import()` as a file of its own. It works, but what it imports ends up in the same file.
- Namespaces with code in them, decorators, `accessor` and `export =`. They give an error that tells where they are.
