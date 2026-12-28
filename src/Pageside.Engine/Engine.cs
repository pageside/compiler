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
    /// <param name="source">The script.</param>
    /// <param name="name">What the assembly is called.</param>
    /// <param name="hasGlobals">
    /// Whether var and functions at the top become properties of the global object, where other scripts find them. A script that is alone runs faster without it.
    /// </param>
    /// <exception cref="SyntaxException">The script has something wrong, or something that isn't supported.</exception>
    public static byte[] Compile(string source, string? name = null, bool hasGlobals = true) => Compile(source, name, hasGlobals ? Globals.All : Globals.None);

    /// <summary>A strict script in eval keeps what it declares for itself.</summary>
    internal static byte[] CompileForEval(string source) => Compile(source, null, Globals.UnlessStrict);

    private static byte[] Compile(string source, string? name, Globals globals)
    {
        var tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false), isScript: true);
        Checker.Check(tree, Goal.Script);
        var assembly = new PersistedAssemblyBuilder(new(name ?? $"Script{Interlocked.Increment(ref s_count)}"), typeof(object).Assembly);
        Emitter.Emit(assembly.DefineDynamicModule(assembly.GetName().Name!), tree, globals);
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

/// <summary>What a script puts on the global object of what it declares with var or function.</summary>
internal enum Globals { None, All, UnlessStrict }

/// <summary>Runs scripts. An engine is used by one thread at a time, and what it gives can only be used with that engine.</summary>
public sealed unsafe class JsEngine
{
    public Realm Realm { get; } = new();

    private T Run<T>(Func<T> action)
    {
        var before = Realm.CurrentOrNone;
        Realm.Current = Realm;
        // It can be another thread than the last time.
        Realm.StackLimit = nuint.MaxValue;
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
