using System.Globalization;
using System.Text;

namespace Pageside.Compiler;

/// <summary>Writes CSS, either to be read or with as few characters as possible.</summary>
internal sealed class CssPrinter(Output output, bool isMinified, bool hasMap = true)
{
    /// <summary>Where some tokens are, which decides where whitespace means something.</summary>
    private enum Place
    {
        Value, Math, Custom, Selector, Attribute, Condition, Other,
    }

    private Stylesheet? _sheet;

    /// <summary>Whether there has to be a semicolon before what comes next.</summary>
    private bool _isOpen;

    public static string TextOf(IEnumerable<CssNode> nodes)
    {
        var output = new Output();
        new CssPrinter(output, isMinified: true, hasMap: false).Print(nodes);
        return output.ToString();
    }

    public static string TextOf(Selector selector) => new CssPrinter(new(), isMinified: true).Text(selector);

    public void Print(IEnumerable<CssNode> nodes, int depth = 0)
    {
        var indent = isMinified ? "" : new string(' ', depth * 2);
        foreach (var node in nodes)
        {
            output.Write(_isOpen ? ";" : "");
            _isOpen = isMinified && node is CssDeclaration or CssAtRule { Items: null };
            output.Write(indent);
            if (hasMap)
            {
                if (node.Sheet != _sheet)
                {
                    _sheet = node.Sheet;
                    output.From(_sheet.Path, _sheet.Source);
                }

                output.At(node.Start);
            }

            switch (node)
            {
                case CssDeclaration declaration:
                    output.Write(Text(declaration));
                    output.Write(isMinified ? "" : ";\n");
                    break;
                case CssRule rule:
                    output.Write(string.Join(isMinified ? "," : $",\n{indent}", rule.Selectors.Select(Text)));
                    Block(rule.Items);
                    break;
                case CssAtRule at:
                    output.Write($"@{Escape(at.Name)}");
                    var prelude = Join(at.Prelude, at.Name is "media" or "container" or "supports" ? Place.Condition : at.Name == "scope" ? Place.Selector : Place.Other);
                    output.Write(prelude == "" || isMinified && (at.Name == "media" && prelude[0] == '(' || prelude[0] == '"') ? prelude : $" {prelude}");
                    if (at.Items is null)
                    {
                        output.Write(isMinified ? "" : ";\n");
                    }
                    else
                    {
                        Block(at.Items);
                    }

                    break;
            }
        }

        void Block(List<CssNode> items)
        {
            output.Write(isMinified ? "{" : " {\n");
            Print(items, depth + 1);
            _isOpen = false;
            output.Write(isMinified ? "}" : $"{indent}}}\n");
        }
    }

    private string Text(CssDeclaration declaration)
    {
        var name = declaration.Name[0] == '*' ? "*" + Escape(declaration.Name[1..]) : Escape(declaration.Name);
        var value = Join(declaration.Value, declaration.IsCustom ? Place.Custom : Place.Value);
        // Without the space, older browsers think that there is no value.
        return $"{name}:{(isMinified && value != "" ? "" : " ")}{value}{(declaration.IsImportant ? isMinified ? "!important" : " !important" : "")}";
    }

    private string Text(Selector selector)
    {
        var text = new StringBuilder();
        foreach (var part in selector.Parts)
        {
            text.Append(part.Combinator is "" or " " || isMinified ? part.Combinator : text.Length == 0 ? $"{part.Combinator} " : $" {part.Combinator} ");
            // div&, since &div could be something else.
            text.Append(Join(part.Type, Place.Other)).Append('&', part.Nesting).Append(Join(part.Rest, Place.Selector));
        }

        return text.ToString();
    }

    private string Join(List<CssToken> tokens, Place place)
    {
        var text = new StringBuilder();
        CssToken? previous = null;
        foreach (var token in tokens)
        {
            if (previous is not null)
            {
                var hasSpace = previous.Kind == C.Comma && place != Place.Custom ? !isMinified
                    : token.HasSpace && !(isMinified && (IsTight(token, place) || IsTight(previous, place) || place == Place.Condition && previous.Kind == C.Parens));
                if (hasSpace)
                {
                    text.Append(' ');
                }
                else if (WouldMerge(previous, token))
                {
                    text.Append(place == Place.Custom ? "/**/" : " ");
                }
            }

            Write(token);
            previous = token;
        }

        return text.ToString();

        void Write(CssToken token)
        {
            switch (token.Kind)
            {
                case C.Ident: text.Append(Escape(token.Text)); break;
                case C.AtKeyword: text.Append('@').Append(Escape(token.Text)); break;
                case C.Hash: text.Append('#').Append(Escape(token.Text, isStart: false)); break;
                case C.String: text.Append(Quote(token.Text)); break;
                case C.Url: text.Append("url(").Append(UrlText(token.Text)).Append(')'); break;
                case C.Percentage: text.Append(token.Text).Append('%'); break;
                case C.Dimension: text.Append(token.Text).Append(token.Unit); break;
                case C.Function: text.Append(Escape(token.Text)).Append('(').Append(Join(token.Items!, Inside(token))).Append(')'); break;
                case C.Parens: text.Append('(').Append(Join(token.Items!, place)).Append(')'); break;
                case C.Brackets: text.Append('[').Append(Join(token.Items!, place == Place.Selector ? Place.Attribute : place)).Append(']'); break;
                case C.Braces: text.Append('{').Append(Join(token.Items!, place)).Append('}'); break;
                default: text.Append(token.Text); break;
            }
        }

        Place Inside(CssToken function) => place is Place.Custom or Place.Selector || function.Text.StartsWith("--", StringComparison.Ordinal) ? place
            : place == Place.Math || CssMinifier.IsMath(function.Text) ? Place.Math : place;
    }

    /// <summary>Whether whitespace around the token never means anything.</summary>
    private static bool IsTight(CssToken token, Place place) => token.Kind switch
    {
        C.Comma => place != Place.Custom,
        C.Colon => place == Place.Condition,
        C.Delim => token.Text[0] switch
        {
            '/' => place is Place.Value or Place.Math,
            '*' => place == Place.Math,
            '>' => place is Place.Selector or Place.Condition,
            '<' or '=' => place is Place.Condition or Place.Attribute,
            '~' or '|' or '^' or '$' => place is Place.Selector or Place.Attribute,
            '+' => place == Place.Selector,
            _ => false,
        },
        _ => false,
    };

    /// <summary>Whether two tokens would be one, or something else, if there is nothing between them.</summary>
    private static bool WouldMerge(CssToken first, CssToken second)
    {
        if (first.Kind is not (C.Ident or C.AtKeyword or C.Hash or C.Dimension or C.Number or C.Raw))
        {
            return false;
        }

        return second.Kind switch
        {
            C.Ident or C.Function or C.Url or C.Raw => true,
            C.Number or C.Percentage or C.Dimension => first.Kind == C.Number && second.Text[0] is not ('+' or '-') || first.Kind != C.Number && second.Text[0] is not ('+' or '.'),
            C.Parens => first.Kind == C.Ident,
            C.Delim => second.Text[0] == '-' && first.Kind != C.Number || second.Text[0] == '%' && first.Kind == C.Number,
            _ => false,
        };
    }

    // Text

    public static bool IsIdent(string text) => text != "" && Escape(text).Length == text.Length && !text.Contains('\\');

    private static string Escape(string name) => Escape(name, isStart: true);

    private static string Escape(string name, bool isStart)
    {
        var isPlain = !isStart || name is not (['-'] or ['-', >= '0' and <= '9', ..]);
        for (var i = 0; i < name.Length && isPlain; i++)
        {
            isPlain = name[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or >= '\u0080' || i > 0 && name[i] is >= '0' and <= '9' or '-' || !isStart && name[i] is >= '0' and <= '9' or '-';
        }

        if (isPlain)
        {
            return name;
        }

        var text = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c < ' ' || c == '\u007f' || c is >= '0' and <= '9' && isStart && (i == 0 || i == 1 && name[0] == '-'))
            {
                text.Append('\\').Append(((int)c).ToString("x", CultureInfo.InvariantCulture)).Append(i + 1 < name.Length && (char.IsAsciiHexDigit(name[i + 1]) || name[i + 1] == ' ') || i + 1 == name.Length ? " " : "");
            }
            else if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or >= '\u0080' || c == '-' && !(isStart && name.Length == 1))
            {
                text.Append(c);
            }
            else
            {
                text.Append('\\').Append(c);
            }
        }

        return text.ToString();
    }

    private static string Quote(string value)
    {
        var quote = value.AsSpan().Count('"') > value.AsSpan().Count('\'') ? '\'' : '"';
        var text = new StringBuilder().Append(quote);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == quote || c == '\\')
            {
                text.Append('\\').Append(c);
            }
            else if (c < ' ' && c != '\t' || c == '\u007f' || c is >= '\ue000' and <= '\uf8ff')
            {
                // Icon fonts use characters that editors can't show.
                text.Append('\\').Append(((int)c).ToString("x", CultureInfo.InvariantCulture)).Append(i + 1 < value.Length && (char.IsAsciiHexDigit(value[i + 1]) || value[i + 1] == ' ') ? " " : "");
            }
            else
            {
                text.Append(c);
            }
        }

        return text.Append(quote).ToString();
    }

    private static string UrlText(string url)
    {
        var quoted = Quote(url);
        var escaped = new StringBuilder();
        foreach (var c in url)
        {
            if (c is < ' ' or '\u007f')
            {
                return quoted;
            }

            escaped.Append(c is ' ' or '"' or '\'' or '(' or ')' or '\\' ? "\\" : "").Append(c);
        }

        return escaped.Length < quoted.Length ? escaped.ToString() : quoted;
    }
}
