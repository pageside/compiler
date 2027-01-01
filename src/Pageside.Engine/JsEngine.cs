namespace Pageside.Engine;

/// <summary>
/// Runs scripts in Node, which is a part of the program. An engine is used by one thread at a time, and what it gives can only be used with that engine.
/// </summary>
public sealed class JsEngine : IDisposable
{
    /// <summary>About what an engine uses at least. Without knowing it, .NET would be in no hurry to clean up those that nobody uses.</summary>
    private const long Memory = 50 << 20;

    private bool _isDisposed;

    /// <param name="maxMemory">
    /// How many bytes the scripts can use, without what they have in an <c>ArrayBuffer</c>. One that wants more gets an error, where V8 by itself would end
    /// the whole program.
    /// </param>
    /// <param name="folder">
    /// Where <c>require</c> and <c>import()</c> find packages. Scripts then have all that Node has, and can do everything that the program is allowed to:
    /// read files and environment variables, use the network and start other programs. Without a folder they only have the JavaScript language, and what
    /// <see cref="SetFunction"/> gives them. That is not a wall against scripts that want to get out.
    /// </param>
    public JsEngine(long maxMemory = 1L << 30, string? folder = null)
    {
        Node = new(folder is null ? null : Path.GetFullPath(folder), maxMemory) { Owner = new(this) };
        GC.AddMemoryPressure(Memory);
    }

    ~JsEngine()
    {
        if (Node is not null)
        {
            Node.End();
            GC.RemoveMemoryPressure(Memory);
        }
    }

    internal NodeThread Node { get; }

    internal Dictionary<string, Func<Args, object?>> Functions { get; } = [];

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <exception cref="JsException">The script threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Execute(Script script) => Call("execute", script.Code, script.Name, script.ColumnOffset, script.Made);

    public object? Execute(string source) => Call("execute", source, "script", 0);

    /// <summary>Calls a function that a script has put on the global object.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">Texts, numbers, true, false, lists of them and what the engine has given. null is undefined, and <see cref="Null.Value"/> is null.</param>
    /// <exception cref="JsException">The function threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Invoke(string name, params object?[] arguments) => Call("invoke", [name, .. arguments]);

    /// <summary>Calls a function that can give a promise, and waits for that without holding a thread. The engine can do other things meanwhile.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">The same as for <see cref="Invoke"/>.</param>
    /// <exception cref="JsException">The function threw something, or the promise failed.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public async Task<object?> InvokeAsync(string name, params object?[] arguments)
    {
        var result = await Node.CallAsync(name, arguments);
        GC.KeepAlive(this);
        return result;
    }

    /// <summary>Gives scripts a function that is written in C#. It can give the same as <see cref="Invoke"/> can be given.</summary>
    public void SetFunction(string name, int length, Func<Args, object?> function)
    {
        Functions[name] = function;
        Call("define", name, length);
    }

    /// <summary>
    /// Stops what is running, from another thread. The engine can't be used again. V8 doesn't stop in the middle of a few functions that it has itself,
    /// such as <c>new Array(2 ** 32 - 1).fill(0)</c>.
    /// </summary>
    public void Interrupt() => Node.Stop();

    /// <summary>Stops what is running, and gives back the memory.</summary>
    public void Dispose()
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            GC.SuppressFinalize(this);
            Node.Stop();
            Node.End();
            Node.Join();
            GC.RemoveMemoryPressure(Memory);
        }
    }

    internal object? Call(string what, params object?[] arguments)
    {
        var result = Node.Call(what, arguments);
        GC.KeepAlive(this);
        return result;
    }
}
