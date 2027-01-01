using System.Globalization;
using System.Text.Json;
using Microsoft.JavaScript.NodeApi;
using Microsoft.JavaScript.NodeApi.Runtime;
using static Microsoft.JavaScript.NodeApi.Runtime.NodejsRuntime;

namespace Pageside.Engine.Node;

/// <summary>
/// Runs scripts in V8, with a Node that is a part of the program. Each engine has a thread and a heap of its own, so it has to be disposed.
/// </summary>
/// <param name="folder">
/// Where <c>require</c> finds packages. Scripts then have all that Node has, and can do everything that the program is allowed to: read files and
/// environment variables, use the network and start other programs. Without a folder they only find the language and what <see cref="SetFunction"/> gives
/// them, as in <c>JsEngine</c>. That is not a wall against scripts that want to get out, since V8's contexts aren't made for that.
/// </param>
public sealed class NodeEngine(string? folder = null) : IDisposable
{
    /// <summary>Functions beside the scripts. They catch errors, since .NET only gets to know a part of them.</summary>
    private const string Host = """
        const vm = require('node:vm')
        const scope = folder === null ? vm.createContext(vm.constants.DONT_CONTEXTIFY) : globalThis
        const options = { displayErrors: false, importModuleDynamically: folder === null ? undefined : vm.constants.USE_MAIN_CONTEXT_DEFAULT_LOADER }
        if (folder !== null) {
          globalThis.require = require('node:module').createRequire(require('node:path').join(folder, 'script.js'))
          // Each of these would end the whole program, and not only the script.
          for (const name of ['uncaughtException', 'unhandledRejection']) process.on(name, error => console.error(error))
          for (const name of ['exit', 'reallyExit', 'abort']) process[name] = () => { throw new Error(`A script can't use process.${name}.`) }
          // The thread of the engine ends when nothing is left to wait for, and that would be never after a setInterval.
          for (const name of ['setTimeout', 'setInterval', 'setImmediate']) {
            const start = globalThis[name]
            globalThis[name] = Object.defineProperties((...args) => start(...args).unref(), Object.getOwnPropertyDescriptors(start))
          }
        }

        const run = (script, timeout) => scope === globalThis ? script.runInThisContext({ ...options, timeout }) : script.runInContext(scope, { ...options, timeout })
        const failure = error => [undefined, String(error?.message ?? error), String(error?.stack ?? error), error?.code === 'ERR_SCRIPT_EXECUTION_TIMEOUT']
        const attempt = action => {
          try {
            return [action()]
          } catch (error) {
            return failure(error)
          }
        }
        // Only a script can have a timeout, so this is one that calls a function.
        const call = new vm.Script('__engine.next()')
        const wrap = run(new vm.Script('run => (...args) => run(...args)'))
        globalThis.__engine = {
          execute: (timeout, source, filename) => attempt(() => run(new vm.Script(source, { ...options, filename }), timeout)),
          invoke: (timeout, name, ...args) => attempt(() => {
            __engine.next = () => scope[name](...args)
            return call.runInThisContext({ ...options, timeout })
          }),
          start(timeout, finish, name, ...args) {
            const answer = __engine.invoke(timeout, name, ...args)
            if (typeof answer[0]?.then !== 'function') return finish(answer)
            const timer = timeout && setTimeout(() => finish(failure({ code: 'ERR_SCRIPT_EXECUTION_TIMEOUT' })), timeout)
            answer[0].then(value => [value], failure).then(answer => {
              clearTimeout(timer)
              finish(answer)
            })
          },
          release() {
            for (const handle of process._getActiveHandles()) handle.unref?.()
          },
          define(name, length, run) {
            const value = wrap(run)
            Object.defineProperty(value, 'name', { value: name })
            Object.defineProperty(value, 'length', { value: length })
            Object.defineProperty(scope, name, { value, writable: true, configurable: true })
          },
        }
        """;

    /// <summary>
    /// There can only be one in a program, and it can't be started again. Node thinks that it is alone, if nobody says something else. Then it takes
    /// over the signals of the process, so that a <see cref="NullReferenceException"/> in .NET ends the program.
    /// </summary>
    private static readonly Lazy<NodeEmbeddingPlatform> s_platform = new(() => new(new()
    {
        PlatformFlags = NodeEmbeddingPlatformFlags.NoDefaultSignalHandling | NodeEmbeddingPlatformFlags.NoStdioInitialization
            | NodeEmbeddingPlatformFlags.NoAdjustResourceLimits | NodeEmbeddingPlatformFlags.NoParseGlobalDebugVariables
            | NodeEmbeddingPlatformFlags.DisableNodeOptionsEnv | NodeEmbeddingPlatformFlags.DisableCliOptions,
    }));

    private readonly NodeEmbeddingThreadRuntime _thread = s_platform.Value.CreateThreadRuntime(settings: new()
    {
        // The inspector asks for the title of the process, and that is in memory that node-api-dotnet has given back by then. It crashes now and then.
        RuntimeFlags = NodeEmbeddingRuntimeFlags.NoCreateInspector | NodeEmbeddingRuntimeFlags.NoStartDebugSignalHandler
            | (folder is null ? NodeEmbeddingRuntimeFlags.NoNativeAddons | NodeEmbeddingRuntimeFlags.NoRegisterEsmLoader : NodeEmbeddingRuntimeFlags.DefaultFlags),
        OnLoading = (_, _, _, run) => run.Call(JSValue.Null, $"const folder = {JsonSerializer.Serialize(folder)}\n{Host}"),
    });

    /// <summary>
    /// How long a script or a function can take before it is stopped. The engine can be used again after that. It has to be known before they start:
    /// there is a function in Node that stops them from another thread, but it ends the whole program when it is called from there.
    /// </summary>
    public TimeSpan Timeout { get; set; } = System.Threading.Timeout.InfiniteTimeSpan;

    /// <summary>Runs a script, and gives the value of its last expression.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What errors say that they come from.</param>
    /// <exception cref="ScriptException">The script threw something, or has something wrong.</exception>
    /// <exception cref="TimeoutException">It took longer than <see cref="Timeout"/>.</exception>
    public object? Execute(string source, string name = "script.js") => Run("execute", source, name);

    /// <summary>Calls a function that a script has put on the global object.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">Texts, numbers, true and false. null is undefined.</param>
    /// <returns>A text, a number, true, false, an array of them, or null.</returns>
    /// <exception cref="ScriptException">The function threw something.</exception>
    /// <exception cref="TimeoutException">It took longer than <see cref="Timeout"/>.</exception>
    public object? Invoke(string name, params object?[] arguments) => Run("invoke", [name, .. arguments]);

    /// <summary>Calls a function that can give a promise, and waits for that without holding a thread. The engine can do other things meanwhile.</summary>
    /// <param name="name">What it is called.</param>
    /// <param name="arguments">The same as for <see cref="Invoke"/>.</param>
    /// <exception cref="ScriptException">The function threw something, or the promise failed.</exception>
    /// <exception cref="TimeoutException">It took longer than <see cref="Timeout"/>. What it waits for goes on.</exception>
    public Task<object?> InvokeAsync(string name, params object?[] arguments)
    {
        var timeout = Milliseconds;
        var result = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread.Post(() =>
        {
            try
            {
                var finish = JSValue.CreateFunction("finish", answer =>
                {
                    var (value, error) = Read(answer[0], timeout);
                    _ = error is null ? result.TrySetResult(value) : result.TrySetException(error);
                    return JSValue.Undefined;
                });
                JSValue.Global["__engine"].CallMethod("start", [ToScript(timeout), finish, name, .. arguments.Select(ToScript)]);
            }
            catch (Exception e)
            {
                result.TrySetException(e);
            }
        });
        return result.Task;
    }

    /// <summary>Gives scripts a function that is written in C#. It can give the same as <see cref="Invoke"/> can be given.</summary>
    public void SetFunction(string name, int length, Func<object?[], object?> function) => _thread.Run(() =>
    {
        var run = JSValue.CreateFunction(name, arguments =>
        {
            var values = new object?[arguments.Length];
            for (var at = 0; at < values.Length; at++)
            {
                values[at] = ToDotNet(arguments[at]);
            }

            return ToScript(function(values));
        });
        JSValue.Global["__engine"].CallMethod("define", name, length, run);
    });

    public void Dispose()
    {
        if (!_thread.IsDisposed)
        {
            _thread.Run(() => JSValue.Global["__engine"].CallMethod("release"));
            _thread.Dispose();
        }
    }

    private double? Milliseconds => Timeout > TimeSpan.Zero ? Math.Ceiling(Timeout.TotalMilliseconds) : null;

    private object? Run(string function, params object?[] arguments)
    {
        var timeout = Milliseconds;
        var (value, error) = _thread.Run(() => Read(JSValue.Global["__engine"].CallMethod(function, [ToScript(timeout), .. arguments.Select(ToScript)]), timeout));
        return error is null ? value : throw error;
    }

    private static (object? Value, Exception? Error) Read(JSValue answer, double? timeout) =>
        answer.GetArrayLength() == 1 ? (ToDotNet(answer[0]), null)
        : (bool)answer[3] ? (null, new TimeoutException($"The script took longer than {timeout} ms."))
        : (null, new ScriptException((string)answer[1], (string)answer[2]));

    private static JSValue ToScript(object? value) => value switch
    {
        null => JSValue.Undefined,
        string text => text,
        bool truth => truth,
        IConvertible number => number.ToDouble(CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"A script can't be given a {value.GetType().Name}."),
    };

    private static object? ToDotNet(JSValue value) => value.TypeOf() switch
    {
        JSValueType.String => (string)value,
        JSValueType.Number => (double)value,
        JSValueType.Boolean => (bool)value,
        JSValueType.Object when value.IsArray() => Enumerable.Range(0, value.GetArrayLength()).Select(at => ToDotNet(value[at])).ToArray(),
        _ => null,
    };
}

/// <summary>A script threw something.</summary>
/// <param name="message">What it says.</param>
/// <param name="details">The same, and which functions were running.</param>
public sealed class ScriptException(string message, string details) : Exception(message)
{
    public string Details => details;
}
