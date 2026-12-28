using System.Text;

namespace Pageside.Compiler;

/// <summary>
/// Turns elements into what SolidJS makes them from. In the browser that is a template with all that never changes, which is copied, and
/// calls that put the rest in it. On the server it is the texts around what changes. Both find the same things as Babel's plugin
/// babel-plugin-jsx-dom-expressions, so that the browser can continue with what the server has written.
/// </summary>
internal sealed partial class SolidRewriter(Tree tree, Rewriter rewriter, bool isServer)
{
    private const string Module = "solid-js/web";

    // These don't have to be imported.
    private static readonly HashSet<string> s_builtIns = ["For", "Show", "Switch", "Match", "Suspense", "SuspenseList", "Portal", "Index", "Dynamic", "ErrorBoundary"];

    private readonly Constants _constants = new(tree);
    private readonly Dictionary<string, string> _imports = [];
    private readonly Dictionary<string, int> _names = [];
    private readonly List<(string Name, Node Value)> _templates = [];
    private readonly Dictionary<string, string> _templateNames = [];
    private readonly List<string> _events = [];
    private readonly HashSet<Node> _done = [], _isOnce = [], _renamed = [];

    /// <summary>What an element or something in it becomes.</summary>
    private sealed class Part
    {
        /// <summary>The name of the element in HTML.</summary>
        public string? Element { get; init; }

        /// <summary>The HTML. On the server, there is a value between each of the texts.</summary>
        public List<StringBuilder> Html { get; init; } = [new()];

        public List<Node> Values { get; } = [];

        /// <summary>The variable that has the element.</summary>
        public string? Id { get; set; }

        /// <summary>The variables for the elements inside it.</summary>
        public List<Node> Declarators { get; } = [];

        /// <summary>What has to be done with them. For something that isn't an element, the first is what it becomes.</summary>
        public List<Node> Actions { get; } = [];

        /// <summary>The attributes that are set again when something has changed.</summary>
        public List<Change> Changes { get; } = [];

        public List<Node> LastActions { get; } = [];

        public bool IsText { get; init; }

        /// <summary>Whether it is a function that has to be called each time that something has changed.</summary>
        public bool IsDynamic { get; init; }

        /// <summary>Whether it is made by a function that escapes what is in it.</summary>
        public bool IsEscaped { get; init; }

        public bool IsSvg { get; init; }

        public bool HasCustomElement { get; set; }

        public bool IsImported { get; set; }

        public bool HasTemplate { get; set; } = true;

        public bool HasEvents { get; set; }

        /// <summary>The elements that need an end tag, because something comes after them.</summary>
        public HashSet<string>? Closed { get; set; }
    }

    /// <summary>An attribute that is set on an element.</summary>
    /// <param name="IsCustom">Whether the element isn't in HTML, and may have any property.</param>
    private sealed record Change(string Id, string Name, Node Value, string Element, bool IsCustom);

    /// <param name="IsTop">Whether it isn't inside another element.</param>
    /// <param name="IsLast">Whether it is the last one in its element.</param>
    /// <param name="NeedsId">Whether anything has to be done with it, or with what comes after it.</param>
    /// <param name="Closed">See <see cref="Part.Closed"/>.</param>
    /// <param name="IsRaw">Whether it is inside a script or a style, where nothing is escaped.</param>
    /// <param name="IsInComponent">Whether it is right inside a component.</param>
    /// <param name="IsInFragment">Whether it is right inside a fragment.</param>
    /// <param name="IsHydrated">Whether the browser continues with it.</param>
    private sealed record Place(bool IsTop = false, bool IsLast = false, bool NeedsId = true, HashSet<string>? Closed = null, bool IsRaw = false,
        bool IsInComponent = false, bool IsInFragment = false, bool IsHydrated = true);

    /// <summary>An attribute, or {...props} if it has no name.</summary>
    private sealed class Attribute(string? name, Node? value, bool isCode)
    {
        public string? Name { get; set; } = name;

        public Node? Value { get; set; } = value;

        /// <summary>The name in the code that use:name stands for.</summary>
        public Node? Used { get; init; }

        /// <summary>Whether the value is written as code, and not as a text.</summary>
        public bool IsCode { get; set; } = isCode;

        public string? Prefix => Name?.IndexOf(':') is > 0 and var end ? Name[..end] : null;

        public string NameAfterPrefix => Name![(Name.IndexOf(':') + 1)..];

        public bool HasKnownPrefix => Prefix is { } prefix && Html.Prefixes.Contains(prefix);
    }

    /// <summary>What has to be first in the file.</summary>
    public string Start
    {
        get
        {
            if (_imports.Count == 0)
            {
                return "";
            }

            var output = new Output();
            output.Write($"import {{ {string.Join(", ", _imports.Select(i => $"{i.Key} as {i.Value}"))} }} from \"{Module}\"; ");
            for (var i = 0; i < _templates.Count; i++)
            {
                output.Write($"{(i == 0 ? "var " : ", ")}{_templates[i].Name} = ");
                Write(output, _templates[i].Value, Printer.Assign);
            }

            return output.Write(_templates.Count > 0 ? "; " : "").ToString();
        }
    }

    /// <summary>What has to be last in the file.</summary>
    public string End => _events.Count == 0 ? "" : $"\n{Import("delegateEvents")}([{string.Join(", ", _events.Select(Text.Quote))}]);\n";

    public void Run()
    {
        var end = 0;
        foreach (var node in tree.Jsx.OrderBy(j => j.Start))
        {
            // Each takes care of what it has inside it.
            if (node.Start >= end)
            {
                Translate(node);
                end = node.End;
            }
        }

        if (_events.Count > 0)
        {
            Import("delegateEvents");
        }
    }

    private void Translate(Node node)
    {
        var self = This(node);
        var result = Finish(node.A is null ? TranslateFragment(node) : TranslateElement(node, new(IsTop: true, IsLast: true)), isWrapped: false, node);
        TranslateInside(result);
        if (self is not null)
        {
            // Inside a property of a component, this is something else.
            result = Call(Arrow(result, Name(self)), New(K.This));
        }

        rewriter.Replace(node.Start, node.End, () => Write(rewriter.Output, result, Printer.Call));
    }

    /// <summary>Elements inside expressions. What is left out of the result isn't translated.</summary>
    private void TranslateInside(Node? node)
    {
        if (node is null)
        {
            return;
        }

        if (node.Kind == K.Jsx)
        {
            if (_done.Add(node))
            {
                Translate(node);
            }

            return;
        }

        TranslateInside(node.A);
        TranslateInside(node.B);
        TranslateInside(node.C);
        TranslateInside(node.D);
        node.Items?.ForEach(TranslateInside);
    }

    /// <summary>Gives this another name, if it is used, and tells which.</summary>
    private string? This(Node element)
    {
        string? name = null;
        Visit(element);
        return name;

        void Visit(Node? node)
        {
            if (node is null || node.Kind is K.Class || node.Kind == K.Function && !node.Is(F.Arrow))
            {
                return;
            }

            if (node.Kind == K.This && _renamed.Add(node))
            {
                name ??= Unique("_self$");
                rewriter.Replace(node.Start, node.End, name);
            }

            Visit(node.A);
            Visit(node.B);
            Visit(node.C);
            Visit(node.D);
            node.Items?.ForEach(Visit);
        }
    }

    // Names

    private string Unique(string name)
    {
        while (true)
        {
            var number = _names[name] = _names.GetValueOrDefault(name) + 1;
            var unique = number == 1 ? name : $"{name}{number}";
            if (tree.UniqueName(unique) == unique)
            {
                return unique;
            }
        }
    }

    private string Import(string name)
    {
        if (!_imports.TryGetValue(name, out var local))
        {
            _imports[name] = local = Unique($"_${name}");
        }

        return local;
    }

    private Node Helper(string name, params ReadOnlySpan<Node> arguments) => Call(Name(Import(name)), arguments);

    /// <summary>The variable for a template. Two that are the same have one.</summary>
    private string Template(string key, Func<Node> value)
    {
        if (!_templateNames.TryGetValue(key, out var name))
        {
            _templateNames[key] = name = Unique("_tmpl$");
            _templates.Add((name, value()));
        }

        return name;
    }

    // Elements

    private static bool IsComponent(Node element) => element.A is { Kind: not K.JsxName };

    private static bool IsEmpty(Node child) => child is { Kind: K.JsxExpression, A: null };

    private static bool IsSpace(char c) => c == '\ufeff' || c != '\u0085' && char.IsWhiteSpace(c);

    /// <summary>What is inside an element, without comments and the lines between other things.</summary>
    private static List<Node> ChildrenOf(Node element, IEnumerable<Node>? children = null)
    {
        var all = new List<Node>();
        foreach (var child in children ?? element.Items!)
        {
            if (child is { Kind: K.Jsx, A: null } && element.A is { Kind: K.JsxName })
            {
                // A fragment doesn't mean anything inside an element.
                all.AddRange(ChildrenOf(element, child.Items));
            }
            else if (!IsEmpty(child) && !(child.Kind == K.JsxText && child.Text![0] is '\n' or '\r' && child.Text.All(IsSpace)))
            {
                all.Add(child);
            }
        }

        return all;
    }

    /// <summary>Whether there is more than one, so that each needs something that tells where it is.</summary>
    private static bool HasMany(List<Node> children) =>
        children.Count(c => c.Kind != K.JsxText || !c.Text!.All(IsSpace) || c.Text!.All(t => t == ' ')) > 1;

    private static List<Attribute> AttributesOf(Node element) => [.. element.B!.Items!.Select(a => a switch
    {
        { Kind: K.Spread } => new Attribute(null, Bare(a.A!), true),
        { A: { Kind: K.String } text } when text.End == a.End => new(a.Text, String(text.Text!), false) { Used = a.B },
        _ => new(a.Text, a.A is null ? null : Bare(a.A), a.A is not null) { Used = a.B },
    })];

    /// <summary>Puts lines together, with one space between words.</summary>
    private static string Trim(string text)
    {
        text = text.Replace("\r", "");
        if (text.Contains('\n'))
        {
            text = string.Join(' ', text.Split('\n').Select((line, i) => i > 0 ? line[line.TakeWhile(IsSpace).Count()..] : line).Where(l => !l.All(IsSpace)));
        }

        var trimmed = new StringBuilder();
        foreach (var c in text)
        {
            if (!IsSpace(c))
            {
                trimmed.Append(c);
            }
            else if (trimmed.Length == 0 || trimmed[^1] != ' ')
            {
                trimmed.Append(' ');
            }
        }

        return trimmed.ToString();
    }

    /// <summary>What is in a script or a style in HTML isn't escaped. In SVG it is.</summary>
    private static bool IsRaw(string element, List<Node> outer)
    {
        if (element is not ("script" or "style"))
        {
            return false;
        }

        var inside = outer.Count == 0 ? "" : outer[0].A!.Text!;
        var space = Html.SvgElements.Contains(inside) ? "svg" : Html.MathElements.Contains(inside) ? "math" : "html";
        foreach (var node in outer)
        {
            var name = node.A!.Text!;
            space = space switch
            {
                "html" => name is "svg" or "math" ? name : space,
                "svg" => name == "foreignObject" ? "html" : space,
                _ => Html.MathTextElements.Contains(name) || name == "annotation-xml" && node.B!.Items!.Exists(a => a is { Text: "encoding", A: { Kind: K.String, Text: var type } }
                    && type!.ToLowerInvariant() is "text/html" or "application/xhtml+xml") ? "html" : space,
            };
        }

        return space == "html";
    }

    // The elements around what is being translated, up to a component.
    private readonly List<Node> _outer = [];

    /// <summary>Something inside an element, a component or a fragment. It is nothing if it is an empty text.</summary>
    private Part? TranslateChild(Node node, Place place, bool isInElement)
    {
        if (node.Kind == K.Jsx)
        {
            _done.Add(node);
            return node.A is null ? TranslateFragment(node) : TranslateElement(node, place);
        }

        var constant = node.Kind == K.JsxExpression && isInElement && node.A!.Kind != K.Sequence && _constants.ValueOf(node.A) is { } known and (string or double)
            ? Constants.Show(known) : null;
        if (node.Kind == K.JsxText || constant is not null)
        {
            var text = constant is null ? Trim(place.IsRaw ? Decode(node.Text!) : node.Text!) : place.IsRaw ? constant : Html.Escape(constant);
            return text == "" ? null : new() { IsText = true, Html = [new(text)], Id = place.NeedsId && !isServer ? Unique("_el$") : null };
        }

        var value = Bare(node.A!);
        if (!IsDynamic(value, new(HasMembers: true, HasElements: place.IsInComponent && node.Kind == K.JsxExpression, IsNative: !place.IsInComponent)))
        {
            return new() { Actions = { value } };
        }

        Node function;
        if (node.Kind == K.Spread)
        {
            function = Arrow(value);
        }
        else if (!isServer && IsCondition(value))
        {
            function = TranslateCondition(value, isInline: place.IsInComponent || place.IsInFragment);
        }
        else if (!place.IsInComponent && (!isServer || place.IsInFragment) && IsSimpleCall(value))
        {
            function = value.A!;
        }
        else
        {
            function = Arrow(value);
        }

        return new() { Actions = { function }, IsDynamic = true };
    }

    private Part TranslateElement(Node node, Place place)
    {
        if (IsComponent(node))
        {
            var outer = _outer.ToList();
            _outer.Clear();
            var component = TranslateComponent(node);
            _outer.AddRange(outer);
            return component;
        }

        // It doesn't matter if it is known what it is around when it isn't inside anything.
        if (place.IsTop)
        {
            var outer = _outer.ToList();
            _outer.Clear();
            var top = isServer ? TranslateForServer(node, place) : TranslateForBrowser(node, place);
            _outer.AddRange(outer);
            return top;
        }

        return isServer ? TranslateForServer(node, place) : TranslateForBrowser(node, place);
    }

    private Node Finish(Part part, bool isWrapped, Node node) => isServer ? FinishForServer(part, node) : FinishForBrowser(part, isWrapped);

    private Part TranslateFragment(Node node)
    {
        var children = new List<Node>();
        foreach (var child in ChildrenOf(node))
        {
            if (child.Kind == K.JsxText)
            {
                if (Decode(Trim(child.Text!)) is { Length: > 0 } text)
                {
                    children.Add(String(text));
                }
            }
            else
            {
                children.Add(Finish(TranslateChild(child, new(IsTop: true, IsInFragment: true, IsLast: true), isInElement: false)!, isWrapped: true, child));
            }
        }

        return new() { Actions = { children is [var only] ? only : List(children) } };
    }

    // Components

    private Part TranslateComponent(Node node)
    {
        var name = node.A!;
        if (name is { Kind: K.Ident, Text: { } text } && s_builtIns.Contains(text) && _constants.SymbolOf(name) is null)
        {
            name = Name(Import(text));
        }

        var hasChildren = node.Items!.Count > 0;
        var props = new Props(this);
        foreach (var attribute in AttributesOf(node))
        {
            if (attribute.Name is null)
            {
                props.Spread(attribute.Value!);
            }
            else if (attribute.Name == "children" && hasChildren)
            {
                continue;
            }
            else if (!attribute.IsCode)
            {
                props.Add(attribute.Name, attribute.Value is null ? Boolean(true) : attribute.Value);
            }
            else if (attribute.Name != "ref")
            {
                props.AddCode(attribute.Name, attribute.Value!, hasElements: true);
            }
            else if (!isServer && ReferenceTo(attribute.Value!) is { } reference)
            {
                props.Add(reference);
            }
        }

        if (TranslateChildrenOfComponent(ChildrenOf(node)) is var (children, isDynamic))
        {
            if (isDynamic)
            {
                props.Add(Getter("children", children is { Kind: K.Call, Items: [{ Kind: K.Function } inside, ..] } ? inside.B! : children.Kind == K.Function ? children.B! : children));
            }
            else
            {
                props.Add("children", children);
            }
        }

        return new() { Actions = { Helper("createComponent", name, props.Finish()) } };
    }

    /// <summary>The properties of a component. Those that can change are read each time that they are used.</summary>
    private sealed class Props(SolidRewriter rewriter)
    {
        private readonly List<Node> _parts = [];
        private List<Node> _last = [];
        private bool _hasDynamicSpread;

        public bool IsEmpty => _parts.Count == 0 && _last.Count == 0;

        public void Add(Node property) => _last.Add(property);

        public void Add(string name, Node value) => _last.Add(Property(name, value));

        public void AddCode(string name, Node value, bool hasElements, bool hasConditions = true)
        {
            if (!rewriter.IsDynamic(value, new(HasMembers: true, HasElements: hasElements)))
            {
                Add(name, value);
            }
            else if (hasConditions && IsCondition(value))
            {
                Add(Getter(name, rewriter.TranslateCondition(value, isInline: true).B!));
            }
            else
            {
                Add(Getter(name, hasElements && value is { Kind: K.Call, Items.Count: 0 } && Bare(value.A!) is { Kind: K.Function, Items.Count: 0 } function && function.Is(F.Arrow)
                    && !function.Is(F.Async) ? function.B! : value));
            }
        }

        public void Spread(Node value, bool isOnce = false)
        {
            End();
            if (rewriter.IsDynamic(value, new(HasMembers: true)))
            {
                _hasDynamicSpread = true;
                value = IsSimpleCall(value) ? value.A! : Arrow(value);
            }

            _parts.Add(isOnce ? Object([New(K.Spread, a: value)]) : value);
        }

        private void End()
        {
            if (_last.Count > 0)
            {
                _parts.Add(Object(_last));
                _last = [];
            }
        }

        public Node Finish()
        {
            End();
            return _parts.Count == 0 ? Object([]) : _parts is [var only] && !_hasDynamicSpread ? only : rewriter.Helper("mergeProps", [.. _parts]);
        }
    }

    private (Node Value, bool IsDynamic)? TranslateChildrenOfComponent(List<Node> children)
    {
        if (children.Count == 0)
        {
            return null;
        }

        var isDynamic = false;
        var values = new List<Node>();
        var last = children[0];
        foreach (var child in children)
        {
            if (child.Kind == K.JsxText)
            {
                if (Decode(Trim(child.Text!)) is { Length: > 0 } text)
                {
                    last = child;
                    values.Add(String(text));
                }

                continue;
            }

            last = child;
            var part = TranslateChild(child, new(IsTop: true, IsInComponent: true, IsLast: true), isInElement: false)!;
            isDynamic |= part.IsDynamic;
            if (isServer && children.Count > 1 && part is { IsDynamic: true, Actions: [{ Kind: K.Function } function, ..] })
            {
                part.Actions[0] = function.B!;
            }

            values.Add(Finish(part, children.Count > 1, child));
        }

        if (values.Count != 1)
        {
            return (Arrow(List(values)), true);
        }

        return last.Kind != K.Jsx ? (values[0], isDynamic)
            : (values[0] is { Kind: K.Call, Items.Count: 0, A: { Kind: not K.Ident } function } ? function : Arrow(values[0]), true);
    }

    /// <summary>
    /// The property ref of a component. It is called with the element. If it is a variable and not a function, the variable gets the
    /// element.
    /// </summary>
    private Node? ReferenceTo(Node value)
    {
        value = BareOfTypes(value);
        var isConstant = value.Kind == K.Ident && _constants.BindingOf(value) is { IsConstant: true };
        if (isConstant || value.Kind == K.Function)
        {
            return Property("ref", value);
        }

        if (value.Kind is not (K.Ident or K.Dot or K.Index or K.Call))
        {
            return null;
        }

        var element = Name("r$");
        var (found, isFunction) = Reference();
        var call = Call(found, element);
        var otherwise = value.Kind == K.Call || value.A is { } inside && Parser.IsOptionalChain(inside) ? null : Parser.IsOptionalChain(value)
            ? Binary("&&", Not(Not(value.A!)), Assign(New(value.Kind, value.Text, value.A, value.B), element))
            : Assign(value, element);
        var body = Block([Var(Declarator(found.Text!, value)), Statement(otherwise is null ? Binary("&&", isFunction, call) : Conditional(isFunction, call, otherwise))]);
        return New(K.Property, a: String("ref"), b: New(K.Function, b: body, items: [element], flags: F.Method), flags: F.Method);
    }

    private (Node Found, Node IsFunction) Reference()
    {
        var found = Name(Unique("_ref$"));
        return (found, Binary("===", New(K.Unary, "typeof", found), String("function")));
    }

    // Expressions

    private static Node Bare(Node node) => node.Kind == K.Paren ? Bare(node.A!) : node;

    private static Node BareOfTypes(Node node) => node.Kind is K.Paren or K.As ? BareOfTypes(node.A!) : node;

    private static bool IsLogical(Node node) => node is { Kind: K.Binary, Text: "&&" or "||" or "??" };

    private static bool IsCondition(Node node) => node.Kind == K.Conditional || IsLogical(node);

    /// <summary>Such as count(), where count itself is a function that can be called later.</summary>
    private static bool IsSimpleCall(Node node) => node is { Kind: K.Call, Items.Count: 0 } && !Parser.IsOptionalChain(node) && Bare(node.A!).Kind is not (K.Call or K.Dot or K.Index);

    /// <param name="HasMembers">Whether what is read from an object can change, such as props.name.</param>
    /// <param name="HasElements">Whether elements count.</param>
    /// <param name="IsNative">Whether it is right inside an element in HTML. The server only writes it once.</param>
    private readonly record struct Asked(bool HasMembers = false, bool HasElements = false, bool IsNative = false);

    /// <summary>Whether the value can be another one later. Nothing is known about what a function does, so a call always can.</summary>
    private bool IsDynamic(Node node, Asked asked)
    {
        var hasCalls = !(isServer && asked.IsNative);
        var hasMembers = asked.HasMembers && hasCalls;
        node = Bare(node);
        if (node.Kind == K.Function || IsOnce(node))
        {
            return false;
        }

        if (hasMembers && node.Kind is K.Dot or K.Index && Bare(node.A!) is { Kind: K.Ident } name && !node.Is(F.Optional)
            && _constants.BindingOf(name) is { Kind: "import", Declarator.Text: "*" } && (node.Kind == K.Dot || !IsDynamic(node.B!, asked)))
        {
            return false;
        }

        return node.Kind == K.Tagged && hasCalls || Has(node);

        bool Has(Node? node)
        {
            switch (node?.Kind)
            {
                case null or K.Class:
                    return node?.B is { } extends && Has(extends);
                case K.Function:
                    return false;
                case K.Property when node.Is(F.Method):
                    return node.Is(F.Computed) && Has(node.A);
                case K.Call or K.ImportCall when hasCalls:
                case K.Dot or K.Index or K.Spread when hasMembers:
                case K.Binary when hasMembers && node.Text == "in":
                    return true;
                case K.Jsx:
                    return asked.HasElements && (node.A is not null || node.Items!.Count > 0);
                default:
                    return Has(node.A) || Has(node.B) || Has(node.C) || Has(node.D) || node.Items?.Exists(Has) == true;
            }
        }
    }

    /// <summary>Whether there is a comment before it that says that it never changes, as in {/* @once */ props.name}.</summary>
    private bool IsOnce(Node node)
    {
        if (_isOnce.Contains(node))
        {
            return true;
        }

        var before = node.Start < 0 ? default : tree.Source.AsSpan(0, node.Start).TrimEnd();
        return before.EndsWith("*/") && before.LastIndexOf("/*") is >= 0 and var start && before[(start + 2)..^2].Trim() is "@once";
    }

    /// <summary>
    /// A function for a condition, where what is after it only runs again when the condition is another one. Its value is kept in a memo, so
    /// a ? b : c isn't made again each time that something in a has changed.
    /// </summary>
    /// <param name="value">The condition.</param>
    /// <param name="isInline">Whether the memo is made where it is used, because what is around it only runs once.</param>
    private Node TranslateCondition(Node value, bool isInline)
    {
        var (result, memo) = Split(value, isInline);
        return memo is null ? Arrow(result) : Call(Arrow(Block([memo, Return(Arrow(result))])));
    }

    private (Node Result, Node? Memo) Split(Node value, bool isInline)
    {
        value = Bare(value);
        var asked = new Asked(HasMembers: true, HasElements: true);
        if (value.Kind == K.Conditional)
        {
            if (!IsDynamic(value.B!, asked) && !IsDynamic(value.C!, asked) || !IsDynamic(value.A!, new(HasMembers: true)))
            {
                return (value, null);
            }

            var (test, memo) = Remember(value.A!, isInline);
            return (Conditional(test, Inner(value.B!), Inner(value.C!)), memo);
        }

        if (IsLogical(value))
        {
            // Such as a && <A/> || <B/>
            var found = value;
            while (found.Text != "&&" && IsLogical(Bare(found.A!)))
            {
                found = Bare(found.A!);
            }

            if (found.Text == "&&" && IsDynamic(found.B!, asked) && IsDynamic(found.A!, new(HasMembers: true)))
            {
                var (test, memo) = Remember(found.A!, isInline);
                return (Replace(value), memo);

                Node Replace(Node node) => node == found ? Binary("&&", test, node.B!) : Binary(node.Text!, Replace(Bare(node.A!)), node.B!);
            }
        }

        return (value, null);

        Node Inner(Node node) => IsCondition(Bare(node)) ? Split(node, isInline: true).Result : node;
    }

    private (Node Value, Node? Memo) Remember(Node test, bool isInline)
    {
        test = Bare(test);
        test = test.Kind == K.Binary && !IsLogical(test) ? test : Not(Not(test));
        var memo = Helper("memo", Arrow(test));
        if (isInline)
        {
            return (Call(memo), null);
        }

        var name = Unique("_c$");
        return (Call(Name(name)), Var(Declarator(name, memo)));
    }

    /// <summary>Texts and numbers that are known are written as they are.</summary>
    private Node Inline(Node value)
    {
        value = Bare(value);
        if (value.Kind is K.String or K.Number or K.True or K.False or K.Null)
        {
            return value;
        }

        if (value.Kind == K.Object)
        {
            var items = value.Items!.ConvertAll(p => p.Kind != K.Property || p.Is(F.Method) || Inline(p.B!) is var inlined && inlined == p.B ? p
                : New(K.Property, a: p.A, b: Inline(p.B!), flags: p.Flags & ~F.Shorthand));
            var isOnce = IsOnce(value);
            if (!items.SequenceEqual(value.Items))
            {
                value = Object(items);
                if (isOnce)
                {
                    _isOnce.Add(value);
                }
            }

            return value;
        }

        return _constants.ValueOf(value) switch
        {
            string text => String(text),
            double number when double.IsFinite(number) => Number(number),
            bool isTrue => Boolean(isTrue),
            _ => value,
        };
    }

    private static string KeyOf(Node property) => property.A!.Kind == K.Number ? Constants.Show(Printer.ValueOf(property.A.Text!) ?? 0) : property.A.Text!;

    private static bool IsText(Node? value) => value?.Kind is K.String or K.Number;

    /// <summary>The text of a value that is written in the source.</summary>
    private static string Show(Node value) => value.Kind switch
    {
        K.String => value.Text!,
        K.Number => Printer.ValueOf(value.Text!) is { } number ? Constants.Show(number) : value.Text!,
        K.True => "true",
        K.False => "false",
        _ => "",
    };

    /// <summary>Classes from more than one attribute, as one text with values in it.</summary>
    private Node Join(List<(string? Text, Node? Value)> parts)
    {
        var (texts, values) = (new List<StringBuilder> { new() }, new List<Node>());
        foreach (var (text, value) in parts)
        {
            texts[^1].Append(text?.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${").Replace("\r", "\\r").Replace("\n", "\\n"));
            if (value is not null)
            {
                values.Add(value);
                texts.Add(new());
            }
        }

        var node = New(K.Template, items: values);
        _constants.Templates[node] = texts.ConvertAll(t => t.ToString());
        return node;
    }

    private static string Decode(string text) => text.Contains('&') ? System.Net.WebUtility.HtmlDecode(text) : text;
}
