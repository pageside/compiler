using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Pageside.Engine;

/// <summary>What is known about languages and places. It is in Locales.bin, which tools/locales.cs makes and tells about.</summary>
internal static class Locales
{
    private static readonly FrozenDictionary<string, (long Start, int Length)> s_parts = ReadParts();
    private static readonly ConcurrentDictionary<string, Dictionary<string, Dictionary<string, string>>> s_read = new();
    private static readonly ConcurrentDictionary<string, LocaleTexts> s_texts = new();
    private static readonly Dictionary<string, string> s_shared = Read("*")["*"];

    /// <summary>All locales that can be asked for.</summary>
    public static readonly FrozenSet<string> Available = FindAvailable();

    private static Stream Open() => typeof(Locales).Assembly.GetManifestResourceStream("Locales.bin")!;

    private static FrozenDictionary<string, (long, int)> ReadParts()
    {
        using var stream = Open();
        var parts = new Dictionary<string, (long, int)>();
        var lines = new List<string>();
        var line = new StringBuilder();
        while (stream.ReadByte() is var next && (next != '\n' || line.Length > 0))
        {
            if (next == '\n')
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            else
            {
                line.Append((char)next);
            }
        }

        var start = stream.Position;
        foreach (var part in lines)
        {
            var end = part.IndexOf('\t');
            var length = int.Parse(part.AsSpan(end + 1), CultureInfo.InvariantCulture);
            parts[part[..end]] = (start, length);
            start += length;
        }

        return parts.ToFrozenDictionary();
    }

    /// <summary>Reads a part, which is what some locales have.</summary>
    internal static Dictionary<string, Dictionary<string, string>> Read(string name)
    {
        if (s_read.TryGetValue(name, out var read))
        {
            return read;
        }

        read = [];
        if (s_parts.TryGetValue(name, out var part))
        {
            using var stream = Open();
            stream.Position = part.Start;
            var bytes = new byte[part.Length];
            stream.ReadExactly(bytes);
            using var reader = new StreamReader(new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress));
            Dictionary<string, string> locale = [];
            while (reader.ReadLine() is { } line)
            {
                if (line[0] == '@')
                {
                    read[line[1..]] = locale = [];
                }
                else
                {
                    var end = line.IndexOf('\t');
                    locale[line[..end]] = line[(end + 1)..];
                }
            }
        }

        return s_read.GetOrAdd(name, read);
    }

    /// <summary>What isn't about one locale, or null.</summary>
    public static string? Shared(string key) => s_shared.GetValueOrDefault(key);

    public static IEnumerable<(string Key, string Value)> SharedWith(string start) =>
        s_shared.Where(p => p.Key.StartsWith(start, StringComparison.Ordinal)).Select(p => (p.Key[start.Length..], p.Value));

    private static FrozenSet<string> FindAvailable()
    {
        var all = s_shared["locales"].Split(' ').ToHashSet();
        foreach (var locale in all.ToList())
        {
            // One that has a language, a script and a region can be asked for without the script too.
            if (locale.Split('-') is [var language, { Length: 4 }, var region])
            {
                all.Add($"{language}-{region}");
            }
        }

        return all.ToFrozenSet();
    }

    /// <summary>The locale that is used when a program doesn't ask for another.</summary>
    public static string Default => Best(CultureInfo.CurrentCulture.Name) ?? "en-US";

    /// <summary>The locale that is most like another, among those that can be asked for.</summary>
    public static string? Best(string locale)
    {
        while (!Available.Contains(locale))
        {
            var end = locale.LastIndexOf('-');
            if (end < 0)
            {
                return null;
            }

            // What is before a single letter isn't anything without what comes after it.
            locale = locale[..(end >= 2 && locale[end - 2] == '-' ? end - 2 : end)];
        }

        return locale;
    }

    /// <summary>What a locale that can be asked for has.</summary>
    public static LocaleTexts Of(string locale) => s_texts.GetOrAdd(locale, static locale => new(locale));

    /// <summary>The most likely language, script and region of someone that is described by a part of them.</summary>
    public static (string Language, string Script, string Region) Likely(string language, string script, string region)
    {
        foreach (var first in language == "und" ? (ReadOnlySpan<string>)["und"] : [language, "und"])
        {
            foreach (var (withScript, withRegion) in (ReadOnlySpan<(bool, bool)>)[(true, true), (false, true), (true, false), (false, false)])
            {
                // Without the language, only what says something by itself is used.
                if (withScript && script == "" || withRegion && region == "" || first == "und" && language != "und" && !withScript
                    || Shared($"likely/{first}{(withScript ? "-" + script : "")}{(withRegion ? "-" + region : "")}") is not { } full)
                {
                    continue;
                }

                var parts = full.Split('-');
                return (language == "und" ? parts[0] : language, script == "" ? parts[1] : script, region == "" ? parts[2] : region);
            }
        }

        return (language, script, region);
    }

    /// <summary>The region of a locale, or the one that is most likely.</summary>
    public static string RegionOf(string locale)
    {
        var id = LocaleId.Parse(locale)!;
        return id.Region != "" ? id.Region : Likely(id.Language, id.Script, "").Region is var region && region != "" ? region : "001";
    }
}

/// <summary>What a locale has. What it doesn't have itself is in the locale that is its parent.</summary>
internal sealed class LocaleTexts
{
    private readonly List<(string Language, string Locale)> _line = [];

    public LocaleTexts(string locale)
    {
        Locale = locale;
        var id = LocaleId.Parse(locale)!;
        Language = id.Language;
        if (id is { Script: "", Region: not "" } && Locales.Likely(id.Language, "", id.Region).Script is var script && script != Locales.Likely(id.Language, "", "").Script)
        {
            // What Taiwan has is with the script that is used there.
            locale = $"{id.Language}-{script}-{id.Region}";
        }

        while (true)
        {
            _line.Add((locale.Split('-')[0], locale));
            if (locale == "und")
            {
                break;
            }

            locale = Locales.Shared($"parent/{locale}") ?? (locale.LastIndexOf('-') is > 0 and var end ? locale[..end] : "und");
        }
    }

    public string Locale { get; }

    public string Language { get; }

    /// <summary>What is made from the texts, and is slow to make.</summary>
    public readonly ConcurrentDictionary<object, object> Made = new();

    /// <summary>A text of some kind, such as n for numbers, or null.</summary>
    public string? Get(char kind, string key)
    {
        foreach (var (language, locale) in _line)
        {
            if (Locales.Read($"{language}/{kind}").TryGetValue(locale, out var texts) && texts.TryGetValue(key, out var text))
            {
                if (text == "\u0001")
                {
                    break;
                }

                return text == "\0" ? null : text;
            }
        }

        // Most of what a calendar has is as in the one that it is like.
        return LikeOf(kind) is { } other ? Get(other, key) : null;
    }

    private static char? LikeOf(char kind) => kind switch { 'g' => 'd', 'q' => 'h', 'b' or 'e' or 'h' or 'i' or 'j' or 'k' or 'o' or 'p' or 's' or 'w' => 'g', _ => null };

    /// <summary>What is shared, but depends on the language, such as which form of a word is right for a number.</summary>
    public string? Shared(string key) => _line.Select(l => l.Locale).SkipLast(1).Append(Language).Append("und").Select(l => Locales.Shared($"{key}/{l}")).FirstOrDefault(t => t is not null);

    /// <summary>All keys of a kind that begin in some way.</summary>
    public IEnumerable<string> KeysOf(char kind, string start) => _line
        .SelectMany(l => Locales.Read($"{l.Language}/{kind}").TryGetValue(l.Locale, out var texts) ? texts.Keys.Where(k => k.StartsWith(start, StringComparison.Ordinal)) : [])
        .Concat(LikeOf(kind) is { } other ? KeysOf(other, start) : []).Distinct().Where(k => Get(kind, k) is not null);
}

/// <summary>The parts of a name of a locale, such as sv-Latn-SE-u-nu-latn.</summary>
internal sealed class LocaleId
{
    public string Language = "", Script = "", Region = "";
    public List<string> Variants = [];

    /// <summary>What is after u: names by themselves, and names with values.</summary>
    public List<string> Attributes = [];

    public SortedDictionary<string, string> Keywords = new(StringComparer.Ordinal);

    // What is after t: another locale, and names with values.
    private LocaleId? _from;
    private readonly SortedDictionary<string, string> _fields = new(StringComparer.Ordinal);

    private readonly SortedDictionary<char, string> _others = [];
    private string _private = "";

    /// <summary>Reads a name, and gives each part its usual form, or gives null when it isn't the name of a locale.</summary>
    public static LocaleId? Parse(string text)
    {
        var parts = text.Split('-');
        if (parts.Length == 0 || System.Array.Exists(parts, p => p.Length is 0 or > 8 || !p.All(char.IsAsciiLetterOrDigit)))
        {
            return null;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].ToLowerInvariant();
        }

        var at = 0;
        if (ParseLanguage(parts, ref at) is not { } id)
        {
            return null;
        }

        while (at < parts.Length)
        {
            var kind = parts[at++];
            if (kind.Length != 1 || at == parts.Length)
            {
                return null;
            }

            var start = at;
            if (kind == "x")
            {
                id._private = string.Join('-', parts[at..]);
                break;
            }

            var isRight = kind == "u" ? id.ParseKeywords(parts, ref at) : kind == "t" ? id.ParseFields(parts, ref at) : id.ParseOther(kind[0], parts, ref at);
            if (!isRight || at == start)
            {
                return null;
            }
        }

        id.MakeUsual();
        return id;
    }

    private static LocaleId? ParseLanguage(string[] parts, ref int at)
    {
        var id = new LocaleId();
        if (parts[at] is not { Length: 2 or 3 or >= 5 } language || !language.All(char.IsAsciiLetter))
        {
            return null;
        }

        (id.Language, at) = (language, at + 1);
        if (at < parts.Length && IsScript(parts[at]))
        {
            id.Script = parts[at++];
        }

        if (at < parts.Length && IsRegion(parts[at]))
        {
            id.Region = parts[at++];
        }

        for (; at < parts.Length && IsVariant(parts[at]); at++)
        {
            if (id.Variants.Contains(parts[at]))
            {
                return null;
            }

            id.Variants.Add(parts[at]);
        }

        return id;
    }

    public static bool IsLanguage(string text) => text.Length is 2 or 3 or (>= 5 and <= 8) && text.All(char.IsAsciiLetter);

    public static bool IsScript(string text) => text.Length == 4 && text.All(char.IsAsciiLetter);

    public static bool IsRegion(string text) => text.Length == 2 && text.All(char.IsAsciiLetter) || text.Length == 3 && text.All(char.IsAsciiDigit);

    public static bool IsVariant(string text) => text.All(char.IsAsciiLetterOrDigit) && (text.Length is >= 5 and <= 8 || text.Length == 4 && char.IsAsciiDigit(text[0]));

    /// <summary>Whether a text can be the value of a keyword, such as islamic-civil.</summary>
    public static bool IsType(string text) => text.Split('-').All(p => p.Length is >= 3 and <= 8 && p.All(char.IsAsciiLetterOrDigit));

    private bool ParseKeywords(string[] parts, ref int at)
    {
        if (Keywords.Count + Attributes.Count > 0)
        {
            return false;
        }

        while (at < parts.Length && parts[at].Length > 2)
        {
            Attributes.Add(parts[at++]);
        }

        while (at < parts.Length && parts[at] is { Length: 2 } key)
        {
            if (!char.IsAsciiLetter(key[1]))
            {
                return false;
            }

            var start = ++at;
            while (at < parts.Length && parts[at].Length > 2)
            {
                at++;
            }

            Keywords.TryAdd(key, string.Join('-', parts[start..at]));
        }

        return true;
    }

    private bool ParseFields(string[] parts, ref int at)
    {
        if (_from is not null || _fields.Count > 0)
        {
            return false;
        }

        if (!IsField(parts[at]) && (_from = parts[at].Length == 1 ? null : ParseLanguage(parts, ref at)) is null)
        {
            return false;
        }

        while (at < parts.Length && parts[at] is { Length: 2 } key)
        {
            var start = ++at;
            while (at < parts.Length && parts[at].Length > 2)
            {
                at++;
            }

            if (!IsField(key) || at == start)
            {
                return false;
            }

            _fields.TryAdd(key, string.Join('-', parts[start..at]));
        }

        return true;

        static bool IsField(string text) => text.Length == 2 && char.IsAsciiLetter(text[0]) && char.IsAsciiDigit(text[1]);
    }

    private bool ParseOther(char kind, string[] parts, ref int at)
    {
        var start = at;
        while (at < parts.Length && parts[at].Length > 1)
        {
            at++;
        }

        return _others.TryAdd(kind, string.Join('-', parts[start..at]));
    }

    /// <summary>Gives everything the name and the order that it usually has.</summary>
    public void MakeUsual()
    {
        MakeLanguageUsual();
        Attributes = [.. Attributes.Distinct().Order(StringComparer.Ordinal)];
        foreach (var (key, value) in Keywords.ToList())
        {
            Keywords[key] = key is "rg" or "sd" ? Subdivision(value) : Usual("u", key, value);
        }

        _from?.MakeLanguageUsual();
        foreach (var (key, value) in _fields.ToList())
        {
            _fields[key] = Locales.Shared($"t-{key}/{value}") ?? value;
        }

        static string Subdivision(string value) => Locales.Shared($"subdivision/{value}")?.Split(' ')[0].ToLowerInvariant() is { } other ? other.Length == 2 ? other + "zzzz" : other : value;
    }

    /// <summary>The usual name of a value, such as islamic-civil for islamicc.</summary>
    public static string Usual(string extension, string key, string value) => (Locales.Shared($"{extension}-{key}/{value}") ?? value) is var usual && usual == "true" ? "" : usual;

    private void MakeLanguageUsual()
    {
        (Script, Region) = (Script == "" ? "" : char.ToUpperInvariant(Script[0]) + Script[1..].ToLowerInvariant(), Region.ToUpperInvariant());
        Variants.Sort(StringComparer.Ordinal);
        for (var isChanged = true; isChanged;)
        {
            isChanged = false;
            foreach (var language in (ReadOnlySpan<string>)[Language, "und"])
            {
                if (Variants.Count > 1 && Replace($"{language}-{string.Join('-', Variants)}", language, "", Variants)
                    || Variants.Exists(v => Replace($"{language}-{v}", language, "", [v])) || Region != "" && Replace($"{language}-{Region}", language, Region, [])
                    || language != "und" && Replace(language, language, "", []))
                {
                    isChanged = true;
                    break;
                }
            }
        }

        Script = Locales.Shared($"script/{Script}") ?? Script;
        if (Locales.Shared($"region/{Region}")?.Split(' ') is { } regions)
        {
            Region = regions.Length > 1 && Locales.Likely(Language, Script, "").Region is var likely && regions.Contains(likely) ? likely : regions[0];
        }

        Variants = [.. Variants.Select(v => Locales.Shared($"variant/{v}") ?? v).Distinct().Order(StringComparer.Ordinal)];
    }

    // Changes what an old name has to what the new one has.
    private bool Replace(string old, string language, string region, List<string> variants)
    {
        if (Locales.Shared($"language/{old}")?.Split('-') is not { } parts)
        {
            return false;
        }

        var at = 0;
        var with = ParseLanguage([.. parts.Select(p => p.ToLowerInvariant())], ref at)!;
        Language = language != "und" && with.Language != "und" ? with.Language : Language;
        Script = Script == "" ? with.Script == "" ? "" : char.ToUpperInvariant(with.Script[0]) + with.Script[1..] : Script;
        Region = region != "" || Region == "" ? with.Region.ToUpperInvariant() : Region;
        Variants = [.. Variants.Except(variants.ToList()).Union(with.Variants).Order(StringComparer.Ordinal)];
        return true;
    }

    /// <summary>The name without what is after a single letter.</summary>
    public string Base => string.Join('-', ((ReadOnlySpan<string>)[Language, Script, Region, .. Variants]).ToArray().Where(p => p != ""));

    public override string ToString()
    {
        var text = new StringBuilder(Base);
        var extensions = _others.ToDictionary(o => o.Key, o => o.Value);
        if (Attributes.Count + Keywords.Count > 0)
        {
            extensions['u'] = string.Join('-', Attributes.Concat(Keywords.Select(k => k.Value == "" ? k.Key : $"{k.Key}-{k.Value}")));
        }

        if (_from is not null || _fields.Count > 0)
        {
            extensions['t'] = string.Join('-', (_from is null ? [] : (string[])[_from.Base.ToLowerInvariant()]).Concat(_fields.Select(f => $"{f.Key}-{f.Value}")));
        }

        foreach (var (kind, extension) in extensions.OrderBy(e => e.Key))
        {
            text.Append('-').Append(kind).Append('-').Append(extension);
        }

        return (_private == "" ? text : text.Append("-x-").Append(_private)).ToString();
    }
}
