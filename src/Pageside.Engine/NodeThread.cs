using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Pageside.Engine;

/// <summary>A Node and the thread that it lives on. All that is done with its values is done there.</summary>
internal sealed unsafe class NodeThread
{
    /// <summary>
    /// What all in the program share. It can't be started again. Node thinks that it is alone, if nobody says something else. Then it takes over the
    /// signals of the process, so that a <see cref="NullReferenceException"/> in .NET ends the program.
    /// </summary>
    private static readonly Lazy<nint> s_platform = new(() =>
    {
        // Node reads these as long as the program runs, so the memory is never given back.
        string[] texts = [
            "node",
            // When a script is stopped, it doesn't tell Node that it is done. By itself, Node ends the whole program when it finds that out.
            "--no-force-async-hooks-checks",
            // In MB. V8 puts new values there, and lets it grow to several times more in each engine. Pages render as fast with this.
            "--max-semi-space-size=8",
        ];
        var arguments = (byte**)NativeMemory.Alloc((nuint)(texts.Length * sizeof(byte*)));
        for (var at = 0; at < texts.Length; at++)
        {
            arguments[at] = (byte*)Marshal.StringToCoTaskMemUTF8(texts[at]);
        }

        LibNode.Check(LibNode.node_embedding_platform_create(1, texts.Length, arguments, &ConfigurePlatform, 0, out var platform));
        return platform;
    });

    private static readonly string s_host = ReadHost();

    private readonly string? _folder;
    private readonly nuint _maxMemory;
    private readonly BlockingCollection<Action> _work = [];
    private readonly ConcurrentQueue<nint> _released = [];
    private readonly Dictionary<int, TaskCompletionSource<object?>> _waiting = [];
    private readonly Thread _thread;
    private nint _runtime;
    private nint _env;
    private nint _isolate;
    private nint _host;
    private int _count;
    private int _depth;
    private bool _isEnding;
    private volatile bool _isRunning;
    private volatile bool _isStopped;
    private volatile bool _isFull;

    public NodeThread(string? folder, long maxMemory)
    {
        (_folder, _maxMemory) = (folder, (nuint)maxMemory);
        var started = new TaskCompletionSource();
        // V8 wants about 1 MB for the scripts. The rest is for functions in C# that they call.
        _thread = new(() => Live(started), 4 << 20) { IsBackground = true, Name = "Pageside.Engine" };
        _thread.Start();
        started.Task.GetAwaiter().GetResult();
    }

    /// <summary>Who has the functions in C#. It isn't kept alive from here, so that an engine that nobody uses can end.</summary>
    public WeakReference<JsEngine>? Owner { get; set; }

    /// <summary>Does something on the thread, with the culture and such that the caller has, and waits for it.</summary>
    public T Run<T>(Func<T> action)
    {
        if (Thread.CurrentThread == _thread)
        {
            return InScope(action);
        }

        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                result.SetResult(InScope(action));
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        });
        return result.Task.GetAwaiter().GetResult();
    }

    /// <summary>Calls something in host.js, and gives its value.</summary>
    public object? Call(string what, params object?[] arguments) => Run(() => Read(CallHost(what, arguments)));

    /// <summary>Calls a function that can give a promise, without holding the thread while it waits.</summary>
    public Task<object?> CallAsync(string name, object?[] arguments)
    {
        var result = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            var id = ++_count;
            _waiting[id] = result;
            try
            {
                InScope(() => Read(CallHost("start", [(double)id, name, .. arguments])));
            }
            catch (Exception e)
            {
                _waiting.Remove(id);
                result.TrySetException(e);
            }
        });
        return result.Task;
    }

    public IReadOnlyList<object?> ReadArray(nint reference) => Run(() =>
    {
        LibNode.Check(LibNode.napi_get_reference_value(_env, reference, out var array));
        LibNode.Check(LibNode.napi_get_array_length(_env, array, out var length));
        var values = new object?[length];
        for (var at = 0u; at < length; at++)
        {
            LibNode.Check(LibNode.napi_get_element(_env, array, at, out var element));
            values[at] = ToDotNet(element);
        }

        return values;
    });

    /// <summary>Can be called from any thread.</summary>
    public void Release(nint reference) => _released.Enqueue(reference);

    public void Stop()
    {
        _isStopped = true;
        LibNode.Terminate(_isolate);
        // V8 only stops what has started, and it can be just about to.
        for (var tries = 0; tries < 100 && _isRunning && Thread.CurrentThread != _thread; tries++)
        {
            Thread.Sleep(1);
            LibNode.Terminate(_isolate);
        }

        // Wakes the thread, so that nobody waits for a promise.
        TryAdd(() => { });
    }

    public void End()
    {
        if (TryAdd(() => _isEnding = true))
        {
            _work.CompleteAdding();
        }
    }

    public void Join()
    {
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join();
        }
    }

    private void Post(Action action)
    {
        var context = ExecutionContext.Capture();
        ObjectDisposedException.ThrowIf(!TryAdd(context is null ? action : () => ExecutionContext.Run(context, static a => ((Action)a!)(), action)), typeof(JsEngine));
    }

    private bool TryAdd(Action action)
    {
        try
        {
            _work.Add(action);
            return true;
        }
        catch (InvalidOperationException)
        {
            // It has ended.
            return false;
        }
    }

    private void Live(TaskCompletionSource started)
    {
        var self = GCHandle.Alloc(this);
        var scope = default(nint);
        try
        {
            LibNode.Check(LibNode.node_embedding_runtime_create(s_platform.Value, &ConfigureRuntime, GCHandle.ToIntPtr(self), out _runtime));
            LibNode.Check(LibNode.node_embedding_runtime_node_api_scope_open(_runtime, out scope, out _env));
            if (_host == 0)
            {
                throw new InvalidOperationException("host.js didn't start.");
            }

            _isolate = LibNode.CurrentIsolate();
            LibNode.AddNearHeapLimit(_isolate, &NearHeapLimit, GCHandle.ToIntPtr(self));
            LimitMemory(GCHandle.ToIntPtr(self));
            started.SetResult();
        }
        catch (Exception e)
        {
            started.SetException(e);
            return;
        }

        var hasMore = false;
        while (!_isEnding)
        {
            // Node has no way to say that something is ready while the thread waits for work, so it looks for it itself.
            if (_work.TryTake(out var work, !hasMore ? Timeout.Infinite : _waiting.Count > 0 ? 1 : 10))
            {
                work();
            }

            if (_isFull)
            {
                _isFull = false;
                LimitMemory(GCHandle.ToIntPtr(self));
            }

            // This also cleans up after the scripts.
            if (!_isStopped)
            {
                _isRunning = true;
                _ = LibNode.node_embedding_runtime_event_loop_run_no_wait(_runtime, out hasMore);
                _isRunning = false;
            }

            if (_isStopped || _isEnding)
            {
                foreach (var waiting in _waiting.Values)
                {
                    waiting.TrySetException(Stopped());
                }

                _waiting.Clear();
            }
        }

        LibNode.CancelTerminate(_isolate);
        LibNode.RemoveNearHeapLimit(_isolate, &NearHeapLimit, 0);
        _ = LibNode.node_embedding_runtime_node_api_scope_close(_runtime, scope);
        _ = LibNode.node_embedding_runtime_delete(_runtime);
        self.Free();
    }

    private void LimitMemory(nint self)
    {
        LibNode.RemoveNearHeapLimit(_isolate, &NearHeapLimit, _maxMemory);
        LibNode.AddNearHeapLimit(_isolate, &NearHeapLimit, self);
    }

    private T InScope<T>(Func<T> action)
    {
        while (_released.TryDequeue(out var reference))
        {
            _ = LibNode.napi_delete_reference(_env, reference);
        }

        LibNode.Check(LibNode.napi_open_handle_scope(_env, out var scope));
        _depth++;
        _isRunning = true;
        try
        {
            return _isStopped ? throw Stopped() : action();
        }
        finally
        {
            _depth--;
            _isRunning = _depth > 0;
            _ = LibNode.napi_close_handle_scope(_env, scope);
        }
    }

    /// <summary>Gives the array that host.js answers with.</summary>
    private nint CallHost(string what, ReadOnlySpan<object?> arguments)
    {
        var values = new nint[arguments.Length + 1];
        values[0] = ToScript(what);
        for (var at = 0; at < arguments.Length; at++)
        {
            values[at + 1] = ToScript(arguments[at]);
        }

        LibNode.Check(LibNode.napi_get_reference_value(_env, _host, out var host));
        LibNode.Check(LibNode.napi_get_global(_env, out var global));
        int status;
        nint answer;
        fixed (nint* first = values)
        {
            // This also runs what waits for promises, when it isn't inside another call.
            status = LibNode.napi_make_callback(_env, 0, global, host, (nuint)values.Length, first, out answer);
        }

        if (_isStopped)
        {
            throw Stopped();
        }

        if (_isFull)
        {
            LibNode.CancelTerminate(_isolate);
            _ = LibNode.napi_get_and_clear_last_exception(_env, out _);
            throw new JsException($"The scripts use more than {_maxMemory >> 20} MB.");
        }

        LibNode.Check(status);
        return answer;
    }

    private object? Read(nint answer)
    {
        LibNode.Check(LibNode.napi_get_array_length(_env, answer, out var length));
        var value = Element(answer, 0);
        return length == 1 ? value : throw Error(Element(answer, 1), (string)Element(answer, 2)!, (string)Element(answer, 3)!);
    }

    private object? Element(nint array, uint index)
    {
        LibNode.Check(LibNode.napi_get_element(_env, array, index, out var element));
        return ToDotNet(element);
    }

    private static Exception Error(object? value, string message, string details) =>
        message == "RangeError: Maximum call stack size exceeded" ? new InsufficientExecutionStackException(message) : new JsException(message, details, value);

    /// <summary>What a value is outside of Node.</summary>
    private object? ToDotNet(nint value)
    {
        LibNode.Check(LibNode.napi_typeof(_env, value, out var type));
        switch (type)
        {
            case LibNode.ValueType.Undefined:
                return null;
            case LibNode.ValueType.Null:
                return Null.Value;
            case LibNode.ValueType.Boolean:
                LibNode.Check(LibNode.napi_get_value_bool(_env, value, out var truth));
                return truth;
            case LibNode.ValueType.Number:
                LibNode.Check(LibNode.napi_get_value_double(_env, value, out var number));
                return number;
            case LibNode.ValueType.String:
                return ReadText(value);
            case LibNode.ValueType.BigInt:
                return BigInteger.Parse((string)Read(CallHost("text", [new Known(value)]))!, CultureInfo.InvariantCulture);
        }

        LibNode.Check(LibNode.napi_create_reference(_env, value, 1, out var reference));
        LibNode.Check(LibNode.napi_is_array(_env, value, out var isArray));
        LibNode.Check(LibNode.napi_is_promise(_env, value, out var isPromise));
        var engine = Owner is { } owner && owner.TryGetTarget(out var found) ? found : throw new ObjectDisposedException(nameof(JsEngine));
        return isArray ? new JsArray(engine, reference) : isPromise ? new JsPromise(engine, reference) : new JsObject(engine, reference);
    }

    private string ReadText(nint value)
    {
        LibNode.Check(LibNode.napi_get_value_string_utf16(_env, value, null, 0, out var length));
        return length == 0 ? "" : string.Create((int)length, (Env: _env, Value: value), static (span, from) =>
        {
            fixed (char* first = span)
            {
                // It ends with a 0, and so do texts in .NET, after what can be seen of them.
                LibNode.Check(LibNode.napi_get_value_string_utf16(from.Env, from.Value, first, (nuint)span.Length + 1, out _));
            }
        });
    }

    private nint ToScript(object? value)
    {
        nint result;
        switch (value)
        {
            case null:
                LibNode.Check(LibNode.napi_get_undefined(_env, out result));
                return result;
            case Null:
                LibNode.Check(LibNode.napi_get_null(_env, out result));
                return result;
            case Known known:
                return known.Value;
            case string text:
                fixed (char* first = text)
                {
                    LibNode.Check(LibNode.napi_create_string_utf16(_env, first, (nuint)text.Length, out result));
                }

                return result;
            case bool truth:
                LibNode.Check(LibNode.napi_get_boolean(_env, truth, out result));
                return result;
            case BigInteger number:
                LibNode.Check(LibNode.napi_get_element(_env, CallHost("big", [number.ToString(CultureInfo.InvariantCulture)]), 0, out result));
                return result;
            case JsObject known:
                LibNode.Check(LibNode.napi_get_reference_value(_env, known.Reference, out result));
                return result;
            case IEnumerable<object?> list:
                var values = list.Select(ToScript).ToList();
                LibNode.Check(LibNode.napi_create_array_with_length(_env, (nuint)values.Count, out result));
                for (var at = 0; at < values.Count; at++)
                {
                    LibNode.Check(LibNode.napi_set_element(_env, result, (uint)at, values[at]));
                }

                return result;
            case IConvertible number:
                LibNode.Check(LibNode.napi_create_double(_env, number.ToDouble(CultureInfo.InvariantCulture), out result));
                return result;
            default:
                throw new NotSupportedException($"A script can't be given a {value.GetType().Name}.");
        }
    }

    private static TimeoutException Stopped() => new("The script was stopped.");

    private static NodeThread From(nint self) => (NodeThread)GCHandle.FromIntPtr(self).Target!;

    private static string ReadHost()
    {
        using var reader = new StreamReader(typeof(NodeThread).Assembly.GetManifestResourceStream("host.js")!);
        return reader.ReadToEnd();
    }

    [UnmanagedCallersOnly]
    private static int ConfigurePlatform(nint data, nint config) => LibNode.node_embedding_platform_config_set_flags(
        config,
        LibNode.PlatformFlags.DisableNodeOptions | LibNode.PlatformFlags.NoStdioInitialization
            | LibNode.PlatformFlags.NoSignalHandling | LibNode.PlatformFlags.NoDebugVariables | LibNode.PlatformFlags.NoResourceLimits);

    [UnmanagedCallersOnly]
    private static int ConfigureRuntime(nint self, nint platform, nint config)
    {
        var flags = LibNode.RuntimeFlags.NoInspector | LibNode.RuntimeFlags.NoDebugSignal;
        _ = LibNode.node_embedding_runtime_config_set_flags(config, From(self)._folder is null ? flags | LibNode.RuntimeFlags.NoModuleLoader | LibNode.RuntimeFlags.NoNativeAddons : flags);
        _ = LibNode.node_embedding_runtime_config_set_node_api_version(config, 10);
        return LibNode.node_embedding_runtime_config_on_loading(config, &Load, self, 0);
    }

    /// <summary>Runs host.js, with a function that it can call C# with.</summary>
    [UnmanagedCallersOnly]
    private static nint Load(nint self, nint runtime, nint env, nint process, nint require, nint run)
    {
        var node = From(self);
        node._env = env;
        _ = LibNode.napi_get_undefined(env, out var nothing);
        fixed (byte* name = "callCSharp"u8)
        {
            if (LibNode.napi_create_function(env, name, 10, &CallCSharp, self, out var callCSharp) == 0)
            {
                // It is a function in a function, since Node only gives the outer one what it has itself.
                var code = node.ToScript($"return callCSharp => {{ const folder = {(node._folder is null ? "null" : $"\"{JsonEncodedText.Encode(node._folder)}\"")}\n{s_host}}}");
                if (LibNode.napi_make_callback(env, 0, process, run, 1, &code, out var start) == 0
                    && LibNode.napi_make_callback(env, 0, process, start, 1, &callCSharp, out var host) == 0)
                {
                    _ = LibNode.napi_create_reference(env, host, 1, out node._host);
                }
            }
        }

        return nothing;
    }

    /// <summary>A script calls a function in C#, or something that <see cref="CallAsync"/> waits for is done. It gives whether it went wrong, and the value.</summary>
    [UnmanagedCallersOnly]
    private static nint CallCSharp(nint env, nint info)
    {
        var count = (nuint)0;
        _ = LibNode.napi_get_cb_info(env, info, ref count, null, null, out var self);
        var node = From(self);
        try
        {
            var arguments = new nint[count];
            fixed (nint* first = arguments)
            {
                LibNode.Check(LibNode.napi_get_cb_info(env, info, ref count, first, null, out _));
            }

            var values = Array.ConvertAll(arguments, node.ToDotNet);
            if (values[0] is double id)
            {
                if (node._waiting.Remove((int)id, out var waiting))
                {
                    _ = values.Length == 2 ? waiting.TrySetResult(values[1]) : waiting.TrySetException(Error(values[2], (string)values[3]!, (string)values[4]!));
                }

                return node.ToScript(null);
            }

            return node.Owner is { } owner && owner.TryGetTarget(out var engine) ? node.ToScript(new object?[] { false, engine.Functions[(string)values[0]!](new(values[1..])) })
                : throw new ObjectDisposedException(nameof(JsEngine));
        }
        catch (Exception e)
        {
            try
            {
                return node.ToScript(new object?[] { true, e is JsException { Value: { } value } ? new object?[] { value } : e.Message });
            }
            catch (Exception)
            {
                // Node is ending, or the script is being stopped.
                return 0;
            }
        }
    }

    /// <summary>The scripts have used all memory that they can have. They get some more, so that they can be stopped. Otherwise V8 would end the program.</summary>
    [UnmanagedCallersOnly]
    private static nuint NearHeapLimit(nint self, nuint current, nuint initial)
    {
        var node = From(self);
        node._isFull = true;
        LibNode.Terminate(node._isolate);
        return current + (256 << 20);
    }

    /// <summary>A value that is in Node already.</summary>
    private sealed record Known(nint Value);
}
