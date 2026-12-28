# Pageside.Engine

Runs JavaScript in .NET. Each function becomes a .NET method, which .NET makes machine code of, as it does with C#. There is no native code
in the package, so it is the same on all systems.

> **Experimental.** All versions are previews, and things can change from one to the next.

```csharp
using Pageside.Engine;

byte[] assembly = Script.Compile(File.ReadAllText("server.js"), "server.js"); // Can be saved in a file
var script = Script.Load(assembly);                                           // Once

var engine = new JsEngine();                                                  // One for each thread
engine.Execute(script);
var html = engine.Invoke("render", "Orders/Index", json);
```

It is made for rendering React on the server. How fast it is, and what is missing, is in the
[repository](https://github.com/pageside/compiler#the-engine).
