using System.Globalization;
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

    /// <summary>Keeps the code in memory, if it isn't to stay there forever.</summary>
    private readonly Type _type;

    private Script(Assembly assembly)
    {
        var type = _type = assembly.GetType("Script", throwOnError: true)!;
        Main = type.GetMethod("Main")!.MethodHandle.GetFunctionPointer();
        Traces.Add(type);
    }

    /// <summary>Makes a .NET assembly of JavaScript, which can be saved in a file.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What the assembly is called. Errors say that they come from there, so it can be the name of the file that has the script.</param>
    /// <param name="hasGlobals">
    /// Whether other scripts in the engine see what it has outermost. Then var and functions become properties of the global object, and it can't have the same
    /// names with let, const and class as a script before it, so if it has such names, it can only run once. A script that is alone runs faster without it.
    /// Without it, the script can't calculate with a BigInt that it gets from somewhere else, if it has none itself.
    /// </param>
    /// <exception cref="SyntaxException">The script has something wrong, or something that isn't supported.</exception>
    public static byte[] Compile(string source, string? name = null, bool hasGlobals = true) => Compile(source, name, hasGlobals ? Globals.All : Globals.None);

    /// <summary>A strict script in eval keeps what it declares for itself.</summary>
    /// <param name="source">What eval was given.</param>
    /// <param name="around">What <see cref="Surroundings"/> wrote about the place where it was, if it sees that.</param>
    /// <param name="isKept">Whether it stays in memory, or is to be loaded with <see cref="LoadForSome"/>.</param>
    internal static byte[] CompileForEval(string source, string? around, bool isKept) => Compile(source, null, Globals.UnlessStrict, around, isKept);

    /// <summary>Only finds what is wrong.</summary>
    internal static void Check(string source) => DeepScheduler.RunAndWait(() =>
    {
        Checker.Check(Parser.Parse(source, new(IsTypeScript: false, HasJsx: false), isScript: true), Goal.Script);
        return true;
    });

    private static byte[] Compile(string source, string? name, Globals globals, string? around = null, bool isKept = true) => DeepScheduler.RunAndWait(() =>
    {
        var tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false), isScript: true);
        var block = around is null ? null : Surroundings.Read(around);
        if (block is null)
        {
            Checker.Check(tree, Goal.Script);
        }
        else
        {
            var owner = block.Function.Owner;
            Checker.CheckEval(tree, block.Function.IsStrict, owner.Kind != FunctionKind.Script, owner.HasSuper, owner.IsDerived, owner.Kind != FunctionKind.Fields, Surroundings.PrivateNamesIn(block));
        }

        var binder = block is null ? Binder.Bind(tree, globals) : Binder.BindEval(tree, block);
        var assembly = new PersistedAssemblyBuilder(new() { Name = name ?? $"Script{Interlocked.Increment(ref s_count)}" }, typeof(object).Assembly);
        Emitter.Emit(assembly.DefineDynamicModule(assembly.GetName().Name!), tree, binder, isKept);
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    });

    public static Script Load(byte[] assembly) => new(new Loader().LoadFromStream(new MemoryStream(assembly)));

    /// <summary>Loads something that leaves the memory when nobody has the script or a function from it any more.</summary>
    internal static Script LoadForSome(byte[] assembly)
    {
        var context = new Loader(isCollectible: true);
        var script = new Script(context.LoadFromStream(new MemoryStream(assembly)));
        // From here on, it is there for as long as somebody has the type or runs the code.
        context.Unload();
        return script;
    }

    public static Script Load(Assembly assembly) => new(assembly);

    /// <summary>Loads one script, so that there can be others with the same name.</summary>
    private sealed class Loader(bool isCollectible = false) : AssemblyLoadContext(isCollectible)
    {
        private static readonly Assembly s_engine = typeof(Script).Assembly;

        protected override Assembly? Load(AssemblyName name) => name.Name == s_engine.GetName().Name ? s_engine : null;
    }
}

/// <summary>Whether other scripts see what a script has outermost. In eval, that is only so for var and functions, and only if the code isn't strict.</summary>
internal enum Globals { None, All, UnlessStrict }

/// <summary>Runs scripts. An engine is used by one thread at a time, and what it gives can only be used with that engine.</summary>
public sealed unsafe class JsEngine
{
    public Realm Realm { get; } = new();

    private T Run<T>(Func<T> action)
    {
        var (before, spot) = (Realm.CurrentOrNone, (nint)Realm.Spot);
        Realm.Current = Realm;
        // It can be another thread than the last time.
        Realm.StackLimit = nuint.MaxValue;
        try
        {
            Realm.EndWaits();
            var result = action();
            while (Realm.Jobs.TryDequeue(out var job))
            {
                job();
                Realm.Spot = (Spot*)spot;
            }

            return result;
        }
        finally
        {
            Realm.Current = before!;
            Realm.Spot = (Spot*)spot;
        }
    }

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <exception cref="JsException">The script threw something.</exception>
    public object? Execute(Script script) => Run(() =>
        Plain(Runtime.Call(new JsFunction(Realm, new("", 0, FunctionFlags.None), null, script.Main), Realm.Global)));

    public object? Execute(string source) => Execute(Script.Load(Script.Compile(source)));

    /// <summary>Calls a function that a script has put on the global object.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">Texts, numbers, true, false and what the engine has given. null is undefined, and <see cref="Null.Value"/> is null.</param>
    public object? Invoke(string name, params object?[] arguments) => Run(() =>
        Plain(Runtime.CallWith(Realm.Global.Get(name), null, [.. arguments.Select(OfDotNet)])));

    private static object? Plain(object? value) => value is Rope ? value.ToString() : value;

    /// <summary>Gives scripts a function that is written in C#. It can give the same as <see cref="Invoke"/> can be given.</summary>
    public void SetFunction(string name, int length, Func<Args, object?> function) =>
        Realm.Global.Define(name, new NativeFunction(Realm, name, length, (_, a) => OfDotNet(function(a))), P.Hidden);

    /// <summary>
    /// What <c>import(name)</c> gives in a script, when it isn't something that the bundler has put there. It is given the name as it is written, and the type if there
    /// is one, as in <c>{ with: { type: 'json' } }</c>. It gives an object with what the module exports, or null if there is no such module. It is asked once
    /// for each name.
    /// </summary>
    public Func<string, string?, object?>? Import
    {
        get;
        set
        {
            field = value;
            Realm.Importer = value is null ? null : (name, type) => OfDotNet(value(name, type));
        }
    }

    /// <summary>Scripts have one true, one false and only double as numbers.</summary>
    private static object? OfDotNet(object? value) => value switch
    {
        bool truth => Runtime.Box(truth),
        int number => Runtime.Box(number),
        byte or sbyte or short or ushort or uint or long or ulong or float or decimal => Runtime.Box(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => value,
    };

    /// <summary>Stops what is running, from another thread.</summary>
    public void Interrupt() => Realm.Stop();
}
