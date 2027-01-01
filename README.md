# Pageside.Compiler

A compiler and a bundler for the web, written in C#. It turns TypeScript, TSX and JSX into ES modules, and puts modules, npm packages, CSS
and images together into small files for the browser or the server. There is no Node and no other program in it.

It is made for [Pageside](https://github.com/pageside/pageside), but nothing in it needs Pageside.
Read [what isn't supported](#what-isnt-supported) before you choose it for something.

Things can still change from one version to the next, until version 1.0. The [releases](https://github.com/pageside/compiler/releases) say what
is different.

## Try it

You need the .NET 10 SDK.

```sh
# One ES module for each file, with a source map
dotnet run --project src/Pageside.Compiler.Tool -- compile Pages out

# One file for each entry, and files for what they share
dotnet run --project src/Pageside.Compiler.Tool -- bundle main=Pages/main.tsx out

# The same, as small as possible
dotnet run --project src/Pageside.Compiler.Tool -- bundle --minify main=Pages/main.tsx out
```

From C#:

```csharp
var module = Compiler.Compile(source, "Index.tsx");
// module.Code, module.Map

var bundle = await Bundler.BundleAsync(new()
{
    Entries = new Dictionary<string, string> { ["main"] = "/app/Pages/main.tsx" },
    IsMinified = true
});
// bundle.Files, bundle.Styles, bundle.Assets, bundle.Modules
```

### Files

The names end with a hash of what is in the file and in the files that it uses, so browsers can keep them forever.

| Import | What you get |
| --- | --- |
| `import { Chart } from './Chart'` | The module. What several entries use is in files that they share. |
| `await import('./Chart')` | A file of its own, that is loaded when this runs. For the server it is in the same file, but it runs first when somebody asks for it. If something goes wrong in it, the rest still works. |
| `import './Index.css'` | CSS for the entry. `@import` and `url()` are followed. |
| `import styles from './Index.module.css'` | CSS with classes that only this file has: `styles.title`. `composes`, `:global` and `:local` work. |
| `import logo from './logo.svg'` | The address of the file. It is the same for other images, fonts, sound and video. |
| `import text from './text.txt'` | What is in the file, as a string. |

An address that begins with `/`, such as `url(/logo.svg)`, is left as it is.

### Names for packages and folders

`paths`, `baseUrl` and `jsxImportSource` in the `tsconfig.json` of the app are used, also when they come from a file that it extends.
`Aliases` gives packages other names, in the app and in other packages. This is how packages for React run on Preact:

```csharp
Aliases = new Dictionary<string, string> { ["react"] = "preact/compat", ["react-dom"] = "preact/compat" }
```

`react/jsx-runtime` is then `preact/compat/jsx-runtime`. A name that ends with `$` is only for that import: `react$` leaves `react/jsx-runtime`
as it is.

### Packages for Node

Many packages import parts of Node, such as `events` and `fs`, also when they can do without them. You can say what they get instead:

```csharp
Fallbacks = new Dictionary<string, string> { ["events"] = "./node/events.js" },
Stubs = new Dictionary<string, string> { ["fs"] = "./node/missing.js" }
```

- `Fallbacks` are for what works. A package that is installed with the same name comes first.
- `Stubs` are for what can be imported but not used. When a package needs one of them and also has files for browsers, those files are chosen
  instead, even if the bundle is for the server.
- The app's own files don't get any of them, so there it is an error to import `fs`.

### Building again

With a `Cache`, the next bundle only reads the files that have been written to since the last one. It is what makes it fast to save a file
while a page is open. The same cache can be used for several bundles at the same time, such as one for the browser and one for the server.

```csharp
var cache = new BundleCache();
var options = new BundleOptions { Entries = entries, Cache = cache };
var first = await Bundler.BundleAsync(options);
var second = await Bundler.BundleAsync(options);
```

Make a new cache when packages have been installed. Where imports in packages lead is only looked for once.

Most of the work is with what comes from npm, and that seldom changes. `HasPackagesApart` puts it in a file of its own, which comes first in
`bundle.Files`. The next bundle has the same one, until the app uses something else from the packages. So this is for development:

- A script only has what the app uses. It gets the packages from `globalThis.__packages`, so run the two in the same place.
- In ES modules, all that a module exports stays there when the app imports something from it. The file then has the same name when the app
  uses more of it, and a page that is open doesn't have to load the packages again.

Set `HasOnlyStyles` when you only need the CSS, such as for a page without JavaScript. Then no JavaScript is written.

`bundle.Modules` has all files that were read, and what each of them imports, so you know which folders to watch. `Load` can put other code in
place of what is in a file.

### Errors

A `BundleException` has all errors that were found, not only the first. Each has the file, the line, the column and the text of the line. As text
they look like `/app/Pages/Index.tsx(2,8): error : './missing' can't be found.`, which MSBuild and editors understand. It is an error too when
a module doesn't export what somebody imports from it.

What would only be noticed later is also an error:

- `new URL('./file', import.meta.url)` and ``import(`./${name}`)`` in the app's own files. The bundle doesn't have those files, so the browser
  wouldn't find them. In packages they are left as they are.
- `await` outside of all functions, when everything is put in one script. It works in modules for the browser.
- `@tailwind`, `@theme` and `@apply`. [Tailwind](https://tailwindcss.com) has to make CSS of the file first, and `Load` can hand it over.
- An import in a package that leads to a file outside of `node_modules`, such as `../../appsettings.json`. Otherwise a package could put the
  app's own files in what the browser gets. A package that is a link to another folder counts as one of the app's own.
- `url()` with something else than an image, a font, sound, video or such, in the app's own CSS. In packages it is left as it is.

### Browsers

The JavaScript isn't made older than you write it, except for TypeScript and JSX. CSS is written for browsers from the spring of 2023 (Chrome 111,
Firefox 114 and Safari 16.4): rules inside other rules are moved out, and `-webkit-` is added where it is needed.

### Minifying

`Minifier.Minify(code)` and `Minifier.MinifyCss(code)` work without a bundle too. Comments with `@license`, `@preserve` or `/*!` are kept, last in
the file. The size compared with esbuild 0.28, in kB:

| | esbuild | Pageside.Compiler |
| --- | --- | --- |
| react-dom/client | 223.0 | 222.8 |
| lodash | 74.1 | 73.5 |
| Material UI | 622.5 | 621.5 |
| antd | 1,725.9 | 1,730.1 |
| 46 packages for React together | 8,343 | 8,256 |
| 1,941 CSS files from npm | 15,557 | 15,464 |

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

`Compiler.AddRefresh` only does this, and leaves TypeScript and JSX for another tool.

### What is in a file

`Contents.Of(source, "Index.tsx")` gives the names that a file exports, what it uses from other modules, and its event handlers. Tools can use
it to find out what only works in the browser, without running the file.

## How it works

![Each file is found, parsed, checked and translated. Then the files are put together and made smaller. The engine runs the script for the server in Node.](docs/how-it-works.drawio.svg)

1. **The parser** reads the source once and makes a tree. It skips the types and only remembers where they were.
2. **The compiler** doesn't print the tree. It cuts and adds in the source text, so everything else stays as you wrote it, and the source map
   follows from what was copied.
3. **The bundler** finds the files that are imported, in the same way as Node does. It leaves out statements that nobody uses, gives names
   that clash new ones, and puts the modules in one scope. CommonJS modules become functions that run when they are needed.
4. **The minifier** parses the result again, writes expressions and statements in shorter ways, gives variables short names, and prints the tree.

Between the first two steps, `Checker` finds the errors that JavaScript has to find before the code runs, such as a name that is declared
twice, `await` in a function that isn't async, or a `#name` that no class has. It finds what
[Test262](https://github.com/tc39/test262) says that it should, and nothing in the 60,000 files from npm that it was tried on.
It takes a sixth of the time that it takes to parse.

Types are not checked. That is still a job for TypeScript.

The picture can be changed. Open `docs/how-it-works.drawio.svg` in VS Code with the extension
[Draw.io Integration](https://marketplace.visualstudio.com/items?itemName=hediet.vscode-drawio), or in [draw.io](https://app.diagrams.net).

## The engine

`Pageside.Engine` runs JavaScript in .NET, to render React on the server. It is a thin layer on [Node](https://nodejs.org), which comes as a
library in [LibNode](https://www.nuget.org/packages/Microsoft.JavaScript.LibNode) from Microsoft. Nothing else has to be installed.

```csharp
byte[] compiled = Script.Compile(File.ReadAllText("server.js")); // Can be done when the app is built
var script = Script.Load(compiled);                              // Once

using var engine = new JsEngine();                               // One for each page that renders at the same time
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

Scripts only have the JavaScript language, until they get a folder. Then they have all of Node, and the packages that are there. They can also do
everything that the app is allowed to, such as reading its files. `InvokeAsync` waits for a promise without holding a thread:

```csharp
using var engine = new JsEngine(folder: "/app");
engine.Execute("globalThis.read = file => require('node:fs/promises').readFile(file, 'utf8')");
var text = await engine.InvokeAsync("read", "/app/data.txt");
```

There are three parts:

- `LibNode.cs` has the 36 functions in C that are used of Node, a line for each. They are for starting Node, for calling a function, and for each kind
  of value. So there don't have to be more of them when scripts get to do more.
- `host.js` runs in Node, and does what C# asks for by name, such as `execute` and `invoke`. New things go here.
- `NodeThread.cs` has the thread that each engine lives on, and turns values from .NET to JavaScript and back.

What `Script.Compile` gives has the script, and what V8, the engine in Node, has made of it. V8 can only use the latter on the same kind of system.
Otherwise it compiles the script again, so an app that is built on Windows still runs on Linux, but starts slower.

On Linux with 4 processors, a page with Material UI and 75,000 characters takes 4.5 ms. Four engines render about 700 such pages a second together.
They use 170 MB when they have started, and 350 MB when they have worked for a while. It takes 40 ms to start an engine.

Node is native code, so there is a file for each system. An app that is published for one system, as with `dotnet publish -r linux-x64`, only
gets that file. Otherwise it gets all of them, 840 MB.

| | The file |
| --- | --- |
| Windows, x64 and Arm64 | 117 and 109 MB |
| macOS 13.5 or newer, x64 and Arm64 | 138 and 135 MB |
| Linux with glibc 2.35 or newer, x64 and Arm64 | 172 and 170 MB |

There is none for Alpine and other systems with musl.

With `Script.Compile(source, hasGlobals: false)`, the variables of a script aren't put on the global object.

Errors tell which functions were running: `Script.Compile(source, "server.js")` gives `at Index (server.js:120:15)` in `stack`, and in
`Details` of the `JsException`.

`engine.Interrupt()` stops a script that takes too long, from another thread. `Execute` or `Invoke` then throws a `TimeoutException`, and the
engine can't be used again. It also works when the time goes to a regular expression. But V8 doesn't stop in the middle of a few of its own
functions, such as `new Array(2 ** 32 - 1).fill(0)`, or `normalize` with a million accents after each other.

`new JsEngine(maxMemory: 200 << 20)` sets how many bytes the scripts can use, which is 1 GB otherwise. A script that wants more gets a
`JsException`. What is in an `ArrayBuffer` isn't counted. And don't run scripts that you don't trust. A few things, such as
`'x'.repeat(5e8).split('')`, make V8 end the whole process.

Node says that the functions that start and end it can still change. Look at them first when there is a new version of LibNode. To stop a script and to
limit its memory, the engine also uses five functions in C++ from V8, which have other names on Windows. Those can change too.

How much of JavaScript there is, is measured with [Test262](https://github.com/tc39/test262), the standard's own tests:

| Tests | Pass | Of | Left out |
| --- | --- | --- | --- |
| The language | 22,152 | 22,704 | 464 |
| Modules, which the compiler reads | 692 | 701 | 131 |
| Old parts of it | 1,009 | 1,012 | 62 |
| What is built in | 21,257 | 21,357 | 741 |
| Regular expressions | 1,871 | 1,875 | 22 |
| `Intl` | 3,331 | 3,425 | 11 |

Those that are left out are about what isn't in the standard yet, or need something from a browser. Of those that don't pass, 291 are about
`import()`. In most of the others, V8 doesn't do what the standard says. All of them are in [`test262.txt`](tests/Comparisons/test262.txt).
[Tests and comparisons](#tests-and-comparisons) says how to run them.

This is missing:

- What browsers and Node have around the language, such as `console`, `setTimeout`, `fetch`, `URL`, `TextEncoder`, `crypto` and `process`, when the
  engine has no folder. `engine.SetFunction` gives scripts a function that is written in C#.
- `import` and `export` in what `Execute` runs. Make one script of the modules first, with `IsScript` in the bundler. With a folder, `import()`
  works.
- The debugger of Node.

## What isn't supported

This is how it is now, and some of it may come later. What the engine doesn't have is under [The engine](#the-engine).

### What gives an error

The error has the file, and nearly always the line.

- **TypeScript:** decorators, `accessor`, `export =`, and namespaces with code in them.
- **Other languages:** Sass, Less, Vue, Svelte, and JavaScript with types from Flow. Use their own tools first, and import what they make.
- **Other files:** those that aren't in [the table](#files), such as HTML, Markdown and YAML.
- **Imports:** from an address such as `https://…`, `import defer`, `import source`, and `import sheet from './a.css' with { type: 'css' }`.
- **Packages that aren't installed.** Everything that is imported becomes a part of the bundle. You can't leave out a package that is there
  in some other way when the code runs, which other bundlers call external.
- **Workers,** and other files that only `new URL('./file', import.meta.url)` leads to.
- **`:global { … }`** around other rules in a `.module.css`. Write `:global .title` for each of them instead.

### What is left as it is, without an error

Look for these if you come from another tool.

- **`import.meta.env` and `import.meta.glob`** from Vite, and `require.context` from webpack. They go wrong when the code runs.
  `process.env.NODE_ENV` works, and `Constants` gives values to others, such as `process.env.API_URL`.
- **What is after `?` in an import,** such as `?raw`, `?url` and `?react`. You get the same as without it, if `Load` doesn't give something else.
- **Most of `tsconfig.json`.** Only `paths`, `baseUrl`, `jsxImportSource` and `extends` are used, and not `target` or `jsx`, for example.
- **`/** @jsx h */`** first in a file. JSX always becomes calls to `jsx` from `jsx-runtime`. `/** @jsxImportSource preact */` works.
- **`@value` and `@custom-media`** in CSS. They come from PostCSS, and browsers don't know them.
- **New CSS and JavaScript** that isn't in [Browsers](#browsers). `using` isn't changed for browsers that don't have it, and neither is
  `in oklch` in gradients for Firefox before 127.

### What there isn't

- **A type check.** That is a job for TypeScript.
- **JavaScript for older browsers.** It stays as new as you write it.
- **CommonJS as the result.** You get ES modules, or one script that runs at once and exports nothing.
- **Source maps for minified files.**
- **The JSX transform for SolidJS.** JSX becomes calls to `jsx` from React, Preact or another library that works in the same way.
- **Plugins.** `Load`, `Aliases`, `Fallbacks` and `Stubs` are what you can change.
- **A server for development, or something that watches files.** `bundle.Modules` says which files to watch.

## Tests and comparisons

`dotnet test -c Release` runs the tests of this repository, in half a minute. Besides them, GitHub compares what we do with others at every pull
request. What is known to differ is in a list, and anything else is an error:

- **Test262** runs in the engine: `dotnet run --no-cache -c Release tests/Comparisons/test262.cs`. It takes 45 minutes, since each
  test has a Node of its own.
- **35,000 files from npm** are compiled and minified one by one, and compared with what [esbuild](https://esbuild.github.io) makes of them. Together
  they must not be larger than from esbuild.
- **[Pages with React and Preact](tests/Comparisons/npm/apps)** and some of the most used packages for them, such as MUI and Ant Design, have to give
  the same HTML in the engine as in Node 22, whether we bundle them or esbuild does.

The last two need Node 22. They take two minutes:

```sh
cd tests/Comparisons/npm
npm ci --ignore-scripts
node compare.mjs
```

Add a part of a name, such as `built-ins/Array` or `apps/react`, to run only those and see how they differ. When a difference is as it should be,
or when more passes than before, `--update` writes the list again. All versions are locked, and Dependabot opens a pull request each month when
there are newer packages.

## Publishing the packages

`Pageside.Compiler` and `Pageside.Engine` always have the same version. Start *Actions* > *Publish* > *Run workflow* on `main` and enter it,
such as `0.2.0-preview.1`. For a stable version, such as `0.2.0`, also check the box that says so. The workflow stops at once if the version
looks like something else or is on NuGet already, since a version can't be used again, or be taken away from there. When the packages are
on NuGet, it makes a tag and a release on GitHub, with the pull requests since the last one.

The packages are always built with the SDK in `.github/global.json`. Dependabot opens a PR when there is a newer one, and when there are
newer versions of the actions that the workflows use. The version is only locked on GitHub, so any SDK for .NET 10 works on your own computer.

NuGet trusts the workflow, so there are no keys to keep. This is set up once: add a policy under *Trusted Publishing* for the packages
`Pageside.Compiler` and `Pageside.Engine`, with the repository `pageside/compiler`, the file `publish.yml` and the environment `release`.

## Security

Have you found a vulnerability? See [SECURITY.md](SECURITY.md).
