using System.Runtime.InteropServices;

namespace Pageside.Engine;

/// <summary>
/// What is used of Node. It is enough for all kinds of values, so there doesn't have to be more here when scripts get to do more. That goes in host.js.
/// </summary>
internal static unsafe partial class LibNode
{
    private const string Library = "libnode";

    // How Node starts and ends. Node says that these can still change, so look here first when there is a new version of it.
    [LibraryImport(Library)]
    public static partial int node_embedding_platform_create(int version, int count, byte** arguments, delegate* unmanaged<nint, nint, int> configure, nint data, out nint platform);

    [LibraryImport(Library)]
    public static partial int node_embedding_platform_config_set_flags(nint config, PlatformFlags flags);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_create(nint platform, delegate* unmanaged<nint, nint, nint, int> configure, nint data, out nint runtime);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_delete(nint runtime);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_config_set_flags(nint config, RuntimeFlags flags);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_config_set_node_api_version(nint config, int version);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_config_on_loading(nint config, delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint> load, nint data, nint release);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_node_api_scope_open(nint runtime, out nint scope, out nint env);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_node_api_scope_close(nint runtime, nint scope);

    [LibraryImport(Library)]
    public static partial int node_embedding_runtime_event_loop_run_no_wait(nint runtime, [MarshalAs(UnmanagedType.U1)] out bool hasMore);

    [LibraryImport(Library)]
    public static partial nint node_embedding_last_error_message_get();

    // Values and calls. These stay the same in all versions of Node.
    [LibraryImport(Library)]
    public static partial int napi_open_handle_scope(nint env, out nint scope);

    [LibraryImport(Library)]
    public static partial int napi_close_handle_scope(nint env, nint scope);

    [LibraryImport(Library)]
    public static partial int napi_make_callback(nint env, nint context, nint self, nint function, nuint count, nint* arguments, out nint result);

    [LibraryImport(Library)]
    public static partial int napi_create_function(nint env, byte* name, nuint length, delegate* unmanaged<nint, nint, nint> function, nint data, out nint result);

    [LibraryImport(Library)]
    public static partial int napi_get_cb_info(nint env, nint info, ref nuint count, nint* arguments, nint* self, out nint data);

    [LibraryImport(Library)]
    public static partial int napi_get_and_clear_last_exception(nint env, out nint error);

    [LibraryImport(Library)]
    public static partial int napi_typeof(nint env, nint value, out ValueType type);

    [LibraryImport(Library)]
    public static partial int napi_is_array(nint env, nint value, [MarshalAs(UnmanagedType.U1)] out bool result);

    [LibraryImport(Library)]
    public static partial int napi_is_promise(nint env, nint value, [MarshalAs(UnmanagedType.U1)] out bool result);

    [LibraryImport(Library)]
    public static partial int napi_get_undefined(nint env, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_null(nint env, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_global(nint env, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_boolean(nint env, [MarshalAs(UnmanagedType.U1)] bool truth, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_value_bool(nint env, nint value, [MarshalAs(UnmanagedType.U1)] out bool truth);

    [LibraryImport(Library)]
    public static partial int napi_create_double(nint env, double number, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_value_double(nint env, nint value, out double number);

    [LibraryImport(Library)]
    public static partial int napi_create_string_utf16(nint env, char* text, nuint length, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_value_string_utf16(nint env, nint value, char* text, nuint size, out nuint length);

    [LibraryImport(Library)]
    public static partial int napi_create_array_with_length(nint env, nuint length, out nint value);

    [LibraryImport(Library)]
    public static partial int napi_get_array_length(nint env, nint value, out uint length);

    [LibraryImport(Library)]
    public static partial int napi_get_element(nint env, nint value, uint index, out nint element);

    [LibraryImport(Library)]
    public static partial int napi_set_element(nint env, nint value, uint index, nint element);

    [LibraryImport(Library)]
    public static partial int napi_create_reference(nint env, nint value, uint count, out nint reference);

    [LibraryImport(Library)]
    public static partial int napi_delete_reference(nint env, nint reference);

    [LibraryImport(Library)]
    public static partial int napi_get_reference_value(nint env, nint reference, out nint value);

    // Node has no function in C that stops a script from another thread, or that sets how much memory it can use. But V8, which is in the same file, has
    // them in C++. They take the same as functions in C, and only have other names.
    private static readonly nint s_library = NativeLibrary.Load(Library, typeof(LibNode).Assembly, null);

    public static readonly delegate* unmanaged<nint> CurrentIsolate = (delegate* unmanaged<nint>)V8("GetCurrent", "10GetCurrentEv", "SAPEAV12@XZ");

    public static readonly delegate* unmanaged<nint, void> Terminate = (delegate* unmanaged<nint, void>)V8("TerminateExecution", "18TerminateExecutionEv", "QEAAXXZ");

    public static readonly delegate* unmanaged<nint, void> CancelTerminate = (delegate* unmanaged<nint, void>)V8("CancelTerminateExecution", "24CancelTerminateExecutionEv", "QEAAXXZ");

    public static readonly delegate* unmanaged<nint, delegate* unmanaged<nint, nuint, nuint, nuint>, nint, void> AddNearHeapLimit =
        (delegate* unmanaged<nint, delegate* unmanaged<nint, nuint, nuint, nuint>, nint, void>)V8("AddNearHeapLimitCallback", "24AddNearHeapLimitCallbackEPFmPvmmES1_", "QEAAXP6A_KPEAX_K1@Z0@Z");

    /// <summary>Also sets the limit, if it isn't 0.</summary>
    public static readonly delegate* unmanaged<nint, delegate* unmanaged<nint, nuint, nuint, nuint>, nuint, void> RemoveNearHeapLimit =
        (delegate* unmanaged<nint, delegate* unmanaged<nint, nuint, nuint, nuint>, nuint, void>)V8("RemoveNearHeapLimitCallback", "27RemoveNearHeapLimitCallbackEPFmPvmmEm", "QEAAXP6A_KPEAX_K1@Z1@Z");

    private static nint V8(string name, string elsewhere, string onWindows) =>
        NativeLibrary.GetExport(s_library, OperatingSystem.IsWindows() ? $"?{name}@Isolate@v8@@{onWindows}" : $"_ZN2v87Isolate{elsewhere}");

    public static void Check(int status)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"Node gave the error {status}. {Marshal.PtrToStringUTF8(node_embedding_last_error_message_get())}");
        }
    }

    [Flags]
    public enum PlatformFlags
    {
        DisableNodeOptions = 1 << 1,
        NoStdioInitialization = 1 << 4,
        NoSignalHandling = 1 << 5,
        NoDebugVariables = 1 << 9,
        NoResourceLimits = 1 << 10,
    }

    [Flags]
    public enum RuntimeFlags
    {
        NoModuleLoader = 1 << 3,
        NoNativeAddons = 1 << 6,
        NoInspector = 1 << 9,
        NoDebugSignal = 1 << 10,
    }

    public enum ValueType
    {
        Undefined,
        Null,
        Boolean,
        Number,
        String,
        Symbol,
        Object,
        Function,
        External,
        BigInt,
    }
}
