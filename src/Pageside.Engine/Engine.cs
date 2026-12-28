using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Pageside.Compiler;

namespace Pageside.Engine;

/// <summary>A script that has become .NET code. Any number of engines can run it, at the same time.</summary>
public sealed class Script
{
    private static int s_count;

    internal nint Main { get; }

    private Script(Assembly assembly) =>
        Main = assembly.GetType("Script", throwOnError: true)!.GetMethod("Main")!.MethodHandle.GetFunctionPointer();

    /// <summary>Makes a .NET assembly of JavaScript, which can be saved in a file.</summary>
    /// <exception cref="SyntaxException">The script has something wrong, or something that isn't supported.</exception>
    public static byte[] Compile(string source, string? name = null)
    {
        var assembly = new PersistedAssemblyBuilder(new(name ?? $"Script{Interlocked.Increment(ref s_count)}"), typeof(object).Assembly);
        Emitter.Emit(assembly.DefineDynamicModule(assembly.GetName().Name!), Parser.Parse(source, new(IsTypeScript: false, HasJsx: false)));
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }

    public static Script Load(byte[] assembly)
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(Script).Assembly)!;
        return new(context.LoadFromStream(new MemoryStream(assembly)));
    }

    public static Script Load(Assembly assembly) => new(assembly);
}

/// <summary>Runs scripts. An engine is used by one thread at a time.</summary>
public sealed unsafe class JsEngine
{
    public Realm Realm { get; } = new();

    private T Run<T>(Func<T> action)
    {
        var before = Realm.CurrentOrNone;
        Realm.Current = Realm;
        try
        {
            var result = action();
            while (Realm.Jobs.TryDequeue(out var job))
            {
                job();
            }

            return result;
        }
        finally
        {
            Realm.Current = before!;
        }
    }

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <exception cref="JsException">The script threw something.</exception>
    public object? Execute(Script script) => Run(() =>
        Plain(Runtime.Call(new JsFunction(Realm, new("", 0, FunctionFlags.None), null, script.Main), Realm.Global)));

    public object? Execute(string source) => Execute(Script.Load(Script.Compile(source)));

    /// <summary>Calls a function that a script has put on the global object.</summary>
    public object? Invoke(string name, params object?[] arguments) => Run(() =>
        Plain(Runtime.CallWith(Realm.Global.Get(name), null, arguments)));

    private static object? Plain(object? value) => value is Rope ? value.ToString() : value;

    /// <summary>Gives scripts a function that is written in C#.</summary>
    public void SetFunction(string name, int length, Func<Args, object?> function) =>
        Realm.Global.Define(name, new NativeFunction(Realm, name, length, (_, a) => function(a)), P.Hidden);

    /// <summary>Stops what is running, from another thread.</summary>
    public void Interrupt() => Realm.IsStopping = true;
}
