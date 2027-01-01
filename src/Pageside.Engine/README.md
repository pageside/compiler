# Pageside.Engine

Runs JavaScript in .NET with [JavaScriptCore](https://webkit.org), the engine in WebKit, Safari and
Bun. It comes with the package, except on macOS, which has it already.

> Things can still change from one version to the next, until version 1.0.

```csharp
using Pageside.Engine;

byte[] compiled = Script.Compile(File.ReadAllText("server.js"), "server.js"); // Can be saved in a file
var script = Script.Load(compiled);                                           // Once

using var engine = new JsEngine();                                            // One for each thread
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

It is made for rendering React on the server. It runs on Linux with x64, also on Alpine. macOS isn't tested, and there is nothing for Windows
yet. How fast it is, and what is missing, is in the [repository](https://github.com/pageside/compiler#the-engine).
