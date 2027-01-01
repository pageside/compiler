# Pageside.Engine

Runs JavaScript in .NET with [Node](https://nodejs.org), which is a part of the package. Nothing else has to be installed.

> Things can still change from one version to the next, until version 1.0.

```csharp
using Pageside.Engine;

byte[] compiled = Script.Compile(File.ReadAllText("server.js"), "server.js"); // Can be saved in a file
var script = Script.Load(compiled);                                           // Once

using var engine = new JsEngine();                                            // One for each thread
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

Scripts only have the JavaScript language, until they get a folder. Then they have all of Node, and the packages that are there:

```csharp
using var engine = new JsEngine(folder: "/app");
engine.Execute("globalThis.read = file => require('node:fs/promises').readFile(file, 'utf8')");
var text = await engine.InvokeAsync("read", "/app/data.txt");
```

It is made for rendering React on the server. It runs on Windows, macOS and Linux, with x64 and Arm64, but not on Alpine. How fast it is, and
what is missing, is in the [repository](https://github.com/pageside/compiler#the-engine).
