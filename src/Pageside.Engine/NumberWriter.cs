using System.Globalization;
using System.Text;

namespace Pageside.Engine;

/// <summary>A part of a text that Intl has made, and what it is, such as integer or currency.</summary>
internal readonly record struct Part(string Type, string Text, string? Source = null);

/// <summary>What Intl.NumberFormat can be told about how numbers are to be written.</summary>
internal sealed record NumberOptions
{
    public string Style { get; init; } = "decimal";
    public string? Currency { get; init; }
    public string CurrencyDisplay { get; init; } = "symbol";
    public string CurrencySign { get; init; } = "standard";
    public string? Unit { get; init; }
    public string UnitDisplay { get; init; } = "short";
    public string Notation { get; init; } = "standard";
    public string CompactDisplay { get; init; } = "short";

    /// <summary>Which numbers that have groups: auto, always, min2 or false.</summary>
    public string Grouping { get; init; } = "auto";

    public string SignDisplay { get; init; } = "auto";
    public Rounding Rounding { get; init; } = new() { MaximumPart = 3 };
}

/// <summary>Writes numbers in the way that is usual in a language.</summary>
internal sealed class NumberWriter
{
    private readonly LocaleTexts _locale;
    private readonly NumberOptions _options;
    private readonly Plurals _plurals;
    private readonly string _digits, _symbols, _patterns;
    private readonly string[] _digitTexts;
    private readonly string _pattern, _minus, _plus, _percent, _decimal, _group;
    private readonly int _firstGroup, _otherGroups, _leastDigits;
    private readonly string _currency = "";
    private readonly int _greatestCompact;
    private readonly bool _isPercent;

    /// <summary>A number that is written: what is around it, from the outside, and the number itself.</summary>
    internal sealed record Written(List<Part> Number, (List<Part> Before, List<Part> After) Affix, (List<Part> Before, List<Part> After) Outer, string Form)
    {
        public List<Part> All => [.. Outer.Before, .. Affix.Before, .. Number, .. Affix.After, .. Outer.After];
    }

    public NumberWriter(LocaleTexts locale, string digits, NumberOptions options, Plurals? plurals = null)
    {
        (_locale, _options, _digits, _plurals) = (locale, options, digits, plurals ?? Plurals.Of(locale));

        // Not all languages say how numbers look with other digits than their own.
        _symbols = locale.Get('n', $"{digits}/decimal") is null ? "latn" : digits;
        _digitTexts = DigitsOf(digits);
        var isMoney = options.Style == "currency";
        _minus = Symbol("minus");
        _plus = Symbol("plus");
        _percent = Symbol("percent");
        _decimal = isMoney && locale.Get('n', $"{_symbols}/money-decimal") is { } point ? point : Symbol("decimal");
        _group = isMoney && locale.Get('n', $"{_symbols}/money-group") is { } group ? group : Symbol("group");
        if (isMoney)
        {
            _currency = options.CurrencyDisplay switch
            {
                "code" => options.Currency!,
                "narrowSymbol" => locale.Get('c', $"{options.Currency}/narrow") ?? locale.Get('c', options.Currency!) ?? options.Currency!,
                _ => locale.Get('c', options.Currency!) ?? options.Currency!,
            };
        }

        _patterns = locale.Get('n', $"{_symbols}/number") is null ? "latn" : _symbols;
        _greatestCompact = options.Notation != "compact" ? 0 : locale.KeysOf('n', $"{_patterns}/{CompactKind}/").Concat(locale.KeysOf('n', $"latn/{CompactKind}/")).Select(k => int.Parse(k.Split('/')[2], CultureInfo.InvariantCulture)).DefaultIfEmpty().Max();
        _isPercent = options.Style == "percent" && options.Notation != "compact" || options is { Style: "unit", Unit: "percent", Notation: not "compact", UnitDisplay: not "long" };
        _pattern = Pattern(_isPercent ? "percentage" : !isMoney || options.CurrencyDisplay == "name" ? "number" : options.CurrencySign == "accounting" ? "accounting" : "standard");
        var number = _pattern.Split(';')[0];
        var (first, last) = (number.IndexOf(','), number.LastIndexOf(','));
        var end = number.IndexOf('.') is >= 0 and var dot ? dot : number.LastIndexOfAny(['0', '#']) + 1;
        (_firstGroup, _otherGroups) = last < 0 ? (0, 0) : (end - last - 1, first == last ? end - last - 1 : last - number.LastIndexOf(',', last - 1) - 1);
        _leastDigits = options.Grouping switch { "always" => 1, "min2" => 2, _ => int.Parse(locale.Get('n', "min") ?? "1", CultureInfo.InvariantCulture) };
        if (options.Grouping == "false")
        {
            _firstGroup = 0;
        }
    }

    public static string[] DigitsOf(string name) => [.. (Locales.Shared($"digits/{name}") ?? "0123456789").EnumerateRunes().Select(r => r.ToString())];

    private string Symbol(string name) => _locale.Get('n', $"{_symbols}/{name}") ?? _locale.Get('n', $"latn/{name}") ?? "";

    private string Pattern(string name) => FindPattern(name) ?? "#,##0.###";

    // The patterns are those of the digits that are used, if there are any, and otherwise those of ordinary digits.
    private string? FindPattern(string name) => _locale.Get('n', $"{_patterns}/{name}") ?? (name.EndsWith("-letters", StringComparison.Ordinal) ? null : _locale.Get('n', $"latn/{name}"));

    private string CompactKind => _options.Style == "currency" && _options.CurrencyDisplay != "name" ? "money" : _options.CompactDisplay;

    public List<Part> Write(Amount amount) => Do(amount).All;

    public string WriteText(Amount amount) => TextOf(Write(amount));

    public static string TextOf(List<Part> parts) => string.Concat(parts.Select(p => p.Text));

    /// <summary>The form of a word that is right for a number, as it is written here.</summary>
    public string FormOf(Amount amount) => Do(amount).Form;

    public Written Do(Amount amount)
    {
        var isMoney = _options.Style == "currency";
        amount = _options.Style == "percent" ? amount.Times(2) : amount;
        var isNumber = !amount.IsNaN && !amount.IsInfinite;
        var (power, rounded, whole, part) = isNumber ? RoundWithPower(amount) : (0, amount, "", "");
        var number = new List<Part>();
        if (!isNumber)
        {
            number.Add(amount.IsNaN ? new("nan", Symbol("nan")) : new("infinity", Symbol("infinity")));
        }
        else
        {
            AddWhole(number, whole);
            if (part != "")
            {
                number.Add(new("decimal", _decimal));
                number.Add(new("fraction", Localize(part)));
            }
        }

        var sign = _options.SignDisplay switch
        {
            "never" => ' ',
            "always" => amount.IsNegative ? '-' : '+',
            "exceptZero" => rounded.IsZero || amount.IsNaN ? ' ' : amount.IsNegative ? '-' : '+',
            "negative" => rounded.IsZero || !amount.IsNegative ? ' ' : '-',
            _ => amount.IsNegative ? '-' : ' ',
        };
        var form = isNumber ? _plurals.Find(whole, part, power) : "other";
        var isNamed = isMoney && _options.CurrencyDisplay == "name";
        var pattern = _pattern;
        if (_options.Notation == "compact" && isNumber && power > 0)
        {
            pattern = FindCompact(rounded.Magnitude + power, _plurals.Find(whole, part), isOne: whole == "1" && part == "")!;
            if (CountZeros(pattern) == 0)
            {
                // A thousand has a name of its own, without a number, in some languages.
                number.Clear();
            }
        }
        else if (_options.Notation is "scientific" or "engineering" && isNumber)
        {
            number.Add(new("exponentSeparator", Symbol("exponent")));
            if (power < 0)
            {
                number.Add(new("exponentMinusSign", _minus));
            }

            number.Add(new("exponentInteger", Localize(Math.Abs(power).ToString(CultureInfo.InvariantCulture))));
        }

        if (isMoney && !isNamed && isNumber && FindPattern($"{(_options.CurrencySign == "accounting" ? "accounting" : "standard")}-letters") is { } withLetters && ReferenceEquals(pattern, _pattern) && IsLetterNear(pattern))
        {
            pattern = withLetters;
        }

        var affix = Affixes(pattern, sign, ReferenceEquals(pattern, _pattern) ? "literal" : "compact", isNumber);
        if (_options.Style == "unit" && !_isPercent && !UnitPattern(form).Contains("{0}"))
        {
            // Two hours is a word of its own in Arabic and Hebrew.
            (number, affix) = ([], ([], []));
        }

        return new(number, affix, isNamed || _options.Style is "unit" or "percent" && !_isPercent ? NameFor(form) : ([], []), form);
    }

    // The currency or the unit, when it is a name that depends on the number.
    private (List<Part>, List<Part>) NameFor(string form)
    {
        if (_options.Style != "currency")
        {
            return Around(UnitPattern(form), Unit == "percent" ? "percentSign" : "unit");
        }

        var name = _locale.Get('c', $"{_options.Currency}/{form}") ?? _locale.Get('c', $"{_options.Currency}/other") ?? _locale.Get('c', $"{_options.Currency}/") ?? _options.Currency!;
        return Around((FindPattern($"named/{form}") ?? FindPattern("named/other") ?? "{0} {1}").Replace("{1}", name), "currency");
    }

    // Rounds a number, and finds the power of ten that is written after it. 999,999 becomes 1 million when it is rounded.
    private (int Power, Amount Rounded, string Whole, string Part) RoundWithPower(Amount amount)
    {
        var power = _options.Notation == "standard" ? 0 : PowerFor(amount.Magnitude);
        var (rounded, whole, part) = _options.Rounding.Write(amount.Times(-power));
        if (_options.Notation != "standard" && !amount.IsZero && !rounded.IsZero && rounded.Magnitude + power > amount.Magnitude && PowerFor(rounded.Magnitude + power) is var other && other != power)
        {
            power = other;
            (rounded, whole, part) = _options.Rounding.Write(amount.Times(-power));
        }

        return (power, rounded, whole, part);
    }

    private int PowerFor(int magnitude)
    {
        if (_options.Notation == "scientific")
        {
            return magnitude;
        }

        if (_options.Notation == "engineering")
        {
            return (int)Math.Floor(magnitude / 3.0) * 3;
        }

        // The pattern for 10,000 is 00K, so 1 K is 1,000.
        return FindCompact(magnitude, "other") is { } pattern && CountZeros(pattern) is var zeros && zeros > 0 ? Math.Min(magnitude, _greatestCompact) + 1 - zeros : 0;
    }

    private static int CountZeros(string pattern) => pattern.Split(';')[0].Count(c => c == '0');

    private string? FindCompact(int magnitude, string form, bool isOne = false)
    {
        magnitude = Math.Min(magnitude, _greatestCompact);
        var kind = CompactKind;
        string? Find(string end) => (isOne ? FindPattern($"{kind}/{magnitude}/1{end}") : null) ?? FindPattern($"{kind}/{magnitude}/{form}{end}") ?? FindPattern($"{kind}/{magnitude}/other{end}");
        var pattern = Find("");
        pattern = pattern is not null && kind == "money" && IsLetterNear(pattern) ? Find("-letters") ?? pattern : pattern;

        // 0 by itself says that it is written as usual.
        return pattern is null or "0" ? null : pattern;
    }

    // Whether the currency has a letter where the number begins or ends.
    private bool IsLetterNear(string pattern)
    {
        var place = pattern.IndexOf('¤');
        return place >= 0 && _currency != "" && (place < pattern.AsSpan().IndexOfAny('0', '#') ? char.IsLetter(_currency[^1]) : char.IsLetter(_currency[0]));
    }

    private string Unit => _options.Style == "percent" ? "percent" : _options.Unit!;

    private string UnitPattern(string form)
    {
        var (unit, width) = (Unit, _options.UnitDisplay[0]);
        string? Find(string name, string end) => _locale.Get('u', $"{name}/{width}/{end}");
        string? FindForm(string name) => Find(name, form) ?? Find(name, "other");
        if (FindForm(unit) is { } pattern)
        {
            return pattern;
        }

        var parts = unit.Split("-per-");
        if (parts.Length == 1)
        {
            return $"{{0}} {unit}";
        }

        var first = FindForm(parts[0]) ?? $"{{0}} {parts[0]}";
        return Find(parts[1], "per") is { } per ? per.Replace("{0}", first)
            : (_locale.Get('u', $"per/{width}") ?? "{0}/{1}").Replace("{0}", first).Replace("{1}", (Find(parts[1], "one") ?? Find(parts[1], "other") ?? parts[1]).Replace("{0}", "").Trim(' ', '\u00a0', '\u202f'));
    }

    private string Localize(string digits) => _digits == "latn" ? digits : string.Concat(digits.Select(d => _digitTexts[d - '0']));

    private void AddWhole(List<Part> parts, string digits)
    {
        if (_firstGroup <= 0 || digits.Length < _firstGroup + _leastDigits)
        {
            parts.Add(new("integer", Localize(digits)));
            return;
        }

        var ends = new List<int>();
        for (var end = digits.Length - _firstGroup; end > 0; end -= _otherGroups)
        {
            ends.Add(end);
        }

        var start = 0;
        for (var i = ends.Count - 1; i >= 0; i--)
        {
            parts.Add(new("integer", Localize(digits[start..ends[i]])));
            parts.Add(new("group", _group));
            start = ends[i];
        }

        parts.Add(new("integer", Localize(digits[start..])));
    }

    // What a pattern has before and after the number, with the right sign.
    private (List<Part>, List<Part>) Affixes(string pattern, char sign, string type, bool hasDigits)
    {
        var both = SplitPattern(pattern);
        var positive = both[0];
        var negative = both.Count > 1 ? both[1] : null;
        var isPlus = sign == '+' && !positive.Contains('+');
        string before, after;
        if (negative is not null && (sign == '-' || isPlus && negative.Contains('-')))
        {
            (before, after) = CutPattern(negative);
        }
        else
        {
            (before, after) = CutPattern(positive);
            before = sign == ' ' ? before : "-" + before;
        }

        return (Read(before, isBefore: true), Read(after, isBefore: false));

        List<Part> Read(string text, bool isBefore)
        {
            var parts = new List<Part>();
            var literal = new StringBuilder();
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\'')
                {
                    var end = text.IndexOf('\'', i + 1);
                    literal.Append(end == i + 1 ? "'" : text.AsSpan(i + 1, end - i - 1));
                    i = end;
                }
                else if (text[i] is '-' or '+' or '%' or '¤')
                {
                    AddLiteral(parts, literal, type);
                    if (text[i] == '¤')
                    {
                        AddCurrency(parts, isBefore, hasDigits && (isBefore ? i == text.Length - 1 : i == 0));
                    }
                    else
                    {
                        AddSign(parts, text[i] == '%' ? new("percentSign", _percent) : text[i] == '+' || isPlus ? new("plusSign", _plus) : new("minusSign", _minus));
                    }
                }
                else
                {
                    literal.Append(text[i]);
                }
            }

            AddLiteral(parts, literal, type);
            return parts;
        }
    }

    // A sign can have marks around it, for texts that are written from right to left. They aren't a part of it.
    private static void AddSign(List<Part> parts, Part sign)
    {
        ReadOnlySpan<char> marks = ['\u061c', '\u200e', '\u200f'];
        var start = sign.Text.AsSpan().IndexOfAnyExcept(marks);
        var end = sign.Text.AsSpan().LastIndexOfAnyExcept(marks) + 1;
        if (start < 0)
        {
            return;
        }

        foreach (var part in (ReadOnlySpan<Part>)[new("literal", sign.Text[..start]), sign with { Text = sign.Text[start..end] }, new("literal", sign.Text[end..])])
        {
            if (part.Text != "")
            {
                parts.Add(part);
            }
        }
    }

    // There is a space between a number and a currency that isn't a sign, such as SEK.
    private void AddCurrency(List<Part> parts, bool isBefore, bool isNear)
    {
        var isSpaced = isNear && _currency != "" && IsWord(isBefore ? _currency[^1] : _currency[0]);
        if (isSpaced && !isBefore)
        {
            parts.Add(new("literal", "\u00a0"));
        }

        parts.Add(new("currency", _currency));
        if (isSpaced && isBefore)
        {
            parts.Add(new("literal", "\u00a0"));
        }

        static bool IsWord(char c) => !char.IsSymbol(c) && !char.IsSeparator(c);
    }

    // Spaces beside a word aren't a part of it.
    private static void AddLiteral(List<Part> parts, StringBuilder literal, string type)
    {
        var text = literal.ToString();
        literal.Clear();
        var word = text.Trim(' ', '\u00a0', '\u202f');
        var start = word == "" || type == "literal" ? text.Length : text.IndexOf(word, StringComparison.Ordinal);
        foreach (var (kind, piece) in (ReadOnlySpan<(string, string)>)[("literal", text[..start]), (type, start == text.Length ? "" : word), ("literal", start == text.Length ? "" : text[(start + word.Length)..])])
        {
            if (piece != "")
            {
                parts.Add(new(kind, piece));
            }
        }
    }

    // What is around {0} in a pattern.
    private static (List<Part>, List<Part>) Around(string pattern, string type)
    {
        var (before, after) = (new List<Part>(), new List<Part>());
        var place = pattern.IndexOf("{0}", StringComparison.Ordinal);
        AddLiteral(before, new(place < 0 ? pattern : pattern[..place]), type);
        AddLiteral(after, new(place < 0 ? "" : pattern[(place + 3)..]), type);
        return (before, after);
    }

    // The patterns for numbers that are more and less than 0. A semicolon inside quotes doesn't count.
    private static List<string> SplitPattern(string pattern)
    {
        var isQuoted = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            isQuoted ^= pattern[i] == '\'';
            if (pattern[i] == ';' && !isQuoted)
            {
                return [pattern[..i], pattern[(i + 1)..]];
            }
        }

        return [pattern];
    }

    private static (string Before, string After) CutPattern(string pattern)
    {
        var (start, end, isQuoted) = (-1, -1, false);
        for (var i = 0; i < pattern.Length; i++)
        {
            isQuoted ^= pattern[i] == '\'';
            if (!isQuoted && pattern[i] is '0' or '#')
            {
                (start, end) = (start < 0 ? i : start, i + 1);
            }
        }

        return start < 0 ? (pattern, "") : (pattern[..start], pattern[end..]);
    }

    /// <summary>Writes a range, such as 3–5 km. What both numbers have around them is only written once, if it is a word.</summary>
    public List<Part> WriteRange(Amount from, Amount to)
    {
        var (first, last) = (Do(from), Do(to));
        if (TextOf(first.All) == TextOf(last.All))
        {
            var about = Symbol("about");
            return [new("approximatelySign", about, "shared"), .. first.All.Select(p => p with { Source = "shared" })];
        }

        static bool IsSame((List<Part>, List<Part>) a, (List<Part>, List<Part>) b) => TextOf([.. a.Item1, new("", "\0"), .. a.Item2]) == TextOf([.. b.Item1, new("", "\0"), .. b.Item2]);
        static int Length((List<Part>, List<Part>) a) => TextOf([.. a.Item1, .. a.Item2]).EnumerateRunes().Count();
        if (Length(first.Outer) > 0)
        {
            // The form of the word depends on both numbers.
            first = first with { Outer = NameFor(_plurals.FindRange(first.Form, last.Form)) };
        }

        var affix = IsSame(first.Affix, last.Affix) && Length(first.Affix) > 1;
        List<Part> start = [.. affix ? [] : first.Affix.Before, .. first.Number, .. affix ? [] : first.Affix.After];
        List<Part> end = [.. affix ? [] : last.Affix.Before, .. last.Number, .. affix ? [] : last.Affix.After];
        var isSpaced = !affix && Length(first.Affix) > 0 || _options.Notation is "scientific" or "engineering";
        var between = (FindPattern("range") ?? "{0}–{1}").Replace("{0}", "").Replace("{1}", "");
        between = isSpaced ? (char.IsWhiteSpace(between[0]) ? "" : " ") + between + (char.IsWhiteSpace(between[^1]) ? "" : " ") : between;
        List<Part> beforeBoth = [.. first.Outer.Before, .. affix ? first.Affix.Before : []], afterBoth = [.. affix ? first.Affix.After : [], .. first.Outer.After];
        return [.. From(beforeBoth, "shared"), .. From(start, "startRange"), new("literal", between, "shared"), .. From(end, "endRange"), .. From(afterBoth, "shared")];

        static IEnumerable<Part> From(List<Part> parts, string source) => parts.Select(p => p with { Source = source });
    }

    public (string From, string To) FormsOf(Amount from, Amount to) => (Do(from).Form, Do(to).Form);
}
