using System.Globalization;
using System.Numerics;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Microsoft.ClearScript.V8.FastProxy;

namespace Pageside.Engine;

/// <summary>
/// Runs scripts in V8. They only have the JavaScript language, and what <see cref="SetFunction"/> gives them. An engine is used by one thread at a time, and
/// what it gives can only be used with that engine.
/// </summary>
public sealed class JsEngine : IDisposable
{
    private const string Host = """
        delete globalThis.console;
        ({
          call: (name, ...args) => globalThis[name](...args),
          list: (...values) => values,
          define(name, length, run) {
            const value = { [name]: (...args) => run(...args) }[name];
            Object.defineProperty(value, 'length', { value: length });
            Object.defineProperty(globalThis, name, { value, writable: true, configurable: true });
          },
          settled(promise) {
            const answer = [];
            promise.then(value => answer.push(value), error => answer.push(error));
            return answer;
          },
          text: String,
          number: Number,
        })
        //# sourceURL=Pageside.Engine
        """;

    private readonly V8ScriptEngine _v8;
    private readonly ScriptObject _host;
    private readonly nuint _maxMemory;
    private volatile bool _isStopped;
    private volatile int _thread;

    /// <param name="maxMemory">How many bytes the scripts can use. One that wants more gets an error, where V8 by itself would end the whole program.</param>
    public JsEngine(long maxMemory = 1L << 30)
    {
        _maxMemory = (nuint)maxMemory;
        // V8 has a limit of its own. It is raised a little when the scripts are close to it, so that there is time to see that they have used too much.
        var limits = new V8RuntimeConstraints
        {
            MaxOldSpaceSize = (int)(maxMemory >> 20) + 256,
            HeapExpansionMultiplier = 1.5,
            MaxArrayBufferAllocation = (ulong)maxMemory,
            // In MB. V8 puts new values there, and lets it grow to several times more in each engine. Pages render as fast with this.
            MaxNewSpaceSize = 16,
        };
        _v8 = new(limits, V8ScriptEngineFlags.DisableGlobalMembers)
        {
            MaxRuntimeHeapSize = _maxMemory,
            RuntimeHeapSizeSampleInterval = TimeSpan.FromMilliseconds(50),
        };
        _host = (ScriptObject)_v8.Evaluate(Host);
    }

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <exception cref="JsException">The script threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Execute(Script script) => Run(() =>
    {
        using var compiled = script.For(_v8);
        return _v8.Evaluate(compiled);
    });

    public object? Execute(string source) => Run(() => _v8.Evaluate($"{source}\n//# sourceURL=script"));

    /// <summary>Calls a function that a script has put on the global object.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">Texts, numbers, true, false, lists of them and what the engine has given. null is undefined, and <see cref="Null.Value"/> is null.</param>
    /// <exception cref="JsException">The function threw something.</exception>
    /// <exception cref="TimeoutException"><see cref="Interrupt"/> stopped it.</exception>
    public object? Invoke(string name, params object?[] arguments) => Run(() => _host.InvokeMethod("call", [name, .. arguments.Select(ToScript)]));

    /// <summary>Gives scripts a function that is written in C#. It can give the same as <see cref="Invoke"/> can be given.</summary>
    public void SetFunction(string name, int length, Func<Args, object?> function) => Run(() => _host.InvokeMethod("define", name, length, new V8FastHostFunction(name, 0,
        (bool _, in V8FastArgs arguments, in V8FastResult result) =>
        {
            var values = new object?[arguments.Count];
            for (var at = 0; at < values.Length; at++)
            {
                values[at] = ToDotNet(arguments.Get<object?>(at));
            }

            result.Set(ToScript(function(new(values))));
        })));

    /// <summary>
    /// Stops what is running, from another thread. The engine can't be used again. V8 doesn't stop in the middle of a few functions that it has itself,
    /// such as <c>new Array(2 ** 32 - 1).fill(0)</c>.
    /// </summary>
    public void Interrupt()
    {
        _isStopped = true;
        _v8.Interrupt();
        // V8 only stops what has started, and it can be just about to.
        for (var tries = 0; tries < 100 && _thread != 0 && _thread != Environment.CurrentManagedThreadId; tries++)
        {
            Thread.Sleep(1);
            _v8.Interrupt();
        }
    }

    public void Dispose() => _v8.Dispose();

    internal object? Call(string function, object? value) => Run(() => _host.InvokeMethod(function, value));

    /// <summary>What a value is outside of V8.</summary>
    internal object? ToDotNet(object? value) => value switch
    {
        null => Null.Value,
        Undefined or VoidResult => null,
        string or bool or double or BigInteger => value,
        ScriptObject script => (script as IJavaScriptObject)?.Kind switch
        {
            JavaScriptObjectKind.Array => new JsArray(this, script),
            JavaScriptObjectKind.Promise => new JsPromise(this, script),
            _ => new JsObject(this, script),
        },
        IConvertible number => number.ToDouble(CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"A script gave a {value.GetType().Name}."),
    };

    private object? ToScript(object? value) => value switch
    {
        null => Undefined.Value,
        Null => null,
        string or bool or double or BigInteger => value,
        JsObject known => known.Script,
        IEnumerable<object?> list => _host.InvokeMethod("list", [.. list.Select(ToScript)]),
        IConvertible number => number.ToDouble(CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"A script can't be given a {value.GetType().Name}."),
    };

    private object? Run(Func<object?> action)
    {
        var before = _thread;
        _thread = Environment.CurrentManagedThreadId;
        try
        {
            return _isStopped ? throw new TimeoutException("The script was stopped.") : ToDotNet(action());
        }
        catch (ScriptInterruptedException e)
        {
            throw new TimeoutException("The script was stopped.", e);
        }
        catch (ScriptEngineException e) when (e.IsFatal)
        {
            // V8 runs nothing more until it gets a new limit.
            _v8.MaxRuntimeHeapSize = _maxMemory;
            throw new JsException($"The scripts use more than {_maxMemory >> 20} MB.");
        }
        catch (ScriptEngineException e)
        {
            throw JsException.From(e, this);
        }
        finally
        {
            _thread = before;
        }
    }
}
