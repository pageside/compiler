using System.Collections.Concurrent;
using System.Text;

namespace Pageside.Engine;

/// <summary>
/// Finds how a language writes the parts of a date that somebody wants. It works as the pattern generator in ICU, which browsers use, so that the
/// answers are the same: https://unicode.org/reports/tr35/tr35-dates.html#Matching_Skeletons.
/// </summary>
internal sealed class DatePatterns
{
    public const int Era = 0, Year = 1, Month = 2, Weekday = 3, Day = 4, Period = 5, Hour = 6, Minute = 7, Second = 8, Fraction = 9, Zone = 10, Count = 11;
    private const int Narrow = -0x101, Shorter = -0x102, Short = -0x103, Long = -0x104, Numeric = 0x100, Step = 0x10;
    private const int DateFields = (1 << Period) - 1, TimeFields = ((1 << Count) - 1) & ~DateFields;

    // What each letter means, from some length. The closer two types are, the more alike they are.
    private static readonly (char Letter, int Field, int Type, int Length)[] s_kinds =
    [
        ('G', Era, Short, 1), ('G', Era, Long, 4), ('G', Era, Narrow, 5), ('y', Year, Numeric, 1), ('r', Year, Numeric + 3 * Step, 1), ('U', Year, Short, 1), ('U', Year, Long, 4), ('U', Year, Narrow, 5),
        ('M', Month, Numeric, 1), ('M', Month, Short, 3), ('M', Month, Long, 4), ('M', Month, Narrow, 5),
        ('L', Month, Numeric + Step, 1), ('L', Month, Short - Step, 3), ('L', Month, Long - Step, 4), ('L', Month, Narrow - Step, 5),
        ('E', Weekday, Short, 1), ('E', Weekday, Long, 4), ('E', Weekday, Narrow, 5), ('E', Weekday, Shorter, 6),
        ('c', Weekday, Numeric + 2 * Step, 1), ('c', Weekday, Short - 2 * Step, 3), ('c', Weekday, Long - 2 * Step, 4), ('c', Weekday, Narrow - 2 * Step, 5), ('c', Weekday, Shorter - 2 * Step, 6),
        ('d', Day, Numeric, 1), ('a', Period, Short, 1), ('a', Period, Long, 4), ('a', Period, Narrow, 5), ('b', Period, Short - Step, 1), ('b', Period, Long - Step, 4), ('b', Period, Narrow - Step, 5),
        ('B', Period, Short - 3 * Step, 1), ('B', Period, Long - 3 * Step, 4), ('B', Period, Narrow - 3 * Step, 5),
        ('H', Hour, Numeric + 10 * Step, 1), ('k', Hour, Numeric + 11 * Step, 1), ('h', Hour, Numeric, 1), ('K', Hour, Numeric + Step, 1), ('m', Minute, Numeric, 1), ('s', Second, Numeric, 1), ('S', Fraction, Numeric, 1),
        ('v', Zone, Short - 2 * Step, 1), ('v', Zone, Long - 2 * Step, 4), ('z', Zone, Short, 1), ('z', Zone, Long, 4), ('O', Zone, Short - Step, 1), ('O', Zone, Long - Step, 4),
    ];

    /// <summary>The parts that are wanted, or that a pattern has.</summary>
    internal sealed class Skeleton
    {
        public readonly int[] Types = new int[Count];
        public readonly int[] Kinds = new int[Count];

        public bool WithHour { get; init; }

        public readonly (char Letter, int Length)[] Fields = new (char, int)[Count];

        public Skeleton(string pattern)
        {
            foreach (var (letter, length) in FieldsOf(pattern))
            {
                if (KindOf(letter, length) is { } kind)
                {
                    Set(kind.Field, letter, length, kind.Type);
                }
            }

            if (Types[Minute] != 0 && Types[Fraction] != 0 && Types[Second] == 0)
            {
                Set(Second, 's', 1, Numeric);
            }

            if (Types[Hour] == 0)
            {
                return;
            }

            if (Fields[Hour].Letter is 'H' or 'k')
            {
                (Types[Period], Kinds[Period], Fields[Period]) = (0, 0, default);
            }
            else if (Types[Period] == 0)
            {
                Set(Period, 'a', 1, Short);
            }
        }

        private void Set(int field, char letter, int length, int type) => (Fields[field], Kinds[field], Types[field]) = ((letter, length), type, type > 0 ? type + length : type);

        public int Mask => Enumerable.Range(0, Count).Where(i => Types[i] != 0).Aggregate(0, (mask, i) => mask | 1 << i);

        public char First => Fields.FirstOrDefault(f => f.Length > 0).Letter;
    }

    private static readonly ConcurrentDictionary<(string, Calendar), DatePatterns> s_all = new();
    private readonly LocaleTexts _locale;
    private readonly char _kind;
    private readonly ConcurrentDictionary<(string, bool), string> _found = new();
    private readonly List<(Skeleton Skeleton, string Pattern, bool IsGiven)> _patterns = [];

    private DatePatterns(LocaleTexts locale, Calendar calendar)
    {
        // Years, months and days are in the same order in all languages for ISO 8601.
        (_locale, _kind) = (calendar.Name == "iso8601" ? Locales.Of("und") : locale, calendar.Kind);
        foreach (var width in (ReadOnlySpan<string>)["full", "long", "medium", "short"])
        {
            Add(Text($"date/{width}")!, null);
            Add(Text($"time/{width}")!, null);
        }

        foreach (var key in Keys("a/").Order(StringComparer.Ordinal))
        {
            Add(Text(key)!, key[2..]);
        }

        foreach (var letter in "GyMEdaHmsSv")
        {
            Add(letter.ToString(), null);
        }

        // When some are as good, the first is chosen.
        _patterns = [.. _patterns.OrderBy(p => p.Skeleton.First)];
    }

    public static DatePatterns Of(LocaleTexts locale, Calendar calendar) => s_all.GetOrAdd((locale.Locale, calendar), _ => new(locale, calendar));

    /// <summary>A text that the calendar has in the language.</summary>
    public string? Text(string key) => _locale.Get(_kind, key);

    public IEnumerable<string> Keys(string start) => _locale.KeysOf(_kind, start);

    private void Add(string pattern, string? skeleton)
    {
        var made = new Skeleton(skeleton ?? pattern);
        if (skeleton is null && _patterns.Exists(p => !p.IsGiven && p.Skeleton.Kinds.AsSpan().SequenceEqual(made.Kinds)))
        {
            return;
        }

        var place = _patterns.FindIndex(p => p.Skeleton.Types.AsSpan().SequenceEqual(made.Types));
        if (place < 0)
        {
            _patterns.Add((made, pattern, skeleton is not null));
        }
        else if (skeleton is not null && !_patterns[place].IsGiven)
        {
            _patterns[place] = (made, pattern, true);
        }
    }

    private static (int Field, int Type)? KindOf(char letter, int length)
    {
        (int, int)? found = null;
        foreach (var kind in s_kinds)
        {
            if (kind.Letter == letter && kind.Length <= length)
            {
                found = (kind.Field, kind.Type);
            }
        }

        return found;
    }

    public static int FieldOf(char letter) => KindOf(letter, 1)?.Field ?? -1;

    /// <summary>Splits a pattern in fields, such as yyyy, and what is between them. That has no letter.</summary>
    public static IEnumerable<(char Letter, string Text)> Split(string pattern)
    {
        var literal = new StringBuilder();
        for (var i = 0; i < pattern.Length;)
        {
            if (char.IsAsciiLetter(pattern[i]))
            {
                if (literal.Length > 0)
                {
                    yield return ('\0', literal.ToString());
                    literal.Clear();
                }

                var start = i;
                while (i < pattern.Length && pattern[i] == pattern[start])
                {
                    i++;
                }

                yield return (pattern[start], pattern[start..i]);
            }
            else if (pattern[i] == '\'')
            {
                // Two are one, also inside quotes.
                if (i + 1 < pattern.Length && pattern[i + 1] == '\'')
                {
                    literal.Append('\'');
                    i += 2;
                    continue;
                }

                for (i++; i < pattern.Length; i++)
                {
                    if (pattern[i] == '\'' && (i + 1 == pattern.Length || pattern[i + 1] != '\''))
                    {
                        i++;
                        break;
                    }

                    i += pattern[i] == '\'' ? 1 : 0;
                    literal.Append(pattern[i]);
                }
            }
            else
            {
                literal.Append(pattern[i++]);
            }
        }

        if (literal.Length > 0)
        {
            yield return ('\0', literal.ToString());
        }
    }

    private static IEnumerable<(char Letter, int Length)> FieldsOf(string pattern) => Split(pattern).Where(p => p.Letter != '\0').Select(p => (p.Letter, p.Text.Length));

    /// <summary>Changes the fields of a pattern, and leaves the rest.</summary>
    public static string Map(string pattern, Func<char, string, string> change) => string.Concat(Split(pattern).Select(p => p.Letter != '\0' ? change(p.Letter, p.Text)
        : p.Text.AsSpan().ContainsAnyInRange('A', 'Z') || p.Text.AsSpan().ContainsAnyInRange('a', 'z') || p.Text.Contains('\'') ? $"'{p.Text.Replace("'", "''")}'" : p.Text));

    /// <summary>The pattern for some fields, such as yMMMd.</summary>
    /// <param name="withHour">Whether hours have the length that is wanted, or the one that is usual.</param>
    public string Find(string fields, bool withHour = true)
    {
        if (_found.TryGetValue((fields, withHour), out var found))
        {
            return found;
        }

        found = Search(fields, withHour);
        if (_found.Count < 500)
        {
            _found[(fields, withHour)] = found;
        }

        return found;
    }

    private string Search(string fields, bool withHour)
    {
        var wanted = new Skeleton(fields) { WithHour = withHour };
        var (best, missing, extra) = FindBest(wanted, -1);
        if (missing == 0 && extra == 0)
        {
            return Adjust(best, wanted, false);
        }

        // Otherwise the date and the time are found by themselves.
        var mask = wanted.Mask;
        var (date, time) = (FindParts(wanted, mask & DateFields), FindParts(wanted, mask & TimeFields));
        if (date == "" || time == "")
        {
            return date + time;
        }

        var width = wanted.Fields[Month] is { Letter: 'M' or 'L', Length: >= 3 } month ? month.Length == 4 ? wanted.Types[Weekday] != 0 ? "full" : "long" : month.Length == 3 ? "medium" : "short" : "short";
        return Join(width, date, time);
    }

    /// <summary>A date and a time together, such as 8 December at 10:15, or a date before two times.</summary>
    public string Join(string width, string date, string time, bool isRange = false) =>
        ((isRange ? null : Text($"at/{width}")) ?? Text($"both/{width}") ?? "{1} {0}").Replace("{0}", "\0").Replace("{1}", date).Replace("\0", time);

    private ((Skeleton Skeleton, string Pattern, bool IsGiven) Best, int Missing, int Extra) FindBest(Skeleton wanted, int mask)
    {
        var best = (_patterns[0], Missing: -1, Extra: 0);
        var least = int.MaxValue;
        foreach (var trial in _patterns)
        {
            var (distance, missing, extra) = (0, 0, 0);
            for (var i = 0; i < Count; i++)
            {
                var (mine, other) = ((mask & 1 << i) == 0 ? 0 : wanted.Types[i], trial.Skeleton.Types[i]);
                if (mine == other)
                {
                    continue;
                }

                if (mine == 0)
                {
                    distance += 0x10000;
                    extra |= 1 << i;
                }
                else if (other == 0)
                {
                    distance += 0x1000;
                    missing |= 1 << i;
                }
                else
                {
                    distance += Math.Abs(mine - other);
                }
            }

            if (distance < least || distance == least && best.Missing < missing)
            {
                (least, best) = (distance, (trial, missing, extra));
            }

            if (distance == 0)
            {
                break;
            }
        }

        return best;
    }

    private static readonly (string Pattern, string Name)[] s_names =
        [("Era", "era"), ("Year", "year"), ("Month", "month"), ("Day-Of-Week", "weekday"), ("Day", "day"), ("", ""), ("Hour", "hour"), ("Minute", "minute"), ("Second", "second"), ("", ""), ("Timezone", "zone")];

    // The pattern that has the most of the fields, with patterns for the others after it.
    private string FindParts(Skeleton wanted, int mask)
    {
        if (mask == 0)
        {
            return "";
        }

        const int Both = 1 << Second | 1 << Fraction;
        var (best, missing, _) = FindBest(wanted, mask);
        var pattern = Adjust(best, wanted, false);
        for (var before = 0; missing != 0 && missing != before;)
        {
            if ((missing & Both) == 1 << Fraction && (mask & Both) == Both)
            {
                pattern = Adjust((best.Skeleton, pattern, best.IsGiven), wanted, true);
                missing &= ~(1 << Fraction);
                continue;
            }

            var start = before = missing;
            (best, missing, _) = FindBest(wanted, start);
            var more = Adjust(best, wanted, false);
            var top = 31 - int.LeadingZeroCount(start & ~missing);
            var with = top < 0 ? null : Text($"with/{s_names[top].Pattern}") ?? "{0} {1}";
            pattern = with?.Replace("{0}", "\0").Replace("{1}", more).Replace("{2}", $"'{_locale.Get('r', $"{s_names[top].Name}/l")}'").Replace("\0", pattern) ?? pattern;
        }

        return pattern;
    }

    // Gives the fields of a pattern the lengths that are wanted. 2-digit months are wanted by itself, but languages decide about MMM.
    private string Adjust((Skeleton Skeleton, string Pattern, bool IsGiven) from, Skeleton wanted, bool withFraction) => Map(from.Pattern, (letter, text) =>
    {
        if (KindOf(letter, text.Length) is not { } kind)
        {
            return text;
        }

        if (withFraction && kind.Field == Second)
        {
            return $"{text}{_locale.Get('n', $"{_locale.Get('n', "digits")}/decimal") ?? "."}{new string('S', wanted.Fields[Fraction].Length)}";
        }

        if (wanted.Types[kind.Field] == 0)
        {
            return text;
        }

        var (wantedLetter, length) = wanted.Fields[kind.Field];
        length = wantedLetter == 'E' && length < 3 ? 3 : length;
        if (kind.Field is Minute or Second || kind.Field == Hour && !wanted.WithHour)
        {
            length = text.Length;
        }
        else if (from.IsGiven && wantedLetter != 'c')
        {
            var isNumber = kind.Type > 0;
            length = from.Skeleton.Fields[kind.Field].Length == length || isNumber != wanted.Types[kind.Field] > 0 ? text.Length : length;
        }

        return new(kind.Field is Hour or Month or Weekday or Year ? letter : wantedLetter, length);
    });
}
