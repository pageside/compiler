namespace Pageside.Engine;

/// <summary>
/// The scripts that eval and new Function have made, for all engines, since the same text often comes again. The first ones stay in memory, because .NET gets such code
/// ready faster. Most programs never have more than that. After them, a script leaves the memory when it isn't used any more, so that a program can go on making new code.
/// </summary>
internal static class RecentScripts
{
    private const int MostKept = 500, MostBytes = 1 << 25, MostRecent = 256;

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<(string, string?, bool), Script> s_kept = [];
    private static long s_bytes;

    // When there are too many new ones, those that weren't used since the last time are let go.
    private static Dictionary<(string, string?, bool), Script> s_new = [], s_old = [];
    private static long s_newBytes;

    /// <param name="text">The code.</param>
    /// <param name="around">What the variables around it are called, if it sees them.</param>
    /// <param name="parts">What has to be right by itself too, for new Function.</param>
    public static Script Get(string text, string? around, string[]? parts)
    {
        var key = (text, around, parts is not null);
        bool isKept;
        lock (s_lock)
        {
            if (s_kept.TryGetValue(key, out var known) || s_new.TryGetValue(key, out known))
            {
                return known;
            }

            if (s_old.TryGetValue(key, out known))
            {
                return Add(known, text.Length * 2);
            }

            isKept = s_kept.Count < MostKept && s_bytes < MostBytes;
        }

        foreach (var part in parts ?? [])
        {
            Script.Check(part);
        }

        var assembly = Script.CompileForEval(text, around, isKept);
        var script = isKept ? Script.Load(assembly) : Script.LoadForSome(assembly);
        lock (s_lock)
        {
            var size = assembly.Length + text.Length * 2;
            if (!isKept)
            {
                return Add(script, size);
            }

            s_bytes += size;
            return s_kept[key] = script;
        }

        Script Add(Script script, int size)
        {
            s_newBytes += size;
            if (s_new.Count == MostRecent || s_newBytes > MostBytes)
            {
                (s_old, s_new, s_newBytes) = (s_new, [], size);
            }

            return s_new[key] = script;
        }
    }
}
