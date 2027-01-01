using static Pageside.Engine.Jsc;

namespace Pageside.Engine;

/// <summary>A script that is known to have nothing wrong in how it is written. Any number of engines can run it, at the same time.</summary>
public sealed unsafe class Script
{
    internal string Code { get; }

    internal string Name { get; }

    private Script(string name, string code) => (Name, Code) = (name, code);

    /// <summary>Looks through a script, and gives what can be saved in a file. JavaScriptCore compiles each function when it first runs, so it is still a script.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What errors say that they come from, such as the name of the file that has the script.</param>
    /// <param name="hasGlobals">
    /// Whether what the script declares at the top can be seen by other scripts. Without it, the script is put in a function. Then it gives no value, and
    /// errors on its first line have a column that is 8 too high.
    /// </param>
    /// <exception cref="JsException">There is something wrong in the script.</exception>
    public static byte[] Compile(string source, string? name = null, bool hasGlobals = true)
    {
        var script = new Script(name ?? "script", hasGlobals ? source : $"(() => {{{source}\n}})()");
        using var engine = new JsEngine();
        try
        {
            engine.Check(script);
        }
        catch (JsException e)
        {
            throw new JsException(e);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(script.Name);
        writer.Write(script.Code);
        return stream.ToArray();
    }

    /// <param name="compiled">What <see cref="Compile"/> gave.</param>
    public static Script Load(byte[] compiled)
    {
        using var reader = new BinaryReader(new MemoryStream(compiled));
        return new(reader.ReadString(), reader.ReadString());
    }
}
