namespace Pageside.Engine;

/// <summary>A script, and what V8 has made of it. Any number of engines can run it, at the same time.</summary>
public sealed class Script
{
    private const string Start = "(() => {";

    private static WeakReference? s_idle;

    private Script(string code, string name, int columnOffset, string made) => (Code, Name, ColumnOffset, Made) = (code, name, columnOffset, made);

    internal string Code { get; }

    internal string Name { get; }

    /// <summary>What to add to the columns on the first line, so that they are as in the source.</summary>
    internal int ColumnOffset { get; }

    /// <summary>What V8 has made, with a byte in each character. V8 itself sees if it comes from another version or kind of computer, and then compiles the script again.</summary>
    internal string Made { get; }

    /// <summary>Lets V8 compile a script, and gives what can be saved in a file. It has the script too, since V8 compiles many functions first when they run.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What errors say that they come from, such as the name of the file that has the script.</param>
    /// <param name="hasGlobals">
    /// Whether what the script declares at the top can be seen by other scripts. Without it, the script is put in a function, and then it gives no value.
    /// </param>
    /// <exception cref="JsException">There is something wrong in the script.</exception>
    public static byte[] Compile(string source, string? name = null, bool hasGlobals = true)
    {
        var (code, offset) = hasGlobals ? (source, 0) : ($"{Start}{source}\n}})()", -Start.Length);
        // It takes a while to start an engine. This one can be used again, until .NET needs the memory.
        var engine = Interlocked.Exchange(ref s_idle, null)?.Target as JsEngine ?? new JsEngine();
        string made;
        try
        {
            made = (string)engine.Call("compile", code, name ?? "script", offset)!;
        }
        catch (JsException e)
        {
            // What it threw can only be used with an engine that nobody knows.
            throw new JsException(e.Message, e.Details, null);
        }
        finally
        {
            s_idle = new(engine);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(name ?? "script");
        writer.Write(offset);
        writer.Write(code);
        writer.Write(made.Length);
        writer.Write(System.Text.Encoding.Latin1.GetBytes(made));
        return stream.ToArray();
    }

    /// <param name="compiled">What <see cref="Compile"/> gave. If that was on another kind of computer, V8 compiles the script again.</param>
    public static Script Load(byte[] compiled)
    {
        using var reader = new BinaryReader(new MemoryStream(compiled));
        var (name, offset, code) = (reader.ReadString(), reader.ReadInt32(), reader.ReadString());
        return new(code, name, offset, System.Text.Encoding.Latin1.GetString(reader.ReadBytes(reader.ReadInt32())));
    }
}
