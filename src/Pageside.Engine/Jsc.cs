using System.Reflection;
using System.Runtime.InteropServices;

namespace Pageside.Engine;

/// <summary>What is used of the C API of JavaScriptCore, which is the same in everything that is made of WebKit. Apple says what each function does in its headers.</summary>
internal static unsafe partial class Jsc
{
    private const string Library = "JavaScriptCore";

    static Jsc()
    {
        // JavaScriptCore reads these when the first engine starts. Somebody who has set one of them knows better.
        // WebAssembly needs signals that .NET uses too, and so does stopping a script, unless the scripts look for it themselves.
        SetOption("JSC_useWasm", "0");
        SetOption("JSC_usePollingTraps", "1");
        NativeLibrary.SetDllImportResolver(typeof(Jsc).Assembly, Find);
    }

    /// <summary>Our own file first, and otherwise what the system has: macOS always has it, and many Linux systems have a package with it.</summary>
    private static nint Find(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library)
        {
            return 0;
        }

        string[] files = OperatingSystem.IsMacOS() ? ["/System/Library/Frameworks/JavaScriptCore.framework/JavaScriptCore"]
            : OperatingSystem.IsWindows() ? [Library]
            : [$"lib{Library}.so", "libjavascriptcoregtk-6.0.so.1", "libjavascriptcoregtk-4.1.so.0"];
        if (Environment.GetEnvironmentVariable("PAGESIDE_JAVASCRIPTCORE") is { Length: > 0 } chosen)
        {
            files = [chosen];
        }

        foreach (var file in files)
        {
            if (NativeLibrary.TryLoad(file, assembly, path, out var library))
            {
                if (!OperatingSystem.IsMacOS() && Path.GetFileNameWithoutExtension(file) is Library or $"lib{Library}")
                {
                    // It is off, since browsers only have it on some pages. The ones in the systems don't know this option.
                    SetOption("JSC_alwaysUseSharedArrayBuffer", "1");
                }

                return library;
            }
        }

        throw new DllNotFoundException($"There is no JavaScriptCore for this system. Pageside.Engine looked for {string.Join(", ", files)}.");
    }

    /// <summary>.NET has a copy of the environment on other systems than Windows, which native code doesn't see.</summary>
    private static void SetOption(string name, string value)
    {
        if (OperatingSystem.IsWindows())
        {
            Environment.SetEnvironmentVariable(name, Environment.GetEnvironmentVariable(name) ?? value);
        }
        else
        {
            _ = SetEnvironment(name, value, 0);
        }
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnvironment(string name, string value, int overwrite);

    [LibraryImport(Library)]
    internal static partial nint JSContextGroupCreate();

    [LibraryImport(Library)]
    internal static partial void JSContextGroupRelease(nint group);

    [LibraryImport(Library)]
    internal static partial nint JSGlobalContextCreateInGroup(nint group, nint globalClass);

    [LibraryImport(Library)]
    internal static partial void JSGlobalContextRelease(nint context);

    [LibraryImport(Library)]
    internal static partial void JSLock(nint context);

    [LibraryImport(Library)]
    internal static partial void JSUnlock(nint context);

    [LibraryImport(Library)]
    internal static partial void JSContextGroupSetExecutionTimeLimit(nint group, double seconds, delegate* unmanaged[Cdecl]<nint, nint, byte> callback, nint data);

    [LibraryImport(Library)]
    internal static partial nint JSGetMemoryUsageStatistics(nint context);

    [LibraryImport(Library)]
    internal static partial byte JSCheckScriptSyntax(nint context, nint script, nint url, int line, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSEvaluateScript(nint context, nint script, nint self, nint url, int line, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSClassCreate(in ClassDefinition definition);

    [LibraryImport(Library)]
    internal static partial nint JSObjectMake(nint context, nint type, nint data);

    [LibraryImport(Library)]
    internal static partial nint JSObjectGetPrivate(nint value);

    [LibraryImport(Library)]
    internal static partial nint JSObjectMakeArray(nint context, nuint count, nint* values, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSObjectMakeError(nint context, nuint count, nint* arguments, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSObjectGetProperty(nint context, nint value, nint name, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSObjectGetPropertyAtIndex(nint context, nint value, uint index, nint* exception);

    [LibraryImport(Library)]
    internal static partial void JSObjectSetPropertyAtIndex(nint context, nint target, uint index, nint value, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSObjectCallAsFunction(nint context, nint function, nint self, nuint count, nint* arguments, nint* exception);

    [LibraryImport(Library)]
    internal static partial JsType JSValueGetType(nint context, nint value);

    [LibraryImport(Library)]
    internal static partial byte JSValueIsArray(nint context, nint value);

    [LibraryImport(Library)]
    internal static partial byte JSValueIsInstanceOfConstructor(nint context, nint value, nint constructor, nint* exception);

    [LibraryImport(Library)]
    internal static partial byte JSValueIsStrictEqual(nint context, nint a, nint b);

    [LibraryImport(Library)]
    internal static partial byte JSValueToBoolean(nint context, nint value);

    [LibraryImport(Library)]
    internal static partial double JSValueToNumber(nint context, nint value, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSValueToStringCopy(nint context, nint value, nint* exception);

    [LibraryImport(Library)]
    internal static partial nint JSValueMakeUndefined(nint context);

    [LibraryImport(Library)]
    internal static partial nint JSValueMakeNull(nint context);

    [LibraryImport(Library)]
    internal static partial nint JSValueMakeBoolean(nint context, byte value);

    [LibraryImport(Library)]
    internal static partial nint JSValueMakeNumber(nint context, double value);

    [LibraryImport(Library)]
    internal static partial nint JSValueMakeString(nint context, nint text);

    [LibraryImport(Library)]
    internal static partial void JSValueProtect(nint context, nint value);

    [LibraryImport(Library)]
    internal static partial void JSValueUnprotect(nint context, nint value);

    [LibraryImport(Library)]
    internal static partial nint JSStringCreateWithCharacters(char* characters, nuint length);

    [LibraryImport(Library)]
    internal static partial nuint JSStringGetLength(nint text);

    [LibraryImport(Library)]
    internal static partial char* JSStringGetCharactersPtr(nint text);

    [LibraryImport(Library)]
    internal static partial void JSStringRelease(nint text);

    /// <summary>A text for JavaScriptCore, which has to be given back with <see cref="JSStringRelease"/>.</summary>
    internal static nint Text(string text)
    {
        fixed (char* characters = text)
        {
            return JSStringCreateWithCharacters(characters, (nuint)text.Length);
        }
    }

    /// <summary>Gives a text back, and what was in it.</summary>
    internal static string Take(nint text)
    {
        var result = new string(JSStringGetCharactersPtr(text), 0, checked((int)JSStringGetLength(text)));
        JSStringRelease(text);
        return result;
    }

    internal enum JsType { Undefined, Null, Boolean, Number, String, Object, Symbol, BigInt }

    /// <summary>JSClassDefinition. Only what is used has a name.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ClassDefinition
    {
        private readonly int _version;
        private readonly uint _attributes;
        private readonly nint _name, _parent, _values, _functions, _initialize, _finalize, _has, _get, _set, _delete, _names;
        internal delegate* unmanaged[Cdecl]<nint, nint, nint, nuint, nint*, nint*, nint> CallAsFunction;
        private readonly nint _construct, _isInstance, _convert;
    }
}
