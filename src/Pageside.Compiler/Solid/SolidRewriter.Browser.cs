using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Compiler;

/// <summary>What elements become in the browser.</summary>
internal sealed partial class SolidRewriter
{
    // The names of the values that are kept between two updates of an element.
    private const string ValueNames = "etaoinshrdlucwmfygpbTAOISWCBvkxjqzPHFMDRELNGUKVYJQZX_$";

    private Part TranslateForBrowser(Node node, Place place)
    {
        var element = node.A!.Text!;
        var attributes = AttributesOf(node);
        var children = ChildrenOf(node);
        var isCustom = element.Contains('-') || attributes.Exists(a => a.Name == "is");
        // An element in SVG has to be made inside one.
        var isInSvg = place.IsTop && element != "svg" && Html.SvgElements.Contains(element);
        var part = new Part
        {
            Element = element,
            Html = [new($"{(isInSvg ? "<svg>" : "")}<{element}")],
            IsSvg = isInSvg,
            HasCustomElement = isCustom,
            IsImported = element is "img" or "iframe" && attributes.Exists(a => a.Name == "loading"),
            // The server has already made these.
            HasTemplate = element is not ("html" or "head" or "body"),
        };
        if (element == "head" && place.IsTop)
        {
            part.Actions.Add(NoHydration());
            return part;
        }

        part.Id = place.NeedsId ? Unique("_el$") : null;
        var html = part.Html[0];
        TranslateAttributes(part, element, attributes, children, isCustom);
        if (isCustom || element == "slot")
        {
            part.Actions.Add(Statement(Assign(Dot(part.Id!, "_$owner"), Helper("getOwner"))));
        }

        html.Append('>');
        if (!Html.VoidElements.Contains(element))
        {
            // The browser ends the last ones by itself.
            var isClosed = !place.IsLast || place.Closed?.Contains(element) == true;
            part.Closed = !isClosed ? place.Closed : [.. place.Closed ?? Html.ClosedElements, element, .. Html.InlineElements.Contains(element) ? Html.BlockElements : []];
            if (element != "noscript")
            {
                var isRaw = IsRaw(element, _outer);
                _outer.Add(node);
                TranslateChildren(part, element, children, isRaw);
                _outer.RemoveAt(_outer.Count - 1);
            }

            html.Append(isClosed ? $"</{element}>" : "");
        }

        if (place.IsTop && part.HasEvents)
        {
            part.LastActions.Add(Statement(Helper("runHydrationEvents")));
        }

        html.Append(isInSvg ? "</svg>" : "");
        return part;
    }

    private Node NoHydration() => Statement(Helper("createComponent", Name(Import("NoHydration")), Object([])));

    private Node FinishForBrowser(Part part, bool isWrapped)
    {
        if (part.Id is null)
        {
            var result = part.Actions[0];
            return isWrapped && part.IsDynamic ? Helper("memo", result) : result.Kind == K.ExprStmt ? result.A! : result;
        }

        var html = part.Html[0].ToString();
        var element = part.HasTemplate ? Helper("getNextElement", Name(Template(html, () => TemplateOf(part, html)))) : Helper("getNextElement");
        if (part.Actions.Count + part.Changes.Count + part.LastActions.Count + part.Declarators.Count == 0)
        {
            return element;
        }

        var statements = new List<Node> { Var([Declarator(part.Id, element), .. part.Declarators]) };
        statements.AddRange(part.Actions);
        if (part.Changes.Count > 0)
        {
            statements.Add(Statement(Update(part.Changes)));
        }

        statements.AddRange(part.LastActions);
        statements.Add(Return(Name(part.Id)));
        return Call(Arrow(Block(statements)));
    }

    private Node TemplateOf(Part part, string html)
    {
        var text = Join([(html, null)]);
        var end = html.AsSpan(1).IndexOfAny(' ', '>') + 1;
        var isMath = Html.MathElements.Contains(html[1..end]);
        var isImported = part.HasCustomElement || part.IsImported;
        return Pure(part.IsSvg || isImported || isMath ? Helper("template", text, Boolean(isImported), Boolean(part.IsSvg), Boolean(isMath)) : Helper("template", text));
    }

    private static Node Pure(Node call)
    {
        call.Flags |= F.Pure;
        return call;
    }

    // Children

    private void TranslateChildren(Part part, string element, List<Node> children, bool isRaw)
    {
        var parts = new List<Part>();
        for (var i = 0; i < children.Count; i++)
        {
            var place = new Place(IsRaw: isRaw, Closed: part.Closed, IsLast: i == children.Count - 1, NeedsId: part.Id is not null && NeedsId(children, i));
            if (TranslateChild(children[i], place, isInElement: true) is not { } child)
            {
                continue;
            }

            if (child.IsText && parts is [.., { IsText: true } before])
            {
                before.Html[0].Append(child.Html[0]);
            }
            else
            {
                parts.Add(child);
            }
        }

        var html = part.Html[0];
        var hasMany = HasMany(children);
        var (last, isFirst) = (part.Id, true);
        var lastActions = new List<Node>();
        foreach (var child in parts)
        {
            html.Append(child.Html[0]);
            part.IsImported |= child.IsImported;
            if (child.Id is not null)
            {
                if (child.Element == "head")
                {
                    part.Actions.Add(NoHydration());
                    continue;
                }

                Declare(child.Id, value => element == "html" ? Helper("getNextMatch", value, String(child.Element!)) : value);
                part.Declarators.AddRange(child.Declarators);
                part.Actions.AddRange(child.Actions);
                part.Changes.AddRange(child.Changes);
                lastActions.AddRange(child.LastActions);
                part.HasEvents |= child.HasEvents;
                part.HasCustomElement |= child.HasCustomElement;
            }
            else if (child.Actions is [var value, ..] && child.Element is null)
            {
                if (!hasMany)
                {
                    part.Actions.Add(Statement(Helper("insert", Name(part.Id!), value)));
                    continue;
                }

                // It is between two comments, so the browser finds what the server has written.
                html.Append("<!$><!/>");
                Declare(Unique("_el$"), v => v);
                var (end, content) = (Unique("_el$"), Unique("_co$"));
                part.Declarators.Add(New(K.Declarator, a: List([Name(end), Name(content)]), b: Helper("getNextMarker", Dot(last!, "nextSibling"))));
                part.Actions.Add(Statement(Helper("insert", Name(part.Id!), value, Name(end), Name(content))));
                last = end;
            }
        }

        part.LastActions.InsertRange(0, lastActions);

        void Declare(string id, Func<Node, Node> value)
        {
            part.Declarators.Add(Declarator(id, value(Dot(last!, isFirst ? "firstChild" : "nextSibling"))));
            (last, isFirst) = (id, false);
        }
    }

    /// <summary>Whether something has to be done with a child, or with one that is found from it.</summary>
    private bool NeedsId(List<Node> children, int index)
    {
        if (index > 0 && children[index - 1] is var before && (before.Kind == K.JsxExpression ? !IsKnown(before) : before.Kind == K.Jsx && IsComponent(before)))
        {
            return true;
        }

        return children.Skip(index).Any(c => c.Kind switch
        {
            K.JsxExpression => !IsKnown(c),
            K.Spread => true,
            K.Jsx => IsComponent(c) || c.A!.Text == "slot" || c.A.Text!.Contains('-') || c.B!.Items!.Exists(HasAction) || ChildrenOf(c) is { Count: > 0 } inside && NeedsId(inside, 0),
            _ => false,
        });

        bool IsKnown(Node child) => child.A!.Kind != K.Sequence && _constants.ValueOf(child.A) is string or double;

        static bool HasAction(Node attribute) => attribute.Kind == K.Spread || attribute.Text is "is" or "textContent" or "innerHTML" or "innerText" or "children"
            || attribute.Text!.Split(':') is [var prefix, _, ..] && Html.Prefixes.Contains(prefix)
            || attribute.A is { } value && value.End < attribute.End && !IsText(Bare(value));
    }

    // Attributes

    private void TranslateAttributes(Part part, string element, List<Attribute> attributes, List<Node> children, bool isCustom)
    {
        var isSvg = Html.SvgElements.Contains(element);
        foreach (var attribute in attributes.Where(a => a is { Name: not null, Value: not null }))
        {
            attribute.Value = Inline(attribute.Value!);
        }

        Node? spread = null;
        if (attributes.Exists(a => a.Name is null))
        {
            (attributes, spread) = TranslateSpread(part.Id!, attributes, isSvg, children.Count > 0);
            // It isn't known until later if there are any.
            part.HasEvents = true;
        }

        SplitStyle(attributes);
        SplitClassList(attributes);
        JoinClasses(attributes);
        Node? content = null;
        var needsSpace = true;
        foreach (var attribute in attributes)
        {
            var name = attribute.Name!;
            var (value, isCode) = (attribute.Value, attribute.IsCode);
            if (isCode && attribute.Prefix != "use" && _constants.ValueOf(value) is { } known and (string or double))
            {
                (value, isCode) = known is double number && double.IsFinite(number) && (Html.Properties.Contains(name) || attribute.Prefix == "prop") ? (Number(number), true)
                    : (String(Constants.Show(known)), false);
            }

            isCode |= attribute.HasKnownPrefix;
            if (!isCode || !attribute.HasKnownPrefix && IsText(value))
            {
                if (name == "$ServerOnly")
                {
                    part.HasTemplate = false;
                }
                else if (Html.AttributeOf(name) is var attributeName && value is not null && Html.ContentProperties.Contains(attributeName))
                {
                    part.Actions.Add(Statement(Set(Change(attributeName, value))));
                }
                else
                {
                    AddToHtml(attributeName, value);
                }
            }
            else if (name == "ref")
            {
                part.Actions.InsertRange(0, UseReference(value!, part.Id!));
            }
            else if (attribute.Prefix == "use")
            {
                part.Actions.Insert(0, Statement(Helper("use", attribute.Used!, Name(part.Id!), Arrow(value ?? Boolean(true)))));
            }
            else if (name == "children")
            {
                content = value;
            }
            else if (name.StartsWith("on", StringComparison.Ordinal))
            {
                Listen(part, attribute, value ?? String(""));
            }
            else if (value is not null && (IsDynamic(value, new(HasMembers: true)) || name is "classList" or "style" && _constants.ValueOf(value) is null && !IsOnce(value)))
            {
                if (name is "value" or "checked")
                {
                    // They depend on the others, such as max, and on the options in a select.
                    part.LastActions.Add(Statement(Helper("effect", Arrow(Set(Change(name, value))))));
                    continue;
                }

                var id = part.Id!;
                if (name == "textContent")
                {
                    // The text is there from the beginning, so only what is in it has to change.
                    id = Unique("_el$");
                    content = New(K.JsxText, " ");
                    part.Declarators.Add(Declarator(id, Dot(part.Id!, "firstChild")));
                }

                part.Changes.Add(Change(name, value) with { Id = id });
            }
            else if (attribute.Prefix == "attr" && IsText(value))
            {
                AddToHtml(attribute.NameAfterPrefix, value);
            }
            else if (attribute.Prefix == "bool" && (value is null or { Kind: K.String or K.Null or K.True or K.False } || value is { Kind: K.Ident, Text: "undefined" }))
            {
                if (value is null or { Kind: K.True } or { Kind: K.String, Text: not ("" or "0") })
                {
                    part.Html[0].Append(needsSpace ? " " : "").Append(attribute.NameAfterPrefix);
                    needsSpace = true;
                }
            }
            else
            {
                part.Actions.Add(Statement(Set(Change(name, value ?? String("")))));
            }
        }

        if (children.Count == 0 && content is not null)
        {
            children.Add(content.Kind == K.JsxText ? content : New(K.JsxExpression, a: content));
        }

        if (spread is not null)
        {
            part.Actions.Add(spread);
        }

        Change Change(string name, Node value) => new(part.Id!, name, value, element, isCustom);

        void AddToHtml(string name, Node? value)
        {
            name = isSvg ? name : name.ToLowerInvariant();
            var html = part.Html[0].Append(needsSpace ? " " : "").Append(name);
            needsSpace = true;
            var text = value is null ? "" : TextOfAttribute(name, Show(value));
            if (text == "")
            {
                return;
            }

            var hasQuotes = text.AsSpan().IndexOfAny("'\" \t\n\r`=<>") >= 0;
            html.Append('=').Append(hasQuotes ? "\"" : "").Append(Html.Escape(text, isAttribute: true)).Append(hasQuotes ? "\"" : "");
            needsSpace = !hasQuotes;
        }
    }

    private static string TextOfAttribute(string name, string text) => name switch
    {
        "class" => Trim(text),
        "style" => Trim(text).Replace("; ", ";").Replace(": ", ":"),
        _ => text,
    };

    private List<Node> UseReference(Node value, string id)
    {
        value = BareOfTypes(value);
        if (value.Kind == K.Function || value.Kind == K.Ident && _constants.BindingOf(value) is { IsConstant: true })
        {
            return [Statement(Helper("use", value, Name(id)))];
        }

        var (found, isFunction) = Reference();
        var use = Helper("use", found, Name(id));
        var isTarget = value.Kind is K.Ident or K.Dot or K.Index && !Parser.IsOptionalChain(value);
        return [Var(Declarator(found.Text!, value)), Statement(isTarget ? Conditional(isFunction, use, Assign(value, Name(id))) : Binary("&&", isFunction, use))];
    }

    private void Listen(Part part, Attribute attribute, Node value)
    {
        var id = Name(part.Id!);
        var name = attribute.Name!;
        if (attribute.Prefix == "on")
        {
            part.Actions.Insert(0, Statement(Helper("addEventListener", id, String(attribute.NameAfterPrefix), value)));
            return;
        }

        if (attribute.Prefix == "oncapture")
        {
            part.Actions.Add(Statement(Call(Dot(part.Id!, "addEventListener"), String(attribute.NameAfterPrefix), value, Boolean(true))));
            return;
        }

        var type = name[2..].ToLowerInvariant();
        // A handler can also be a list with a function and what it is called with first.
        var list = value.Kind == K.Array && value.Items!.TrueForAll(i => i.Kind is not (K.Spread or K.Hole)) ? value.Items : null;
        var isFunction = list is not null || IsFunction(value);
        if (Html.DelegatedEvents.Contains(type))
        {
            part.HasEvents = true;
            if (!_events.Contains(type))
            {
                _events.Add(type);
            }

            if (list is [_, var data, ..])
            {
                part.Actions.Insert(0, Statement(Assign(Dot(part.Id!, $"$${type}Data"), data)));
            }

            part.Actions.Insert(0, Statement(isFunction ? Assign(Dot(part.Id!, $"$${type}"), list is null ? value : list.Count > 0 ? list[0] : Name("undefined"))
                : Helper("addEventListener", id, String(type), value, Boolean(true))));
            return;
        }

        if (list is [var handler, var first, ..])
        {
            value = Arrow(Call(handler, first, Name("e")), Name("e"));
        }
        else if (list is [var only])
        {
            value = only;
        }

        part.Actions.Insert(0, Statement(isFunction ? Call(Dot(part.Id!, "addEventListener"), String(type), value) : Helper("addEventListener", id, String(type), value)));
    }

    /// <summary>Whether it is known that a value is a function, also if it is in a variable.</summary>
    private bool IsFunction(Node value)
    {
        var asked = new HashSet<Node>();
        while (value.Kind == K.Ident && _constants.BindingOf(value) is { } binding && asked.Add(binding.Declarator))
        {
            if (binding.Kind == "function")
            {
                return true;
            }

            if (binding.Declarator is not { Kind: K.Declarator, B: { } init })
            {
                return false;
            }

            value = Bare(init);
        }

        return value.Kind == K.Function;
    }

    /// <summary>Attributes from {...props} and after it. The later ones win.</summary>
    private (List<Attribute> Others, Node Spread) TranslateSpread(string id, List<Attribute> attributes, bool isSvg, bool hasChildren)
    {
        var others = new List<Attribute>();
        var props = new Props(this);
        var hasSpread = false;
        foreach (var attribute in attributes)
        {
            if (attribute.Name is not { } name)
            {
                hasSpread = true;
                props.Spread(attribute.Value!);
            }
            else if ((hasSpread || attribute.IsCode && IsDynamic(attribute.Value!, new(HasMembers: true)))
                && name != "ref" && attribute.Prefix is not ("class" or "style" or "use" or "prop" or "attr" or "bool"))
            {
                if (attribute.IsCode)
                {
                    props.AddCode(name, attribute.Value!, hasElements: false);
                }
                else
                {
                    props.Add(name, attribute.Value ?? (Html.Properties.Contains(name) ? Boolean(true) : String("")));
                }
            }
            else
            {
                others.Add(attribute);
            }
        }

        return (others, Statement(Helper("spread", Name(id), props.Finish(), Boolean(isSvg), Boolean(hasChildren))));
    }

    /// <summary>What is known in a style is written in the HTML, and each of the rest is set by itself.</summary>
    private void SplitStyle(List<Attribute> attributes)
    {
        var known = new StringBuilder();
        foreach (var attribute in attributes.Where(a => a.Name == "style").ToList())
        {
            if (attribute.Value is { Kind: K.String })
            {
                known.Append(attribute.Value.Text!.EndsWith(';') ? attribute.Value.Text[..^1] : attribute.Value.Text).Append(';');
                attributes.Remove(attribute);
            }
            else if (attribute.Value is { Kind: K.Object } value)
            {
                var rest = value.Items!.FindAll(p =>
                {
                    if (p.Kind != K.Property || p.Is(F.Method | F.Computed))
                    {
                        return true;
                    }

                    var constant = _constants.ValueOf(p.B);
                    if (constant is string or double)
                    {
                        known.Append($"{KeyOf(p)}:{Constants.Show(constant)};");
                    }

                    return constant is not (string or double or Constants.Special.Null) && !(constant is Constants.Special.Undefined && p.B!.Kind == K.Ident);
                });
                if (rest.Count == 0)
                {
                    attributes.Remove(attribute);
                }
                else if (rest.Count < value.Items.Count)
                {
                    attribute.Value = Object(rest);
                    if (IsOnce(value))
                    {
                        _isOnce.Add(attribute.Value);
                    }
                }
            }
        }

        if (known.Length > 0)
        {
            attributes.Add(new("style", String(known.ToString()[..^1]), false));
        }

        Split(attributes, "style", p => p.Is(F.Computed) ? null : new($"style:{KeyOf(p)}", p.B, true), _ => true);
    }

    private void SplitClassList(List<Attribute> attributes) => Split(
        attributes,
        "classList",
        p => _constants.ValueOf(p.B) is not { } value ? new($"class:{KeyOf(p)}", p.B, true) : value is true or string { Length: > 0 } or Constants.Special.Object or double and not 0
            ? new("class", String(KeyOf(p)), false) : new("", null, false),
        p => !p.Is(F.Computed) && !(p.A!.Kind == K.String && p.A.Text!.AsSpan().ContainsAny(' ', ':')));

    /// <summary>Makes an attribute of each property. Those that have to stay together give nothing, and those that aren't needed one without a name.</summary>
    private void Split(List<Attribute> attributes, string name, Func<Node, Attribute?> split, Func<Node, bool> canSplit)
    {
        var index = attributes.FindIndex(a => a.Name == name && a is { IsCode: true, Value: { Kind: K.Object, Items: { } all } } && all.TrueForAll(p => p.Kind == K.Property && canSplit(p)));
        if (index < 0)
        {
            return;
        }

        var value = attributes[index].Value!;
        var isOnce = IsOnce(value);
        var rest = new List<Node>();
        var added = new List<Attribute>();
        foreach (var property in value.Items!)
        {
            if (split(property) is not { } attribute)
            {
                rest.Add(property);
                continue;
            }

            if (attribute.Name != "")
            {
                added.Add(attribute);
            }

            if (isOnce && attribute.Value is not null)
            {
                _isOnce.Add(Bare(attribute.Value));
            }
        }

        attributes.RemoveAt(index);
        attributes.InsertRange(index, rest.Count > 0 ? [new(name, Object(rest), true), .. added] : added);
    }

    private void JoinClasses(List<Attribute> attributes)
    {
        var classes = attributes.FindAll(a => a.Name is "class" or "className");
        if (classes.Count < 2)
        {
            return;
        }

        var parts = new List<(string?, Node?)>();
        foreach (var attribute in classes)
        {
            var space = attribute == classes[^1] ? "" : " ";
            if (attribute.IsCode)
            {
                parts.Add((null, Binary("||", attribute.Value!, String(""))));
                parts.Add((space, null));
            }
            else
            {
                parts.Add(((attribute.Value is null ? "" : Show(attribute.Value)) + space, null));
            }
        }

        (classes[0].Value, classes[0].IsCode) = classes.Exists(a => a.IsCode) ? (Join(parts), true) : (String(string.Concat(parts.Select(p => p.Item1))), false);
        attributes.RemoveAll(a => a != classes[0] && classes.Contains(a));
    }

    // Setting attributes

    /// <param name="change">What to set.</param>
    /// <param name="isLater">Whether it is set again when something has changed.</param>
    /// <param name="before">What the value was before.</param>
    private Node Set(Change change, bool isLater = false, Node? before = null)
    {
        var (name, value, element) = (change.Name, change.Value, change.Element);
        var id = Name(change.Id);
        var isSvg = Html.SvgElements.Contains(element);
        string? prefix = null;
        if (name.Split(':') is [var first, { Length: > 0 } second, ..] && Html.Prefixes.Contains(first))
        {
            (prefix, name) = (first, second);
        }

        switch (prefix, name)
        {
            case ("style", _):
                return Helper("setStyleProperty", id, String(name), value);
            case ("class", _):
                return Call(New(K.Dot, "toggle", Dot(change.Id, "classList")), String(name), isLater ? value : Not(Not(value)));
            case (_, "style" or "classList"):
                return before is null ? Helper(name, id, value) : Helper(name, id, value, before);
            case (_, "class") when !isSvg:
                return Helper("className", id, value);
            case (_, "textContent") when isLater:
                return Helper("setProperty", id, String("data"), value);
            case ("bool", _):
                return Helper("setBoolAttribute", id, String(name), value);
        }

        var isContent = Html.ContentProperties.Contains(name);
        var isProperty = Html.Properties.Contains(name);
        if (prefix != "attr" && (isContent || !isSvg && isProperty || change.IsCustom || prefix == "prop"))
        {
            if (change.IsCustom && !isContent && !isProperty && prefix != "prop")
            {
                // Such as some-name, which is the property someName.
                name = Regex.Replace(name.ToLowerInvariant(), "-([a-z])", m => m.Groups[1].Value.ToUpperInvariant());
            }

            name = Html.PropertyOf(name, element);
            return prefix == "prop" ? Assign(Dot(change.Id, name), value) : Helper("setProperty", id, String(name), value);
        }

        name = Html.AttributeOf(name);
        name = isSvg ? name : name.ToLowerInvariant();
        var space = name.StartsWith("xlink:", StringComparison.Ordinal) ? Html.Xlink : name.StartsWith("xml:", StringComparison.Ordinal) ? Html.Xml : null;
        return space is null ? Helper("setAttribute", id, String(name), value) : Helper("setAttributeNS", id, String(space), String(name), value);
    }

    /// <summary>Sets what can change. What has the same value as before isn't touched.</summary>
    private Node Update(List<Change> changes)
    {
        foreach (var (change, i) in changes.Select((d, i) => (d, i)).ToList())
        {
            if (change.Name.StartsWith("class:", StringComparison.Ordinal) && change.Value.Kind is not (K.True or K.False or K.Unary))
            {
                changes[i] = change with { Value = Not(Not(change.Value)) };
            }
        }

        if (changes is [var only])
        {
            var before = only.Name is "classList" or "style" ? Name("_$p") : null;
            var set = Set(only, isLater: true, before);
            return Helper("effect", before is null ? Arrow(set) : Arrow(set, before));
        }

        var values = Name("_p$");
        var (declarators, statements, properties) = (new List<Node>(), new List<Node>(), new List<Node>());
        foreach (var change in changes)
        {
            var value = Name(Unique("_v$"));
            var number = properties.Count;
            var name = "";
            do
            {
                name = ValueNames[number % ValueNames.Length] + name;
                number /= ValueNames.Length;
            }
            while (number > 0);

            var before = Dot(values.Text!, name);
            declarators.Add(Declarator(value.Text!, change.Value));
            properties.Add(Property(name, Name("undefined")));
            if (change.Name is "classList" or "style")
            {
                statements.Add(Statement(Assign(before, Set(change with { Value = value }, isLater: true, before))));
            }
            else
            {
                statements.Add(Statement(Binary("&&", Binary("!==", value, before), Set(change with { Value = Assign(before, value) }, isLater: true))));
            }
        }

        return Helper("effect", Arrow(Block([Var([.. declarators]), .. statements, Return(values)]), values), Object(properties));
    }
}
