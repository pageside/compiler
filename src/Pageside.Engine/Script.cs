using System.Runtime.InteropServices;
using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;

namespace Pageside.Engine;

/// <summary>A script, and what V8 has made of it. Any number of engines can run it, at the same time.</summary>
public sealed class Script
{
    /// <summary>V8 can only use what it has made itself, on the same kind of computer.</summary>
    private static readonly string s_system = $"{typeof(V8ScriptEngine).Assembly.GetName().Version} {RuntimeInformation.ProcessArchitecture} {RuntimeInformation.OSDescription.Split(' ')[0]}";

    private readonly string _code;
    private readonly byte[] _made;

    private Script(string code, byte[] made) => (_code, _made) = (code, made);

    /// <summary>Lets V8 compile a script, and gives what can be saved in a file. It has the script too, since V8 compiles many functions first when they run.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What errors say that they come from, such as the name of the file that has the script.</param>
    /// <param name="hasGlobals">
    /// Whether what the script declares at the top can be seen by other scripts. Without it, the script is put in a function. Then it gives no value, and
    /// errors on its first line have a column that is 8 too high.
    /// </param>
    /// <exception cref="JsException">There is something wrong in the script.</exception>
    public static byte[] Compile(string source, string? name = null, bool hasGlobals = true)
    {
        var code = $"{(hasGlobals ? source : $"(() => {{{source}\n}})()")}\n//# sourceURL={name ?? "script"}";
        using var runtime = new V8Runtime();
        byte[]? made;
        try
        {
            using (runtime.Compile(code, V8CacheKind.Code, out made))
            {
            }
        }
        catch (ScriptEngineException e)
        {
            throw JsException.From(e);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(s_system);
        writer.Write(code);
        writer.Write(made?.Length ?? 0);
        writer.Write(made ?? []);
        return stream.ToArray();
    }

    /// <param name="compiled">What <see cref="Compile"/> gave. If that was on another kind of computer, V8 compiles the script again.</param>
    public static Script Load(byte[] compiled)
    {
        using var reader = new BinaryReader(new MemoryStream(compiled));
        var system = reader.ReadString();
        var code = reader.ReadString();
        var made = reader.ReadBytes(reader.ReadInt32());
        return new(code, system == s_system ? made : []);
    }

    internal V8Script For(V8ScriptEngine engine) => _made.Length == 0 ? engine.Compile(_code) : engine.Compile(_code, V8CacheKind.Code, _made, out _);
}
