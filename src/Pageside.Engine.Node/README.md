# A trial: Node in place of our own engine

`NodeEngine` runs scripts in V8, with a Node that is a part of the program. It uses [node-api-dotnet](https://github.com/microsoft/node-api-dotnet)
from Microsoft, and Node itself comes from NuGet, so nobody has to install it. This project isn't published. It is here to find out if it could take
the place of `Pageside.Engine`. The compiler isn't touched by that, since TSX has to become JavaScript whatever runs it.

```csharp
using var engine = new NodeEngine();               // Scripts only have the language, as in Pageside.Engine
using var engine = new NodeEngine("/app");         // Scripts have all of Node, and packages from /app/node_modules

engine.Execute(File.ReadAllText("server.js"), "server.js");
var html = engine.Invoke("render", "Orders/Index", json);
var later = await engine.InvokeAsync("renderWithData", "Orders/Index", json); // The function can wait, for fetch and such
```

With all of Node, a package from npm can do what the app can: read files and environment variables, and use the network. In `Pageside.Engine` it can't.

## Measured

On Linux with 4 processors, on 1 January 2027, with node-api-dotnet 0.9.48 and Node 26.15. They are short runs, so the numbers are about right at best.

| | Pageside.Engine | NodeEngine |
| --- | --- | --- |
| The HTML of the 11 apps in `tests/Comparisons/npm/apps` | | the same |
| A page with Material UI, 75,000 characters | 11 ms | 5.5 ms |
| The same page with 4 engines at the same time | 180–230 pages a second | 530–570 |
| Memory for those 4 engines when they have worked for a while | 75–105 MB | 560–575 MB |
| What it adds to an app | 3.4 MB | 117 MB on Windows, 135 MB on Mac, 172 MB on Linux |

`dotnet run -c Release tests/Comparisons/node.cs` does this again.

## What we found in node-api-dotnet

All of this ended the whole program, and not only the script. `NodeEngine` goes around it.

- Node takes over the signals of the process if nobody says that it shouldn't. After that, a `NullReferenceException` in .NET ends the program.
- The names of the arguments to Node are given back too early. Node reads them later, for its inspector, and then it crashes now and then. So there is no
  inspector, and no debugger for what runs on the server.
- `TerminateEventLoop` can't be called from another thread, though that is where it is needed. A script gets its timeout before it starts instead.

## What is missing

- The plugins of PostCSS, such as Tailwind, run in `Pageside.Engine` when an app is built. They would have to move too.
- The bundler has no way to leave a part of Node out of the bundle, so `import 'node:fs'` in a page doesn't get Node's own yet.
- Alpine Linux, and Linux with glibc before 2.35. Node for .NET isn't built for them.
- It has only been tried on Linux with x64.
- With all of Node, it writes a warning that a part of `node:vm` is experimental.
