namespace Pageside.Compiler;

/// <summary>Writes new CSS in a way that browsers from the spring of 2023 understand: rules inside rules, and properties that needed -webkit-.</summary>
internal static class CssLowerer
{
    // What Safari 16 and Chrome 111 only know with -webkit- before it.
    private static readonly HashSet<string> s_prefixed =
    [
        "backdrop-filter", "box-decoration-break", "hyphens", "initial-letter", "mask", "mask-clip", "mask-composite", "mask-image", "mask-origin", "mask-position",
        "mask-repeat", "mask-size", "print-color-adjust", "user-select",
    ];

    /// <summary>The rules that can have others in them, and that apply to the same as the rule around them.</summary>
    private static readonly HashSet<string> s_groups = ["media", "supports", "container", "layer", "starting-style", "document", "-moz-document"];

    public static List<CssNode> Lower(List<CssNode> nodes)
    {
        var lowered = new List<CssNode>();
        foreach (var node in nodes)
        {
            Lower(node, null, lowered);
        }

        return lowered;
    }

    /// <param name="node">What to write in another way.</param>
    /// <param name="parent">What the rule around it applies to.</param>
    /// <param name="to">Where to put it.</param>
    private static void Lower(CssNode node, CssRule? parent, List<CssNode> to)
    {
        switch (node)
        {
            case CssRule rule:
                var outer = parent is null ? rule : new CssRule { Sheet = rule.Sheet, Start = rule.Start, Selectors = rule.Selectors.ConvertAll(s => Inside(s, parent.Selectors)), Items = [] };
                AddItems(rule.Items, outer, to);
                break;
            case CssAtRule { Items: not null } at when parent is not null && s_groups.Contains(at.Name):
                var inside = new List<CssNode>();
                AddItems(at.Items, parent, inside);
                to.Add(new CssAtRule { Sheet = at.Sheet, Start = at.Start, Name = at.Name, Prelude = at.Prelude, Items = inside });
                break;
            case CssAtRule { Items: not null } at when parent is null || at.Name == "scope":
                var items = Lower(at.Items);
                // The first & in @scope (&) to (& > .b) is the rule around it. All others are what the scope begins with.
                var prelude = parent is not null && at.Prelude is [{ Kind: C.Parens } start, ..] ? [Inside(start, parent.Selectors), .. at.Prelude[1..]] : at.Prelude;
                to.Add(new CssAtRule { Sheet = at.Sheet, Start = at.Start, Name = at.Name, Prelude = prelude, Items = at.Name == "supports" ? items : WithPrefixes(items) });
                break;
            default:
                to.Add(node);
                break;
        }
    }

    /// <summary>Adds what is in a rule. Rules in it come after it, and what comes after them is a rule of its own.</summary>
    private static void AddItems(List<CssNode> items, CssRule rule, List<CssNode> to)
    {
        var own = new List<CssNode>();
        var hasAny = false;
        foreach (var item in items)
        {
            if (item is CssRule or CssAtRule { Items: not null })
            {
                Flush();
                Lower(item, rule, to);
                hasAny = true;
            }
            else
            {
                own.Add(item);
            }
        }

        if (own.Count > 0 || !hasAny)
        {
            Flush(isLast: true);
        }

        void Flush(bool isLast = false)
        {
            if (own.Count > 0 || isLast)
            {
                to.Add(new CssRule { Sheet = rule.Sheet, Start = rule.Start, Selectors = rule.Selectors, Items = WithPrefixes(own) });
                own = [];
            }
        }
    }

    // Selectors

    private static Selector Inside(Selector selector, List<Selector> parents)
    {
        var parts = selector.Parts;
        if (!selector.HasNesting)
        {
            // .b means the same as & .b, and > .b the same as & > .b.
            parts = [new("", 1, [], []), parts[0] with { Combinator = parts[0].Combinator == "" ? " " : parts[0].Combinator }, .. parts[1..]];
        }

        var result = new List<Compound>();
        foreach (var part in parts)
        {
            var rest = part.Rest.ConvertAll(t => Inside(t, parents));
            if (part.Nesting == 0)
            {
                result.Add(part with { Rest = rest });
                continue;
            }

            var around = parents is [var only] ? only : null;
            var last = around?.Parts[^1];
            if (last is null || last.Type.Count > 0 && part.Type.Count > 0 || around!.Parts.Count > 1 && (result.Count > 0 || part.Combinator != ""))
            {
                result.Add(new(part.Combinator, 0, part.Type, [.. Enumerable.Repeat(Is(parents), part.Nesting).SelectMany(t => t), .. rest]));
                continue;
            }

            // && matches the same as &, but it wins over it.
            var again = around!.Parts.Count == 1 && last.Type.Count == 0 ? last.Rest : Is(parents);
            result.AddRange(around.Parts[..^1]);
            result.Add(new(around.Parts.Count > 1 ? last.Combinator : part.Combinator, 0, last.Type.Count > 0 ? last.Type : part.Type,
                [.. last.Rest, .. Enumerable.Repeat(again, part.Nesting - 1).SelectMany(t => t), .. rest]));
        }

        return new(result);
    }

    /// <summary>Changes &amp; in what is in parentheses, as in :not(&amp;).</summary>
    private static CssToken Inside(CssToken token, List<Selector> parents)
    {
        if (token.Items is null || !HasNesting(token.Items))
        {
            return token;
        }

        var copy = token.Copy();
        copy.Items = [.. copy.Items!.SelectMany(t =>
        {
            if (!t.IsDelim('&'))
            {
                return [Inside(t, parents)];
            }

            var with = parents is [{ Parts: [{ Type: [] } only] }] ? only.Rest.ConvertAll(r => r.Copy()) : Is(parents);
            with[0].HasSpace = t.HasSpace;
            return with;
        })];
        return copy;

        static bool HasNesting(List<CssToken> tokens) => tokens.Exists(t => t.IsDelim('&') || t.Items is not null && HasNesting(t.Items));
    }

    /// <summary>:is(...) with the selectors.</summary>
    private static List<CssToken> Is(List<Selector> selectors)
    {
        var items = new List<CssToken>();
        foreach (var selector in selectors)
        {
            if (items.Count > 0)
            {
                items.Add(new(C.Comma, ","));
            }

            items.AddRange(TokensOf(selector));
        }

        return [new(C.Colon, ":"), new(C.Function, "is") { Items = items }];
    }

    private static List<CssToken> TokensOf(Selector selector)
    {
        var tokens = new List<CssToken>();
        foreach (var part in selector.Parts)
        {
            var isFirst = true;
            if (part.Combinator is not ("" or " "))
            {
                tokens.AddRange(part.Combinator.Select(c => new CssToken(C.Delim, c.ToString())));
            }

            foreach (var token in part.Type.Concat(part.Rest))
            {
                var copy = token.Copy();
                copy.HasSpace = isFirst && part.Combinator == " ";
                tokens.Add(copy);
                isFirst = false;
            }
        }

        return tokens;
    }

    // Properties

    private static List<CssNode> WithPrefixes(List<CssNode> items)
    {
        if (!items.Exists(i => i is CssDeclaration d && Prefixed(d) is not null))
        {
            return items;
        }

        var result = new List<CssNode>();
        foreach (var item in items)
        {
            if (item is CssDeclaration declaration && Prefixed(declaration) is { } prefixed
                && !items.Exists(i => i is CssDeclaration other && other.Name == prefixed.Name && (prefixed.Name != declaration.Name || other.Value is [{ Kind: C.Ident } value] && value.Text == prefixed.Value[0].Text)))
            {
                result.Add(prefixed);
            }

            result.Add(item);
        }

        return result;
    }

    private static CssDeclaration? Prefixed(CssDeclaration declaration)
    {
        var (name, value) = (declaration.Name, declaration.Value);
        if (name is "width" or "height" or "min-width" or "min-height" or "max-width" or "max-height" && value is [{ Kind: C.Ident }] && value[0].Is(C.Ident, "stretch"))
        {
            value = [new(C.Ident, "-webkit-fill-available")];
        }
        else if (name == "background-clip" && value.Exists(t => t.Is(C.Ident, "text")) || s_prefixed.Contains(name))
        {
            name = $"-webkit-{name}";
            value = name != "-webkit-mask-composite" ? value : value.ConvertAll(t => t.Kind != C.Ident ? t : new(C.Ident, t.Text.ToLowerInvariant() switch
            {
                "add" => "source-over", "subtract" => "source-out", "intersect" => "source-in", "exclude" => "xor", _ => t.Text,
            }) { HasSpace = t.HasSpace });
        }
        else
        {
            return null;
        }

        return new() { Sheet = declaration.Sheet, Start = declaration.Start, Name = name, Value = value, IsImportant = declaration.IsImportant };
    }
}
