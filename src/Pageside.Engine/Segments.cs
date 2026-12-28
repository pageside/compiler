using System.Globalization;
using System.Text;

namespace Pageside.Engine;

/// <summary>
/// Finds the characters, words or sentences in a text, as https://unicode.org/reports/tr29/ says. Browsers have dictionaries for languages that don't have spaces
/// between words. Here Chinese and Japanese words are where the kind of letters changes, and Thai isn't split.
/// </summary>
internal sealed class Segments
{
    private enum Kind { Other, NewLine, Return, Feed, Space, Extend, Joiner, Letter, Hebrew, Number, Katakana, Hiragana, Han, Complex, Underscore, MidLetter, MidNumber, MidBoth, SingleQuote, DoubleQuote, Region, Emoji, Lower, Upper, Stop, End, Close, Continue }

    private readonly record struct Token(int Start, Kind Kind, bool IsAfterJoiner);

    private Segments(string text, string granularity) => (Text, Granularity) = (text, granularity);

    public string Text { get; }

    public string Granularity { get; }

    /// <summary>Where each of them begins.</summary>
    public List<int> Starts { get; } = [];

    public static Segments Of(string text, string granularity)
    {
        var segments = new Segments(text, granularity);
        if (granularity == "grapheme")
        {
            for (var i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text, i))
            {
                segments.Starts.Add(i);
            }
        }
        else if (text != "")
        {
            segments.Find(granularity == "word");
        }

        return segments;
    }

    private void Find(bool isWord)
    {
        var tokens = new List<Token>();
        var last = Kind.Other;
        for (var i = 0; i < Text.Length;)
        {
            var isWhole = Rune.TryGetRuneAt(Text, i, out var rune);
            var kind = !isWhole ? Kind.Other : isWord ? WordKind(rune) : SentenceKind(rune);

            // Accents and invisible characters belong to what is before them.
            if (tokens.Count == 0 || kind is not (Kind.Extend or Kind.Joiner) || tokens[^1].Kind is Kind.NewLine or Kind.Return or Kind.Feed)
            {
                tokens.Add(new(i, kind, last == Kind.Joiner));
            }

            last = kind;
            i += isWhole ? rune.Utf16SequenceLength : 1;
        }

        Starts.Add(0);
        for (var i = 1; i < tokens.Count; i++)
        {
            if (isWord ? IsWordStart(tokens, i) : IsSentenceStart(tokens, i))
            {
                Starts.Add(tokens[i].Start);
            }
        }
    }

    private static bool IsLetter(Kind kind) => kind is Kind.Letter or Kind.Hebrew;

    private static bool IsWordStart(List<Token> tokens, int i)
    {
        var (last, kind) = (tokens[i - 1].Kind, tokens[i].Kind);
        Kind At(int index) => index >= 0 && index < tokens.Count ? tokens[index].Kind : Kind.Other;
        if (last is Kind.Return or Kind.Feed or Kind.NewLine || kind is Kind.Return or Kind.Feed or Kind.NewLine)
        {
            return last != Kind.Return || kind != Kind.Feed;
        }

        if (kind == Kind.Emoji && tokens[i].IsAfterJoiner || last == Kind.Space && kind == Kind.Space)
        {
            return false;
        }

        if (last == Kind.Region && kind == Kind.Region)
        {
            // Two of them are a flag.
            var count = 0;
            while (At(i - 1 - count) == Kind.Region)
            {
                count++;
            }

            return count % 2 == 0;
        }

        var isInWord = IsLetter(last) && (IsLetter(kind) || kind is Kind.MidLetter or Kind.MidBoth or Kind.SingleQuote && IsLetter(At(i + 1)));
        isInWord |= IsLetter(kind) && last is Kind.MidLetter or Kind.MidBoth or Kind.SingleQuote && IsLetter(At(i - 2));
        isInWord |= last == Kind.Hebrew && (kind == Kind.SingleQuote || kind == Kind.DoubleQuote && At(i + 1) == Kind.Hebrew) || kind == Kind.Hebrew && last == Kind.DoubleQuote && At(i - 2) == Kind.Hebrew;
        isInWord |= (last == Kind.Number || IsLetter(last)) && kind == Kind.Number || last == Kind.Number && IsLetter(kind);
        isInWord |= last == Kind.Number && kind is Kind.MidNumber or Kind.MidBoth or Kind.SingleQuote && At(i + 1) == Kind.Number
            || kind == Kind.Number && last is Kind.MidNumber or Kind.MidBoth or Kind.SingleQuote && At(i - 2) == Kind.Number;
        isInWord |= last == kind && kind is Kind.Katakana or Kind.Hiragana or Kind.Han or Kind.Complex or Kind.Underscore;
        isInWord |= kind == Kind.Underscore && (IsLetter(last) || last is Kind.Number or Kind.Katakana) || last == Kind.Underscore && (IsLetter(kind) || kind is Kind.Number or Kind.Katakana);
        return !isInWord;
    }

    private static Kind WordKind(Rune rune)
    {
        var value = rune.Value;
        switch (value)
        {
            case '\r': return Kind.Return;
            case '\n': return Kind.Feed;
            case '\v' or '\f' or 0x85 or 0x2028 or 0x2029: return Kind.NewLine;
            case 0x200d: return Kind.Joiner;
            case '\'': return Kind.SingleQuote;
            case '"': return Kind.DoubleQuote;
            case '.' or 0x2018 or 0x2019 or 0x2024 or 0xfe52 or 0xff07 or 0xff0e: return Kind.MidBoth;
            case ':' or 0xb7 or 0x387 or 0x55f or 0x5f4 or 0x2027 or 0xfe13 or 0xfe55 or 0xff1a: return Kind.MidLetter;
            case ',' or ';' or 0x37e or 0x589 or 0x60c or 0x60d or 0x66c or 0x7f8 or 0x2044 or 0xfe10 or 0xfe14 or 0xfe50 or 0xfe54 or 0xff0c or 0xff1b: return Kind.MidNumber;
            case >= 0x1f1e6 and <= 0x1f1ff: return Kind.Region;
            case >= 0x1f3fb and <= 0x1f3ff: return Kind.Extend;
            case 0xa0 or 0x2007 or 0x200b: return Kind.Other;
            case 0x202f: return Kind.Underscore;
            case >= 0x30a1 and <= 0x30fa or >= 0x30fc and <= 0x30ff or >= 0x31f0 and <= 0x31ff or >= 0xff66 and <= 0xff9d or >= 0x32d0 and <= 0x32fe: return Kind.Katakana;
            case >= 0x3041 and <= 0x309f: return Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark ? Kind.Extend : Kind.Hiragana;
            case 0x3005 or 0x3007 or >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x3ffff: return Kind.Han;
            case >= 0xe00 and <= 0xeff or >= 0x1000 and <= 0x109f or >= 0x1780 and <= 0x17ff: return Rune.IsDigit(rune) ? Kind.Number : Rune.IsPunctuation(rune) ? Kind.Other : Kind.Complex;
            case >= 0x5d0 and <= 0x5f2 or >= 0xfb1d and <= 0xfb4f: return Rune.IsLetter(rune) ? Kind.Hebrew : Kind.Extend;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber => Kind.Letter,
            UnicodeCategory.DecimalDigitNumber => Kind.Number,
            UnicodeCategory.ConnectorPunctuation => Kind.Underscore,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format => Kind.Extend,
            UnicodeCategory.SpaceSeparator => Kind.Space,
            UnicodeCategory.OtherSymbol => Kind.Emoji,
            _ => Kind.Other,
        };
    }

    private static bool IsSentenceStart(List<Token> tokens, int i)
    {
        Kind At(int index) => index >= 0 && index < tokens.Count ? tokens[index].Kind : Kind.Other;
        var kind = tokens[i].Kind;
        if (At(i - 1) is Kind.NewLine or Kind.Feed || At(i - 1) == Kind.Return)
        {
            return At(i - 1) != Kind.Return || kind != Kind.Feed;
        }

        // What ends a sentence can have quotes and spaces after it.
        var (end, hasSpace, hasClose) = (i - 1, false, false);
        for (; At(end) == Kind.Space; end--)
        {
            hasSpace = true;
        }

        for (; At(end) == Kind.Close; end--)
        {
            hasClose = true;
        }

        if (end < 0 || At(end) is not (Kind.Stop or Kind.End))
        {
            return false;
        }

        if (kind is Kind.Continue or Kind.Stop or Kind.End or Kind.Space or Kind.NewLine or Kind.Return or Kind.Feed || !hasSpace && kind == Kind.Close)
        {
            return false;
        }

        if (At(end) == Kind.End)
        {
            return true;
        }

        if (!hasSpace && !hasClose && (kind == Kind.Number || kind == Kind.Upper && At(end - 1) is Kind.Upper or Kind.Lower))
        {
            return false;
        }

        // A small letter goes on with the sentence, as after "e.g. ".
        while (i < tokens.Count && At(i) is not (Kind.Letter or Kind.Upper or Kind.Lower or Kind.NewLine or Kind.Return or Kind.Feed or Kind.Stop or Kind.End))
        {
            i++;
        }

        return At(i) != Kind.Lower;
    }

    private static Kind SentenceKind(Rune rune)
    {
        switch (rune.Value)
        {
            case '\r': return Kind.Return;
            case '\n': return Kind.Feed;
            case 0x85 or 0x2028 or 0x2029: return Kind.NewLine;
            case '.' or 0x2024 or 0xfe52 or 0xff0e: return Kind.Stop;
            case '!' or '?' or 0x589 or >= 0x61d and <= 0x61f or 0x6d4 or >= 0x700 and <= 0x702 or 0x964 or 0x965 or 0x104a or 0x104b or 0x1362 or 0x1367 or 0x1368 or 0x17d4 or 0x17d5 or 0x203c or 0x203d or >= 0x2047 and <= 0x2049
                or 0x3002 or 0xfe56 or 0xfe57 or 0xff01 or 0xff1f or 0xff61: return Kind.End;
            case ',' or '-' or ':' or ';' or 0x37e or 0x55d or 0x60c or 0x60d or 0x7f8 or 0x2013 or 0x2014 or 0x3001 or 0xfe10 or 0xfe11 or 0xfe13 or 0xfe50 or 0xfe51 or 0xfe55 or 0xff0c or 0xff0d or 0xff1a or 0xff64: return Kind.Continue;
            case '"' or '\'': return Kind.Close;
        }

        return Rune.IsWhiteSpace(rune) ? Kind.Space : Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.LowercaseLetter => Kind.Lower,
            UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter => Kind.Upper,
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber => Kind.Letter,
            UnicodeCategory.DecimalDigitNumber => Kind.Number,
            UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation => Kind.Close,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format => Kind.Extend,
            _ => Kind.Other,
        };
    }
}
