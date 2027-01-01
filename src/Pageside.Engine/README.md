# Pageside.Engine

Runs JavaScript in .NET with [V8](https://v8.dev), the engine in Chrome and Node. [ClearScript](https://github.com/microsoft/ClearScript)
connects V8 to .NET, and has it ready for each system. Nothing else has to be installed.

> Things can still change from one version to the next, until version 1.0.

```csharp
using Pageside.Engine;

byte[] compiled = Script.Compile(File.ReadAllText("server.js"), "server.js"); // Can be saved in a file
var script = Script.Load(compiled);                                           // Once

using var engine = new JsEngine();                                            // One for each thread
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

It is made for rendering React on the server. It runs on Windows, macOS and Linux, with x64 and Arm64, but not on Alpine. How fast it is, and
what is missing, is in the [repository](https://github.com/pageside/compiler#the-engine).
