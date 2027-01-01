using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Pageside.Engine.Jsc;

namespace Pageside.Engine;

/// <summary>
/// Runs scripts in JavaScriptCore. They only have the JavaScript language, and what <see cref="SetFunction"/> gives them. An engine is used by one thread at a
/// time, and what it gives can only be used with that engine.
/// </summary>
public sealed unsafe class JsEngine : IDisposable
{
    private const string Host = """
        delete globalThis.console;
        Error.stackTraceLimit = 10;
        ({
          promise: Promise,
          call(name, ...args) {
            if (typeof globalThis[name] !== 'function') throw new TypeError(`${name} is not a function`);
            return globalThis[name](...args);
          },
          define(run, index, name, length) {
            const value = { [name]: (...args) => run(index, ...args) }[name];
            Object.defineProperty(value, 'length', { value: length });
            Object.defineProperty(globalThis, name, { value, writable: true, configurable: true });
          },
          settled(promise) {
            const answer = [];
            promise.then(value => answer.push(false, value), error => answer.push(true, error));
            return answer;
          },
          bigInt: BigInt,
          text: String,
          number: Number,
        })
        """;

    /// <summary>What errors say that the script above comes from.</summary>
    internal const string HostName = "Pageside.Engine";

    /// <summary>How often a script that runs looks whether it should stop, in seconds.</summary>
    private const double CheckEvery = 0.02;

    /// <summary>
    /// What .NET is told that an engine uses, in bytes. Otherwise it sees no reason to clean up engines that nobody disposes, since all that they use is in
    /// JavaScriptCore.
    /// </summary>
    private const long Weight = 2 << 20;

    /// <summary>A function for scripts, that knows which engine it belongs to.</summary>
    private static readonly nint s_function = JSClassCreate(new() { CallAsFunction = &CallBack });

    private readonly nint _context;
    private readonly nint _group;
    private readonly nint _self;
    private readonly long _maxMemory;
    private readonly nint _call, _define, _settled, _bigInt, _promise, _text, _number, _function;
    private readonly List<Func<Args, object?>> _functions = [];
    private readonly ConcurrentQueue<nint> _forgotten = [];
    private (JsObject Error, Exception Exception)? _last;
    private long _nextCount;
    private volatile bool _isStopped;
    private bool _hasStopped;
    private bool _isFull;
    private int _isDisposed;

    /// <param name="maxMemory">How many bytes the scripts can use. One that uses more is stopped, at the latest when it has run a few hundredths of a second more.</param>
    public JsEngine(long maxMemory = 1L << 30)
    {
        _maxMemory = maxMemory;
        GC.AddMemoryPressure(Weight);
        _self = GCHandle.ToIntPtr(GCHandle.Alloc(this, GCHandleType.Weak));
        _group = JSContextGroupCreate();
        _context = JSGlobalContextCreateInGroup(_group, 0);
        JSContextGroupSetExecutionTimeLimit(_group, CheckEvery, &Check, _self);
        var host = Evaluate(Host, HostName);
        _call = Kept("call");
        _define = Kept("define");
        _settled = Kept("settled");
        _bigInt = Kept("bigInt");
        _promise = Kept("promise");
        _text = Kept("text");
        _number = Kept("number");
        _function = JSObjectMake(_context, s_function, _self);
        JSValueProtect(_context, _function);

        nint Kept(string name)
        {
            var value = Get(host, name);
            JSValueProtect(_context, value);
            return value;
        }
    }

    ~JsEngine() => Free();

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <exception cref="JsException">The script threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Execute(Script script) => Run(() => ToDotNet(Evaluate(script.Code, script.Name)));

    public object? Execute(string source) => Run(() => ToDotNet(Evaluate(source, "script")));

    /// <summary>Calls a function that a script has put on the global object.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">Texts, numbers, true, false, lists of them and what the engine has given. null is undefined, and <see cref="Null.Value"/> is null.</param>
    /// <exception cref="JsException">The function threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Invoke(string name, params object?[] arguments) => Run(() => ToDotNet(Call(_call, [name, .. arguments])));

    /// <summary>Gives scripts a function that is written in C#. It can give the same as <see cref="Invoke"/> can be given.</summary>
    public void SetFunction(string name, int length, Func<Args, object?> function)
    {
        _functions.Add(function);
        Run(() => Call(_define, new Handle(_function), _functions.Count - 1, name, length));
    }

    /// <summary>
    /// Stops what is running, from another thread. The engine can't be used again. JavaScriptCore doesn't stop in the middle of a few things that it does itself,
    /// such as a regular expression.
    /// </summary>
    public void Interrupt() => _isStopped = true;

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0 && _context != 0)
        {
            JSGlobalContextRelease(_context);
            JSContextGroupRelease(_group);
            GCHandle.FromIntPtr(_self).Free();
            GC.RemoveMemoryPressure(Weight);
        }
    }

    /// <summary>Lets the engine clean up a value that nothing in .NET has any more. Any thread can say it, so it waits until the engine is used again.</summary>
    internal void Forget(nint value)
    {
        if (_isDisposed == 0)
        {
            _forgotten.Enqueue(value);
        }
    }

    /// <summary>Finds what is wrong in how a script is written, without running it.</summary>
    internal void Check(Script script) => Run(() =>
    {
        nint error = 0;
        var (code, url) = (Text(script.Code), Text(script.Name));
        _ = JSCheckScriptSyntax(_context, code, url, 1, &error);
        JSStringRelease(code);
        JSStringRelease(url);
        return Checked(JSValueMakeUndefined(_context), error);
    });

    internal void Protect(nint value) => JSValueProtect(_context, value);

    internal object? Get(JsObject target, string name) => Run(() => ToDotNet(Get(target.Pointer, name)));

    internal object?[] Items(JsArray array) => Run(() =>
    {
        nint error = 0;
        var items = new object?[(uint)JSValueToNumber(_context, Get(array.Pointer, "length"), &error)];
        for (var at = 0; at < items.Length; at++)
        {
            items[at] = ToDotNet(Checked(JSObjectGetPropertyAtIndex(_context, array.Pointer, (uint)at, &error), error));
        }

        return items;
    });

    /// <summary>Gives a list that gets whether a promise has failed, and what it gave, when it is settled.</summary>
    internal JsArray Settled(JsPromise promise) => Run(() => new JsArray(this, Call(_settled, promise)));

    internal string ToText(JsObject value) => Run(() => (string)ToDotNet(Call(_text, value))!);

    internal double ToNumber(JsObject value) => Run(() => (double)ToDotNet(Call(_number, value))!);

    private T Run<T>(Func<T> action)
    {
        ObjectDisposedException.ThrowIf(_isDisposed != 0, this);
        if (_isStopped)
        {
            throw Stopped();
        }

        // Nobody else gets in between, and the jobs of the promises run when this is over.
        JSLock(_context);
        T result;
        try
        {
            while (_forgotten.TryDequeue(out var value))
            {
                JSValueUnprotect(_context, value);
            }

            result = action();
        }
        finally
        {
            JSUnlock(_context);
        }

        // There is no error if it happened in one of those jobs.
        return _hasStopped ? throw Stopped() : TakeIsFull() ? throw Full() : result;
    }

    private bool TakeIsFull()
    {
        var isFull = _isFull;
        _isFull = false;
        return isFull;
    }

    private static TimeoutException Stopped() => new("The script was stopped.");

    private JsException Full() => new($"The scripts use more than {_maxMemory >> 20} MB.");

    private nint Evaluate(string source, string name)
    {
        nint error = 0;
        var (code, url) = (Text(source), Text(name));
        var result = JSEvaluateScript(_context, code, 0, url, 1, &error);
        JSStringRelease(code);
        JSStringRelease(url);
        return Checked(result, error);
    }

    private nint Get(nint target, string name)
    {
        nint error = 0;
        var text = Text(name);
        var result = JSObjectGetProperty(_context, target, text, &error);
        JSStringRelease(text);
        return Checked(result, error);
    }

    private nint Call(nint function, params ReadOnlySpan<object?> arguments)
    {
        // JavaScriptCore finds what is on the stack, so it doesn't clean them up.
        var values = stackalloc nint[arguments.Length];
        for (var at = 0; at < arguments.Length; at++)
        {
            values[at] = ToScript(arguments[at]);
        }

        nint error = 0;
        return Checked(JSObjectCallAsFunction(_context, function, 0, (nuint)arguments.Length, values, &error), error);
    }

    private nint Checked(nint result, nint error)
    {
        if (error == 0)
        {
            return result;
        }

        if (_hasStopped)
        {
            throw Stopped();
        }

        if (TakeIsFull())
        {
            throw Full();
        }

        var value = ToDotNet(error);
        throw value is JsObject thrown && thrown.Get("message") is string text && text.StartsWith(TooDeep, StringComparison.Ordinal) ? new InsufficientExecutionStackException($"RangeError: {text}")
            : new JsException(value, _last is { } last && value is JsObject known && JSValueIsStrictEqual(_context, last.Error.Pointer, known.Pointer) != 0 ? last.Exception : null);
    }

    /// <summary>There is a period after it too, unless it was the code that was too deep.</summary>
    private const string TooDeep = "Maximum call stack size exceeded";

    private object? ToDotNet(nint value)
    {
        nint error = 0;
        switch (JSValueGetType(_context, value))
        {
            case JsType.Undefined:
                return null;
            case JsType.Null:
                return Null.Value;
            case JsType.Boolean:
                return JSValueToBoolean(_context, value) != 0;
            case JsType.Number:
                return JSValueToNumber(_context, value, &error);
            case JsType.String:
                return Take(JSValueToStringCopy(_context, value, &error));
            case JsType.BigInt:
                return BigInteger.Parse(Take(JSValueToStringCopy(_context, value, &error)), CultureInfo.InvariantCulture);
            case JsType.Object when JSValueIsArray(_context, value) != 0:
                return new JsArray(this, value);
            case JsType.Object when JSValueIsInstanceOfConstructor(_context, value, _promise, &error) != 0:
                return new JsPromise(this, value);
            default:
                return new JsObject(this, value);
        }
    }

    private nint ToScript(object? value)
    {
        switch (value)
        {
            case null:
                return JSValueMakeUndefined(_context);
            case Null:
                return JSValueMakeNull(_context);
            case bool truth:
                return JSValueMakeBoolean(_context, truth ? (byte)1 : (byte)0);
            case string text:
                var copy = Text(text);
                var made = JSValueMakeString(_context, copy);
                JSStringRelease(copy);
                return made;
            case BigInteger number:
                return Call(_bigInt, number.ToString(CultureInfo.InvariantCulture));
            case JsObject known:
                return known.Pointer;
            case Handle handle:
                return handle.Value;
            case IEnumerable<object?> list:
                nint error = 0;
                var array = JSObjectMakeArray(_context, 0, null, &error);
                var at = 0u;
                foreach (var item in list)
                {
                    JSObjectSetPropertyAtIndex(_context, array, at++, ToScript(item), &error);
                }

                return array;
            case IConvertible number:
                return JSValueMakeNumber(_context, number.ToDouble(CultureInfo.InvariantCulture));
            default:
                throw new NotSupportedException($"A script can't be given a {value.GetType().Name}.");
        }
    }

    /// <summary>What a script gets when a function in C# has thrown something.</summary>
    private nint ToScript(Exception exception)
    {
        if (exception is JsException { Value: var value })
        {
            return ToScript(value);
        }

        nint ignored = 0;
        var message = ToScript(exception is InsufficientExecutionStackException ? TooDeep : exception.Message);
        var error = JSObjectMakeError(_context, 1, &message, &ignored);
        _last = (new(this, error), exception);
        return error;
    }

    /// <summary>A script calls a function that is written in C#.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint CallBack(nint context, nint function, nint self, nuint count, nint* arguments, nint* error)
    {
        var engine = (JsEngine)GCHandle.FromIntPtr(JSObjectGetPrivate(function)).Target!;
        try
        {
            // Otherwise .NET ends the whole process, if the scripts have used nearly all of the stack.
            RuntimeHelpers.EnsureSufficientExecutionStack();
            var values = new object?[(int)count - 1];
            for (var at = 0; at < values.Length; at++)
            {
                values[at] = engine.ToDotNet(arguments[at + 1]);
            }

            return engine.ToScript(engine._functions[(int)(double)engine.ToDotNet(arguments[0])!](new(values)));
        }
        catch (Exception e)
        {
            *error = engine.ToScript(e);
            return JSValueMakeUndefined(context);
        }
    }

    /// <summary>A script that runs looks whether it should stop.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Check(nint context, nint self)
    {
        if (GCHandle.FromIntPtr(self).Target is not JsEngine engine)
        {
            return 1;
        }

        // JavaScriptCore only looks again if it is told so each time.
        JSContextGroupSetExecutionTimeLimit(engine._group, CheckEvery, &Check, self);
        engine._hasStopped = engine._isStopped;
        engine._isFull = !engine._hasStopped && engine.UsesTooMuchMemory();
        return engine._hasStopped || engine._isFull ? (byte)1 : (byte)0;
    }

    /// <summary>JavaScriptCore goes through everything to count what is used. So that only happens when the whole program uses as much, and not often.</summary>
    private bool UsesTooMuchMemory()
    {
        if (Environment.TickCount64 < _nextCount || Environment.WorkingSet < _maxMemory)
        {
            return false;
        }

        var start = Environment.TickCount64;
        nint error = 0;
        var used = JSValueToNumber(_context, Get(JSGetMemoryUsageStatistics(_context), "heapSize"), &error);
        var now = Environment.TickCount64;
        _nextCount = now + (now - start) * 20;
        return used > _maxMemory;
    }

    /// <summary>A value in the engine that .NET doesn't see.</summary>
    private sealed record Handle(nint Value);
}
