using System.Text;

namespace Pageside.Compiler;

/// <summary>What elements become on the server, which writes HTML.</summary>
internal sealed partial class SolidRewriter
{
    // Elements that are the value of an expression in another one. They are written without being escaped.
    private readonly HashSet<Node> _written = [];

    private Part TranslateForServer(Node node, Place place)
    {
        var element = node.A!.Text!;
        var attributes = AttributesOf(node);
        var children = ChildrenOf(node);
        foreach (var attribute in attributes.Where(a => a is { Name: not null, Value: not null }))
        {
            attribute.Value = Inline(attribute.Value!);
        }

        var isRaw = IsRaw(element, _outer);
        _outer.Add(node);
        try
        {
            if (attributes.Exists(a => a.Name is null))
            {
                return TranslateWithSpread(element, attributes, children, place, isRaw);
            }

            if (element == "head" && place.IsTop)
            {
                return new() { Actions = { WithoutHydration(TranslateElement(place with { IsTop = false, IsHydrated = false })) } };
            }

            return TranslateElement(place);
        }
        finally
        {
            _outer.RemoveAt(_outer.Count - 1);
        }

        Part TranslateElement(Place place)
        {
            var part = new Part { Element = element, Html = [new($"<{element}")] };
            if (place.IsTop)
            {
                AddValue(part, Helper("ssrHydrationKey"));
            }

            isRaw |= WriteAttributes(part, element, attributes, children);
            Add(part, ">");
            if (!Html.VoidElements.Contains(element))
            {
                WriteChildren(part, children, isRaw, place.IsHydrated);
                Add(part, $"</{element}>");
            }

            return part;
        }
    }

    private static void Add(Part part, string html) => part.Html[^1].Append(html);

    private static void AddValue(Part part, Node value)
    {
        part.Values.Add(value);
        part.Html.Add(new());
    }

    /// <summary>The browser doesn't look for what is in the head.</summary>
    private Node WithoutHydration(Part head) => Helper("createComponent", Name(Import("NoHydration")), Object([Getter("children", FinishForServer(head))]));

    private Node FinishForServer(Part part, Node? node = null)
    {
        if (part.Element is null && !part.IsText)
        {
            return part.Actions[0];
        }

        var texts = part.Html.ConvertAll(h => String(h.ToString()));
        var name = Name(Template(string.Join('\0', texts.Select(t => t.Text)), () => texts is [var only] ? only : List(texts)));
        if (node is not null && _written.Contains(node))
        {
            if (texts.Count == 1)
            {
                return name;
            }

            if (part.Values is [{ Kind: K.Call, A.Text: { } called } key] && called == _imports.GetValueOrDefault("ssrHydrationKey"))
            {
                return Binary("+", Binary("+", New(K.Index, a: name, b: Number(0)), key), New(K.Index, a: name, b: Number(1)));
            }
        }

        return Helper("ssr", [name, .. part.Values]);
    }

    private void WriteChildren(Part part, List<Node> children, bool isRaw, bool isHydrated)
    {
        var hasMarkers = isHydrated && HasMany(children);
        foreach (var child in children)
        {
            if (child is { Kind: K.Jsx, A: { Kind: K.JsxName, Text: "head" } })
            {
                AddValue(part, WithoutHydration(TranslateChild(child, new(IsRaw: isRaw, IsHydrated: false), isInElement: true)!));
                continue;
            }

            if (TranslateChild(child, new(IsRaw: isRaw, IsHydrated: isHydrated), isInElement: true) is not { } inside)
            {
                continue;
            }

            Add(part, inside.Html[0].ToString());
            for (var i = 0; i < inside.Values.Count; i++)
            {
                AddValue(part, inside.Values[i]);
                Add(part, inside.Html[i + 1].ToString());
            }

            if (inside.Actions is [var value, ..])
            {
                value = isRaw || inside.IsEscaped ? value : Escape(value, isAttribute: false);
                // The browser finds the value between the comments.
                var needsMarkers = hasMarkers && !inside.IsEscaped;
                Add(part, needsMarkers ? "<!--$-->" : "");
                AddValue(part, value);
                Add(part, needsMarkers ? "<!--/-->" : "");
            }
        }
    }

    /// <summary>With {...props}, it isn't known until later which attributes there are.</summary>
    private Part TranslateWithSpread(string element, List<Attribute> attributes, List<Node> children, Place place, bool isRaw)
    {
        attributes = Normalize(attributes);
        var hasMarkers = place.IsHydrated && HasMany(children);
        var values = new List<Node>();
        foreach (var child in children)
        {
            if (child.Kind == K.JsxText)
            {
                if (Decode(Trim(child.Text!)) is { Length: > 0 } text)
                {
                    values.Add(String(text));
                }

                continue;
            }

            if (TranslateChild(child, new(IsHydrated: place.IsHydrated), isInElement: true) is not { } inside)
            {
                continue;
            }

            if (inside.Actions.Count > 0 && !inside.IsEscaped)
            {
                values.AddRange(hasMarkers ? [String("<!--$-->")] : []);
                inside.Actions[0] = isRaw ? inside.Actions[0] : Escape(inside.Actions[0], isAttribute: false);
                values.Add(FinishForServer(inside, child));
                values.AddRange(hasMarkers ? [String("<!--/-->")] : []);
            }
            else
            {
                values.Add(FinishForServer(inside, child));
            }
        }

        var props = new Props(this);
        foreach (var attribute in attributes)
        {
            if (attribute.Name is not { } name)
            {
                props.Spread(attribute.Value!);
            }
            else if (IsForBrowser(attribute) || name == "children" && children.Count > 0)
            {
                continue;
            }
            else if (attribute.IsCode)
            {
                props.AddCode(name, attribute.Value!, hasElements: true, hasConditions: false);
            }
            else
            {
                props.Add(name, attribute.Value ?? Boolean(true));
            }
        }

        var all = attributes is [{ Value: { } only }] ? only : props.Finish();
        var content = values.Count == 0 ? Name("undefined") : Arrow(values is [var single] ? single : List(values));
        return new() { Actions = { Helper("ssrElement", String(element), all, content, Boolean(place.IsTop && place.IsHydrated)) }, IsEscaped = true };
    }

    // Attributes

    private static bool IsForBrowser(Attribute attribute) => attribute.Name == "ref" || attribute.Prefix is "use" or "prop" || attribute.Name!.StartsWith("on", StringComparison.Ordinal);

    private static string AttributeName(string name, bool isSvg) => isSvg ? Html.AttributeOf(name) : Html.AttributeOf(name).ToLowerInvariant();

    /// <summary>Makes one attribute of all that is about classes, and one of all that is about style.</summary>
    private List<Attribute> Normalize(List<Attribute> attributes)
    {
        Gather("class", "classList");
        var classes = attributes.FindAll(a => a.Name is "class" or "className" or "classList");
        if (classes.Count > 1)
        {
            var parts = new List<(string?, Node?)>();
            foreach (var attribute in classes)
            {
                var space = attribute == classes[^1] ? "" : " ";
                if (!attribute.IsCode)
                {
                    parts.Add(((attribute.Value is null ? "" : Show(attribute.Value)) + space, null));
                    continue;
                }

                if (attribute is { Name: "classList", Value: { Kind: K.Object } list } && list.Items!.TrueForAll(p => p.Kind == K.Property))
                {
                    AddClasses(list, parts);
                }
                else
                {
                    parts.Add((null, Binary("||", attribute.Name == "classList" ? Helper("ssrClassList", attribute.Value!) : attribute.Value!, String(""))));
                }

                parts.Add((space, null));
            }

            (classes[0].Name, classes[0].Value, classes[0].IsCode) = ("class", Join(parts), true);
            attributes.RemoveAll(a => a != classes[0] && classes.Contains(a));
        }

        Gather("style", "style");
        return attributes;

        // Such as class:name={...}, which is the same as classList={{ name: ... }}.
        void Gather(string prefix, string name)
        {
            var all = attributes.FindAll(a => a.Prefix == prefix);
            if (all.Count == 0)
            {
                return;
            }

            var properties = all.ConvertAll(a => Property(a.NameAfterPrefix, a.Value ?? String("")));
            if (attributes.Find(a => a is { IsCode: true, Value.Kind: K.Object } && a.Name == name) is { } known)
            {
                known.Value = Object([.. known.Value!.Items!, .. properties]);
                attributes.RemoveAll(all.Contains);
            }
            else
            {
                (all[0].Name, all[0].Value, all[0].IsCode) = (name, Object(properties), true);
                attributes.RemoveAll(a => a != all[0] && all.Contains(a));
            }
        }
    }

    /// <summary>The names of the classes in an object whose values are true.</summary>
    private void AddClasses(Node list, List<(string? Text, Node? Value)> parts)
    {
        foreach (var (property, i) in list.Items!.Select((p, i) => (p, i)))
        {
            var isLast = i == list.Items!.Count - 1;
            var name = property.Is(F.Computed) ? Helper("escape", property.A!, Boolean(true)) : String(Html.Escape(KeyOf(property)));
            if (property.B!.Kind == K.False)
            {
                continue;
            }

            if (property.B.Kind == K.True && !property.Is(F.Computed))
            {
                parts.Add(((i > 0 ? " " : "") + name.Text + (isLast ? "" : " "), null));
                continue;
            }

            parts.Add((null, property.B.Kind == K.True ? name : Conditional(property.B, name, String(""))));
            parts.Add((isLast ? "" : " ", null));
        }
    }

    /// <returns>Whether the children aren't escaped.</returns>
    private bool WriteAttributes(Part part, string element, List<Attribute> attributes, List<Node> children)
    {
        var isSvg = Html.SvgElements.Contains(element);
        var hasHtml = false;
        Node? content = null;
        foreach (var attribute in Normalize(attributes))
        {
            var name = attribute.Name!;
            var value = attribute.Value;
            var isContent = Html.ContentProperties.Contains(name);
            if (!attribute.HasKnownPrefix && !(isContent && value is not null) && !(attribute.IsCode && value!.Kind is not (K.String or K.Number or K.True or K.False)))
            {
                WriteKnown(name, value);
                continue;
            }

            if (IsForBrowser(attribute))
            {
                continue;
            }

            if (isContent)
            {
                hasHtml |= name == "innerHTML";
                // The browser needs to have a text to put the next one in.
                content = name == "textContent" ? Binary("||", value!, String(" ")) : value;
                continue;
            }

            name = attribute.Prefix == "attr" ? attribute.NameAfterPrefix : name;
            if (attribute.Prefix == "bool" || name != "preservesPitch" && Html.BooleanAttributes.Contains(AttributeName(name, isSvg)))
            {
                AddValue(part, Helper("ssrAttribute", String(AttributeName(attribute.Prefix == "bool" ? attribute.NameAfterPrefix : name, isSvg)), value ?? Boolean(true), Boolean(true)));
                continue;
            }

            value ??= String("");
            var isWritten = true;
            if (name == "style")
            {
                if (value is { Kind: K.Object, Items.Count: 0 })
                {
                    continue;
                }

                value = StyleOf(value);
            }
            else if (name == "classList")
            {
                name = "class";
                value = ClassesOf(value);
            }
            else
            {
                value = Escape(value, isAttribute: true);
                isWritten = value.Kind is K.String or K.Number or K.Template or K.Null or K.True or K.False or K.Regex or K.BigInt;
            }

            name = AttributeName(name, isSvg);
            if (isWritten)
            {
                Add(part, $" {name}=\"");
                AddValue(part, value);
                Add(part, "\"");
                continue;
            }

            var written = Helper("ssrAttribute", String(name), value, Boolean(false));
            if (part.Html[^1].Length > 0 || part.Values.Count == 0)
            {
                AddValue(part, written);
            }
            else
            {
                part.Values[^1] = Binary("+", part.Values[^1], written);
            }
        }

        if (children.Count == 0 && content is not null)
        {
            children.Add(New(K.JsxExpression, a: content));
        }

        return hasHtml;

        void WriteKnown(string name, Node? value)
        {
            if (name == "$ServerOnly")
            {
                return;
            }

            name = AttributeName(name, isSvg);
            var isBoolean = Html.BooleanAttributes.Contains(name);
            if (isBoolean && value is not null && value.Kind != K.String && Show(value) is "false" or "0")
            {
                return;
            }

            Add(part, $" {name}");
            if (value is not null && !isBoolean && TextOfAttribute(name, Show(value)) is { Length: > 0 } text)
            {
                Add(part, $"=\"{Html.Escape(text, isAttribute: true)}\"");
            }
        }
    }

    private Node StyleOf(Node value)
    {
        if (value.Kind != K.Object || !value.Items!.TrueForAll(p => p.Kind == K.Property))
        {
            return Helper("ssrStyle", value);
        }

        return value.Items.Select((p, i) => Helper(
            "ssrStyleProperty",
            p.Is(F.Computed) ? Binary("+", i > 0 ? Binary("+", String(";"), p.A!) : p.A!, String(":")) : String($"{(i > 0 ? ";" : "")}{KeyOf(p)}:"),
            Escape(p.B!, isAttribute: true, Literals.Escape))).Aggregate((a, b) => Binary("+", a, b));
    }

    private Node ClassesOf(Node value)
    {
        if (value.Kind != K.Object || !value.Items!.TrueForAll(p => p.Kind == K.Property))
        {
            return Helper("ssrClassList", value);
        }

        var parts = new List<(string? Text, Node? Value)>();
        AddClasses(value, parts);
        var values = parts.FindAll(p => p.Value is not null);
        return values.Count == 0 ? String(string.Concat(parts.Select(p => p.Text)))
            : values.Count == 1 && parts.TrueForAll(p => p.Text is null or "") ? values[0].Value! : Join(parts);
    }

    // Escaping

    private enum Literals
    {
        /// <summary>It is the whole value, and is escaped when it is written in the text.</summary>
        AsWhole,
        /// <summary>The value is written as it is, so what is known in it has to be escaped here.</summary>
        Escape,
        /// <summary>It is the source of a function that is written, and not what it gives.</summary>
        Keep,
    }

    /// <summary>
    /// Escapes the texts that an expression can give. Elements are already HTML, so in a ? &lt;b/> : name, only the name is escaped.
    /// </summary>
    private Node Escape(Node value, bool isAttribute, Literals literals = Literals.AsWhole)
    {
        var inside = literals == Literals.Keep ? Literals.Keep : Literals.Escape;
        value = Bare(value);
        switch (value.Kind)
        {
            case K.String when literals == Literals.Escape:
                return Html.Escape(value.Text!, isAttribute) is var escaped && escaped == value.Text ? value : String(escaped);
            case K.Template when value.Items!.Count == 0 && literals == Literals.Escape:
                return String(Html.Escape(_constants.ValueOf(value) as string ?? "", isAttribute));
            case K.String or K.Number:
            case K.Template when value.Items!.Count == 0:
            case K.Unary:
                return value;
            case K.Function:
                EscapeResult(value, isAttribute, literals == Literals.AsWhole && isAttribute ? Literals.Keep : inside);
                return value;
            case K.Template:
                var template = New(K.Template, items: value.Items.ConvertAll(i => Escape(i, isAttribute, literals)));
                _constants.Templates[template] = isAttribute ? _constants.TextsOf(value).ConvertAll(EscapeRaw) : _constants.TextsOf(value);
                return template;
            case K.Conditional:
                return Conditional(value.A!, Escape(value.B!, isAttribute, inside), Escape(value.C!, isAttribute, inside));
            case K.Binary when value.Text == "&&":
                return Binary("&&", value.A!, Escape(value.B!, isAttribute, inside));
            case K.Binary when !IsLogical(value):
                return Binary(value.Text!, Escape(value.A!, isAttribute, literals), Escape(value.B!, isAttribute, literals));
            case K.Call when Bare(value.A!) is { Kind: K.Function } function:
                EscapeResult(function, isAttribute, inside);
                return value;
            case K.Jsx when value.A?.Kind == K.JsxName:
                _written.Add(value);
                return value;
            default:
                return isAttribute ? Helper("escape", value, Boolean(true)) : Helper("escape", value);
        }

        string EscapeRaw(string raw)
        {
            var text = Node.TryTextOf(raw);
            var escaped = text is null ? raw : Html.Escape(text, isAttribute: true);
            return escaped == text ? raw : escaped.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${");
        }
    }

    /// <summary>Escapes what a function gives. Functions inside it aren't a part of that.</summary>
    private void EscapeResult(Node function, bool isAttribute, Literals literals)
    {
        if (function.B!.Kind == K.Block)
        {
            Visit(function.B);
        }
        else
        {
            function.B = Change(function.B);
        }

        void Visit(Node? statement)
        {
            switch (statement?.Kind)
            {
                case K.Return when statement.A is not null:
                    statement.A = Change(statement.A);
                    break;
                case K.Block or K.Switch or K.Case:
                    statement.Items!.ForEach(Visit);
                    break;
                case K.If:
                    Visit(statement.B);
                    Visit(statement.C);
                    break;
                case K.Try:
                    Visit(statement.A);
                    Visit(statement.C);
                    Visit(statement.D);
                    break;
                case K.For or K.ForIn or K.ForOf or K.While or K.DoWhile or K.With:
                    Visit(statement.D);
                    break;
                case K.Labeled:
                    Visit(statement.A);
                    break;
            }
        }

        Node Change(Node value)
        {
            var escaped = Escape(value, isAttribute, literals);
            if (value.Start >= 0 && escaped != Bare(value))
            {
                rewriter.Replace(value.Start, value.End, () => Write(rewriter.Output, escaped, Printer.Assign));
            }

            return escaped;
        }
    }
}
