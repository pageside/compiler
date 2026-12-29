using System.Globalization;

namespace Pageside.Compiler;

/// <summary>Writes CSS in a shorter way that means the same.</summary>
internal static class CssMinifier
{
    // Colors with names that are longer than their numbers, and the other way around.
    private static readonly Dictionary<string, string> s_longNames = new()
    {
        ["transparent"] = "0000",
        ["black"] = "000", ["white"] = "fff", ["fuchsia"] = "f0f", ["yellow"] = "ff0", ["aliceblue"] = "f0f8ff", ["antiquewhite"] = "faebd7",
        ["aquamarine"] = "7fffd4", ["blanchedalmond"] = "ffebcd", ["blueviolet"] = "8a2be2", ["burlywood"] = "deb887", ["cadetblue"] = "5f9ea0",
        ["chartreuse"] = "7fff00", ["chocolate"] = "d2691e", ["cornflowerblue"] = "6495ed", ["cornsilk"] = "fff8dc", ["darkblue"] = "00008b",
        ["darkcyan"] = "008b8b", ["darkgoldenrod"] = "b8860b", ["darkgray"] = "a9a9a9", ["darkgreen"] = "006400", ["darkgrey"] = "a9a9a9",
        ["darkkhaki"] = "bdb76b", ["darkmagenta"] = "8b008b", ["darkolivegreen"] = "556b2f", ["darkorange"] = "ff8c00", ["darkorchid"] = "9932cc",
        ["darksalmon"] = "e9967a", ["darkseagreen"] = "8fbc8f", ["darkslateblue"] = "483d8b", ["darkslategray"] = "2f4f4f",
        ["darkslategrey"] = "2f4f4f", ["darkturquoise"] = "00ced1", ["darkviolet"] = "9400d3", ["deeppink"] = "ff1493", ["deepskyblue"] = "00bfff",
        ["dodgerblue"] = "1e90ff", ["firebrick"] = "b22222", ["floralwhite"] = "fffaf0", ["forestgreen"] = "228b22", ["gainsboro"] = "dcdcdc",
        ["ghostwhite"] = "f8f8ff", ["goldenrod"] = "daa520", ["greenyellow"] = "adff2f", ["honeydew"] = "f0fff0", ["indianred"] = "cd5c5c",
        ["lavender"] = "e6e6fa", ["lavenderblush"] = "fff0f5", ["lawngreen"] = "7cfc00", ["lemonchiffon"] = "fffacd", ["lightblue"] = "add8e6",
        ["lightcoral"] = "f08080", ["lightcyan"] = "e0ffff", ["lightgoldenrodyellow"] = "fafad2", ["lightgray"] = "d3d3d3", ["lightgreen"] = "90ee90",
        ["lightgrey"] = "d3d3d3", ["lightpink"] = "ffb6c1", ["lightsalmon"] = "ffa07a", ["lightseagreen"] = "20b2aa", ["lightskyblue"] = "87cefa",
        ["lightslategray"] = "789", ["lightslategrey"] = "789", ["lightsteelblue"] = "b0c4de", ["lightyellow"] = "ffffe0", ["limegreen"] = "32cd32",
        ["mediumaquamarine"] = "66cdaa", ["mediumblue"] = "0000cd", ["mediumorchid"] = "ba55d3", ["mediumpurple"] = "9370db",
        ["mediumseagreen"] = "3cb371", ["mediumslateblue"] = "7b68ee", ["mediumspringgreen"] = "00fa9a", ["mediumturquoise"] = "48d1cc",
        ["mediumvioletred"] = "c71585", ["midnightblue"] = "191970", ["mintcream"] = "f5fffa", ["mistyrose"] = "ffe4e1", ["moccasin"] = "ffe4b5",
        ["navajowhite"] = "ffdead", ["olivedrab"] = "6b8e23", ["orangered"] = "ff4500", ["palegoldenrod"] = "eee8aa", ["palegreen"] = "98fb98",
        ["paleturquoise"] = "afeeee", ["palevioletred"] = "db7093", ["papayawhip"] = "ffefd5", ["peachpuff"] = "ffdab9", ["powderblue"] = "b0e0e6",
        ["rosybrown"] = "bc8f8f", ["royalblue"] = "4169e1", ["saddlebrown"] = "8b4513", ["sandybrown"] = "f4a460", ["seagreen"] = "2e8b57",
        ["seashell"] = "fff5ee", ["slateblue"] = "6a5acd", ["slategray"] = "708090", ["slategrey"] = "708090", ["springgreen"] = "00ff7f",
        ["steelblue"] = "4682b4", ["turquoise"] = "40e0d0", ["whitesmoke"] = "f5f5f5", ["yellowgreen"] = "9acd32", ["rebeccapurple"] = "639",
    };

    private static readonly Dictionary<string, string> s_shortNames = new()
    {
        ["800000"] = "maroon", ["800080"] = "purple", ["808000"] = "olive", ["808080"] = "gray", ["c0c0c0"] = "silver", ["f00"] = "red",
        ["008000"] = "green", ["000080"] = "navy", ["008080"] = "teal", ["ffa500"] = "orange", ["f0ffff"] = "azure", ["f5f5dc"] = "beige",
        ["ffe4c4"] = "bisque", ["a52a2a"] = "brown", ["ff7f50"] = "coral", ["ffd700"] = "gold", ["4b0082"] = "indigo", ["fffff0"] = "ivory",
        ["f0e68c"] = "khaki", ["faf0e6"] = "linen", ["da70d6"] = "orchid", ["cd853f"] = "peru", ["ffc0cb"] = "pink", ["dda0dd"] = "plum",
        ["fa8072"] = "salmon", ["a0522d"] = "sienna", ["fffafa"] = "snow", ["d2b48c"] = "tan", ["ff6347"] = "tomato", ["ee82ee"] = "violet",
        ["f5deb3"] = "wheat",
    };

    // 0px can be 0 in these.
    private static readonly HashSet<string> s_functionsWithLengths = new(StringComparer.OrdinalIgnoreCase)
    {
        "translate", "translateX", "translateY", "translateZ", "translate3d", "drop-shadow", "blur", "inset", "circle", "ellipse", "polygon", "minmax", "fit-content", "repeat",
        "linear-gradient", "radial-gradient", "conic-gradient", "repeating-linear-gradient", "repeating-radial-gradient", "repeating-conic-gradient",
    };

    private static readonly HashSet<string> s_lengths = new(StringComparer.OrdinalIgnoreCase)
    {
        "px", "em", "rem", "ex", "ch", "lh", "rlh", "cm", "mm", "q", "in", "pt", "pc", "vw", "vh", "vi", "vb", "vmin", "vmax", "svw", "svh", "lvw", "lvh", "dvw", "dvh",
        "cqw", "cqh", "cqi", "cqb", "cqmin", "cqmax",
    };

    private static readonly HashSet<string> s_genericFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        "serif", "sans-serif", "cursive", "fantasy", "monospace", "system-ui", "emoji", "math", "fangsong", "ui-serif", "ui-sans-serif", "ui-monospace", "ui-rounded",
        "inherit", "initial", "unset", "revert", "revert-layer", "default",
    };

    // All browsers that the CSS is written for know these, so a list of selectors with them isn't thrown away.
    private static readonly HashSet<string> s_knownPseudo = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "after", "before", "checked", "disabled", "empty", "enabled", "first-child", "first-letter", "first-line", "first-of-type", "focus", "focus-visible",
        "focus-within", "hover", "indeterminate", "invalid", "is", "lang", "last-child", "last-of-type", "link", "not", "nth-child", "nth-last-child", "nth-last-of-type",
        "nth-of-type", "only-child", "only-of-type", "optional", "placeholder-shown", "required", "root", "target", "valid", "visited", "where",
    };

    private static readonly (string Name, string[] Sides)[] s_boxes =
    [
        ("margin", ["margin-top", "margin-right", "margin-bottom", "margin-left"]),
        ("padding", ["padding-top", "padding-right", "padding-bottom", "padding-left"]),
        ("inset", ["top", "right", "bottom", "left"]),
        ("border-radius", ["border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius", "border-bottom-left-radius"]),
    ];

    public static bool IsMath(string function) => function.ToLowerInvariant() is "calc" or "min" or "max" or "clamp" or "round" or "mod" or "rem" or "abs" or "sign" or "pow"
        or "sqrt" or "hypot" or "log" or "exp" or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2" or "-webkit-calc" or "-moz-calc" or "calc-size";

    public static List<CssNode> Minify(List<CssNode> nodes)
    {
        var result = new List<CssNode>();
        CssRule? last = null;
        foreach (var node in nodes)
        {
            switch (node)
            {
                case CssRule rule:
                    rule.Selectors.ForEach(Minify);
                    rule.Selectors = [.. rule.Selectors.DistinctBy(CssPrinter.TextOf)];
                    rule.Items = MinifyItems(rule.Items);
                    if (rule.Items.Count == 0)
                    {
                        continue;
                    }

                    if (last is not null && HaveSameSelectors(last, rule))
                    {
                        last.Items = MinifyItems([.. last.Items, .. rule.Items]);
                        continue;
                    }

                    if (last is not null && last.Selectors.TrueForAll(IsKnown) && rule.Selectors.TrueForAll(IsKnown) && CssPrinter.TextOf(last.Items) == CssPrinter.TextOf(rule.Items))
                    {
                        last.Selectors = [.. last.Selectors.Concat(rule.Selectors).DistinctBy(CssPrinter.TextOf)];
                        continue;
                    }

                    last = rule;
                    break;
                case CssAtRule at:
                    last = null;
                    if (at.Name.EndsWith("keyframes", StringComparison.Ordinal))
                    {
                        MinifyKeyframes(at);
                    }
                    else if (at.Items is not null)
                    {
                        at.Items = at.Items.Exists(i => i is CssDeclaration) ? MinifyItems(at.Items) : Minify(at.Items);
                        if (at.Items.Count == 0 && at.Name is "media" or "supports" or "container" or "starting-style" or "font-face")
                        {
                            continue;
                        }
                    }

                    if (at.Name == "media")
                    {
                        at.Prelude.ForEach(MinifyCondition);
                    }

                    break;
            }

            result.Add(node);
        }

        // What comes last counts, so the same thing before it does nothing. The order of layers comes from the first of them.
        var seen = new HashSet<string>();
        for (var i = result.Count - 1; i >= 0; i--)
        {
            if (result[i] is CssRule or CssAtRule { Name: "media" or "supports" or "container" or "font-face" or "keyframes" } && !seen.Add(CssPrinter.TextOf([result[i]])) && !HasLayer(result[i]))
            {
                result.RemoveAt(i);
            }
        }

        return result;

        static bool HasLayer(CssNode node) => node is CssAtRule { Items: { } items } at && (at.Name == "layer" || items.Exists(HasLayer));

        static bool HaveSameSelectors(CssRule a, CssRule b) => a.Selectors.Count == b.Selectors.Count && a.Selectors.Zip(b.Selectors).All(s => CssPrinter.TextOf(s.First) == CssPrinter.TextOf(s.Second));
    }

    /// <summary>Whether all browsers understand the selector. One that they don't understand makes the whole rule disappear.</summary>
    private static bool IsKnown(Selector selector)
    {
        return selector.Parts.TrueForAll(p => p.Nesting == 0 && !p.Type.Exists(t => t.Kind == C.Percentage) && IsKnownList(p.Rest));

        static bool IsKnownList(List<CssToken> tokens)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Kind == C.Raw || tokens[i].Items is not null && !IsKnownList(tokens[i].Items!)
                    || tokens[i].Kind == C.Colon && i + 1 < tokens.Count && tokens[i + 1].Kind != C.Colon && !s_knownPseudo.Contains(tokens[i + 1].Text))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static void Minify(Selector selector)
    {
        for (var i = 0; i < selector.Parts.Count; i++)
        {
            var part = selector.Parts[i];
            // *.a is the same as .a. The rule that this one was inside can have the same list, and be only *.
            if (part.Type is [{ Kind: C.Delim, Text: "*" }] && part.Rest is [{ Kind: not C.Raw }, ..])
            {
                selector.Parts[i] = part with { Type = [] };
            }

            Minify(part.Rest);
        }

        static void Minify(List<CssToken> tokens)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Kind == C.Colon && i + 2 < tokens.Count && tokens[i + 1].Kind == C.Colon && tokens[i + 2] is { Kind: C.Ident, Text: "before" or "after" or "first-line" or "first-letter" })
                {
                    tokens.RemoveAt(i + 1);
                }
                else if (token.Kind == C.Brackets)
                {
                    token.Items!.Where(t => t.Kind == C.String && CssPrinter.IsIdent(t.Text)).ToList().ForEach(t => t.Kind = C.Ident);
                }
                else if (token.Kind == C.Function && token.Text.StartsWith("nth-", StringComparison.OrdinalIgnoreCase))
                {
                    MinifyNth(token.Items!);
                }
                else if (token.Items is not null)
                {
                    Minify(token.Items);
                }
            }
        }
    }

    /// <summary>2n + 1 is odd, and even is 2n.</summary>
    private static void MinifyNth(List<CssToken> items)
    {
        var of = items.FindIndex(t => t.Is(C.Ident, "of"));
        for (var i = 1; i < (of < 0 ? items.Count : of); i++)
        {
            items[i].HasSpace = false;
        }

        switch (items)
        {
            case [{ Kind: C.Ident } even, ..] when even.Is(C.Ident, "even"):
                items[0] = new(C.Dimension, "2") { Unit = "n" };
                break;
            case [{ Kind: C.Dimension, Text: "2", Unit: "n" or "N" }, { Kind: C.Delim, Text: "+" }, { Kind: C.Number, Text: "1" }, ..]:
                items.RemoveRange(1, 2);
                items[0] = new(C.Ident, "odd");
                break;
            case [{ Kind: C.Dimension, Text: "2", Unit: "n" or "N" }, { Kind: C.Number, Text: "+1" }, ..]:
                items.RemoveAt(1);
                items[0] = new(C.Ident, "odd");
                break;
        }
    }

    private static void MinifyKeyframes(CssAtRule at)
    {
        foreach (var rule in at.Items!.OfType<CssRule>())
        {
            var tokens = rule.Selectors[0].Parts[0].Type;
            for (var i = 0; i < tokens.Count; i++)
            {
                tokens[i] = tokens[i].Is(C.Ident, "from") ? new(C.Percentage, "0") : tokens[i] is { Kind: C.Percentage, Text: "100" } ? new(C.Ident, "to") : tokens[i];
            }

            rule.Items = MinifyItems(rule.Items);
        }
    }

    private static void MinifyCondition(CssToken token)
    {
        token.Text = token.Kind is C.Dimension or C.Number ? Number(token.Text) : token.Text;
        token.Items?.ForEach(MinifyCondition);
    }

    // Properties

    private static List<CssNode> MinifyItems(List<CssNode> items)
    {
        foreach (var declaration in items.OfType<CssDeclaration>())
        {
            Minify(declaration);
        }

        if (items.Exists(i => i is not CssDeclaration))
        {
            // Rules inside others, when they stay there.
            items = Minify(items);
        }

        foreach (var (name, sides) in s_boxes)
        {
            Collapse(items, name, sides);
        }

        // The same thing again
        var seen = new HashSet<string>();
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is CssDeclaration && !seen.Add(CssPrinter.TextOf([items[i]])))
            {
                items.RemoveAt(i);
            }
        }

        return items;
    }

    private static void Minify(CssDeclaration declaration)
    {
        var (name, value) = (declaration.Name, declaration.Value);
        if (declaration.IsCustom || name is "unicode-range" or "filter" or "-ms-filter" && value.Exists(t => t.Kind == C.Colon))
        {
            // Nobody knows what it is used for.
            return;
        }

        var hasColors = name.Contains("color", StringComparison.Ordinal) || name.StartsWith("background", StringComparison.Ordinal) || name.StartsWith("border", StringComparison.Ordinal)
            || name.StartsWith("outline", StringComparison.Ordinal) || name.StartsWith("text-decoration", StringComparison.Ordinal) || name.StartsWith("mask", StringComparison.Ordinal)
            || name is "fill" or "stroke" or "box-shadow" or "text-shadow" or "column-rule" or "text-emphasis" or "filter" or "backdrop-filter" or "-webkit-backdrop-filter";
        MinifyValues(value, hasColors, canDropUnits: !name.StartsWith("flex", StringComparison.Ordinal) && name != "zoom");
        switch (name)
        {
            case "font-weight" when value is [{ Kind: C.Ident } weight]:
                value[0] = weight.Is(C.Ident, "bold") ? new(C.Number, "700") : weight.Is(C.Ident, "normal") ? new(C.Number, "400") : weight;
                break;
            case "font-family":
                for (var i = 0; i < value.Count; i++)
                {
                    if (value[i].Kind == C.String && value[i].Text.Split(' ') is var words && Array.TrueForAll(words, w => CssPrinter.IsIdent(w) && !s_genericFonts.Contains(w)))
                    {
                        var isFirst = value[i].HasSpace;
                        value.RemoveAt(i);
                        value.InsertRange(i, words.Select((w, n) => new CssToken(C.Ident, w) { HasSpace = n > 0 || isFirst }));
                        i += words.Length - 1;
                    }
                }

                break;
            case "margin" or "padding" or "inset" or "border-width" or "border-style" or "border-color" when !value.Exists(t => t.Kind is C.Comma or C.Delim || HasVariable(t)):
                declaration.Value = Box(value);
                break;
            case "border-radius" when !value.Exists(t => t.Kind is C.Comma or C.Delim || HasVariable(t)):
                declaration.Value = Box(value);
                break;
        }
    }

    private static bool HasVariable(CssToken token) => token.Kind == C.Function && (token.Is(C.Function, "var") || token.Is(C.Function, "env") || token.Is(C.Function, "attr") || token.Text.StartsWith("--", StringComparison.Ordinal))
        || token.Kind is C.Raw || token.Items?.Exists(HasVariable) == true;

    private static void MinifyValues(List<CssToken> tokens, bool hasColors, bool canDropUnits)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case C.Number or C.Percentage:
                    token.Text = Number(token.Text);
                    break;
                case C.Dimension:
                    token.Text = Number(token.Text);
                    if (token.Text == "0" && canDropUnits && s_lengths.Contains(token.Unit))
                    {
                        (token.Kind, token.Unit) = (C.Number, "");
                    }
                    else if (token.Unit.Equals("ms", StringComparison.OrdinalIgnoreCase) && double.TryParse(token.Text, CultureInfo.InvariantCulture, out var time)
                        && Number((time / 1000).ToString("0.######", CultureInfo.InvariantCulture)) is var seconds && seconds.Length < token.Text.Length + 1)
                    {
                        (token.Text, token.Unit) = (seconds, "s");
                    }

                    break;
                case C.Hash when token.Text.Length is 3 or 4 or 6 or 8 && token.Text.All(char.IsAsciiHexDigit):
                    tokens[i] = Color(token.Text.ToLowerInvariant(), token);
                    break;
                case C.Ident when hasColors && s_longNames.TryGetValue(token.Text.ToLowerInvariant(), out var color):
                    tokens[i] = Color(color, token);
                    break;
                case C.Function when HasVariable(token) && token.Items![0].Kind == C.Ident && token.Items[0].Text.StartsWith("--", StringComparison.Ordinal):
                    // What is used if there is no such variable can be used anywhere.
                    break;
                case C.Function when hasColors && ColorOf(token) is { } known:
                    tokens[i] = Color(known, token);
                    break;
                case C.Function or C.Parens or C.Brackets:
                    MinifyValues(token.Items!, hasColors, token.Kind == C.Function && canDropUnits && s_functionsWithLengths.Contains(token.Text));
                    if (token.Is(C.Function, "translate") && token.Items is [_, { Kind: C.Comma }, { Kind: C.Number, Text: "0" }])
                    {
                        token.Items.RemoveRange(1, 2);
                    }

                    break;
            }
        }
    }

    private static string Number(string text)
    {
        if (text.AsSpan().ContainsAny('e', 'E'))
        {
            return text;
        }

        var sign = text[0] is '-' or '+' ? text[..1] : "";
        var number = text[sign.Length..];
        number = number.Contains('.') ? number.TrimEnd('0').TrimEnd('.') : number;
        number = number.TrimStart('0');
        return number is "" ? "0" : (sign == "+" ? "" : sign) + number;
    }

    // Colors

    private static CssToken Color(string hex, CssToken from)
    {
        if (hex.Length is 6 or 8 && Enumerable.Range(0, hex.Length / 2).All(i => hex[i * 2] == hex[i * 2 + 1]))
        {
            hex = string.Concat(Enumerable.Range(0, hex.Length / 2).Select(i => hex[i * 2]));
        }

        hex = hex.Length == 4 && hex[3] == 'f' ? hex[..3] : hex.Length == 8 && hex.EndsWith("ff", StringComparison.Ordinal) ? hex[..6] : hex;
        return new(s_shortNames.TryGetValue(hex, out var name) ? C.Ident : C.Hash, name ?? hex) { HasSpace = from.HasSpace, Start = from.Start, End = from.End };
    }

    /// <summary>The numbers for rgb() and hsl(), if all is known.</summary>
    private static string? ColorOf(CssToken function)
    {
        var name = function.Text.ToLowerInvariant();
        if (name is not ("rgb" or "rgba" or "hsl" or "hsla"))
        {
            return null;
        }

        var parts = function.Items!.Where(t => t.Kind != C.Comma && !t.IsDelim('/')).ToList();
        if (parts.Count is not (3 or 4) || parts.Exists(p => p.Kind is not (C.Number or C.Percentage or C.Dimension)))
        {
            return null;
        }

        var values = parts.ConvertAll(p => double.Parse(p.Text, CultureInfo.InvariantCulture));
        var alpha = parts.Count == 3 ? 1 : parts[3].Kind == C.Percentage ? values[3] / 100 : parts[3].Kind == C.Number ? values[3] : double.NaN;
        double[] rgb;
        if (name.StartsWith("rgb", StringComparison.Ordinal))
        {
            if (parts[..3].Exists(p => p.Kind == C.Dimension) || parts[..3].DistinctBy(p => p.Kind).Count() > 1)
            {
                return null;
            }

            rgb = [.. values.Take(3).Select(v => parts[0].Kind == C.Percentage ? v * 2.55 : v)];
        }
        else
        {
            var isAngle = parts[0].Kind == C.Number || parts[0].Kind == C.Dimension && parts[0].Unit.Equals("deg", StringComparison.OrdinalIgnoreCase);
            if (!isAngle || parts[1].Kind != C.Percentage || parts[2].Kind != C.Percentage)
            {
                return null;
            }

            var hue = (values[0] % 360 + 360) % 360;
            var (saturation, lightness) = (Math.Clamp(values[1] / 100, 0, 1), Math.Clamp(values[2] / 100, 0, 1));
            rgb = [.. new[] { 0.0, 8, 4 }.Select(n =>
            {
                var k = (n + hue / 30) % 12;
                return 255 * (lightness - saturation * Math.Min(lightness, 1 - lightness) * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)));
            })];
        }

        return double.IsNaN(alpha) ? null : string.Concat(rgb.Append(alpha * 255).Select(v => ((int)Math.Round(Math.Clamp(v, 0, 255), MidpointRounding.AwayFromZero)).ToString("x2", CultureInfo.InvariantCulture)));
    }

    // Four sides

    /// <summary>1px 2px 1px 2px is 1px 2px.</summary>
    private static List<CssToken> Box(List<CssToken> value)
    {
        if (value.Count is not (>= 2 and <= 4))
        {
            return value;
        }

        var texts = value.ConvertAll(TextOf);
        var count = value.Count;
        count = count == 4 && texts[3] == texts[1] ? 3 : count;
        count = count == 3 && texts[2] == texts[0] ? 2 : count;
        count = count == 2 && texts[1] == texts[0] ? 1 : count;
        return value[..count];
    }

    private static string TextOf(CssToken token) => $"{token.Kind}{token.Text}{token.Unit}{string.Concat(token.Items?.Select(TextOf) ?? [])}";

    /// <summary>Makes one property of those for each side, when all of them are there.</summary>
    private static void Collapse(List<CssNode> items, string name, string[] sides)
    {
        var values = new CssToken?[4];
        var (last, count) = (-1, 0);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not CssDeclaration declaration || !IsPart(declaration.Name))
            {
                continue;
            }

            var side = Array.IndexOf(sides, declaration.Name);
            if (declaration.IsImportant || declaration.Value.Exists(t => t.Kind is not (C.Number or C.Percentage or C.Dimension) && !(t.Is(C.Ident, "auto") && name is "margin" or "inset")
                || t.Kind == C.Dimension && !(s_lengths.Contains(t.Unit) && t.Unit.Length < 4 && t.Unit is not ("lh" or "rlh" or "svw" or "svh" or "lvw" or "lvh" or "dvw" or "dvh" or "vi" or "vb" or "cqw" or "cqh" or "cqi" or "cqb"))))
            {
                // It is something that has to stay as it is.
                return;
            }

            if (side >= 0 && declaration.Value.Count == 1)
            {
                values[side] = declaration.Value[0];
            }
            else if (declaration.Name == name && declaration.Value.Count is >= 1 and <= 4)
            {
                var box = declaration.Value;
                values = [box[0], box.Count > 1 ? box[1] : box[0], box.Count > 2 ? box[2] : box[0], box.Count > 3 ? box[3] : box.Count > 1 ? box[1] : box[0]];
            }
            else
            {
                return;
            }

            last = i;
            count++;
        }

        if (count < 2 || Array.Exists(values, v => v is null))
        {
            return;
        }

        var from = (CssDeclaration)items[last];
        items[last] = new CssDeclaration { Sheet = from.Sheet, Start = from.Start, Name = name, Value = Box([.. values.Select((v, i) => { var copy = v!.Copy(); copy.HasSpace = i > 0; return copy; })]) };
        for (var i = last - 1; i >= 0; i--)
        {
            if (items[i] is CssDeclaration declaration && IsPart(declaration.Name))
            {
                items.RemoveAt(i);
            }
        }

        // margin-inline and such are other names for the same sides.
        bool IsPart(string property) => Array.IndexOf(sides, property) >= 0 || property == name || property.StartsWith(name + "-", StringComparison.Ordinal)
            || name == "border-radius" && property.StartsWith("border-", StringComparison.Ordinal) && property.EndsWith("-radius", StringComparison.Ordinal);
    }
}
