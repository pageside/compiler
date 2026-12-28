namespace Pageside.Compiler;

/// <summary>
/// Adds what React needs to replace components while the page is open, and keep what is in their state. Each component is registered
/// with a name, and each function that uses hooks gets a signature. If the signature is another one than before, the state is lost.
/// It finds the same things as Babel's plugin react-refresh/babel.
/// </summary>
internal sealed class RefreshRewriter(Tree tree, Rewriter rewriter, string source, string file)
{
    // Nobody can have changed these, so they aren't a part of the signature.
    private static readonly HashSet<string> s_hooksInReact =
    [
        "useState", "useReducer", "useEffect", "useLayoutEffect", "useMemo", "useCallback", "useRef", "useContext", "useImperativeHandle", "useDebugValue",
        "useId", "useDeferredValue", "useTransition", "useInsertionEffect", "useSyncExternalStore", "useFormStatus", "useFormState", "useActionState",
        "useOptimistic",
    ];

    /// <summary>A function, or the file for what isn't in any.</summary>
    private sealed class Frame(Node node, Frame? outer)
    {
        public readonly Node Node = node;
        public readonly Frame? Outer = outer;
        public readonly List<(Node Callee, string Name, string Key)> Hooks = [];

        /// <summary>The variables for the signatures of the functions in it.</summary>
        public readonly List<string> Signs = [];

        /// <summary>What is in the parameters can't see variables in the body.</summary>
        public bool IsInParameters;
    }

    /// <param name="Position">Where to write it.</param>
    /// <param name="IsEnd">Whether it comes after something, and not before.</param>
    /// <param name="Depth">What is around something else has a lower number.</param>
    private readonly record struct Insertion(int Position, bool IsEnd, int Depth, int Order, string Text);

    private readonly string _register = tree.UniqueName("_register"), _sign = tree.UniqueName("_sign");
    private readonly List<(string Name, string Id)> _components = [];
    private readonly List<Insertion> _insertions = [];
    private readonly Dictionary<Node, (int Depth, List<string> Texts)> _after = [];
    private readonly List<Node> _path = [];
    private readonly Dictionary<Node, Scope> _scopes = [];
    private Frame _frame = new(tree.Program, null);
    private HashSet<string>? _elements;

    /// <summary>What has to be first in the file.</summary>
    public string Start => _insertions.Count == 0 ? ""
        : $"import {{ register as {_register}, sign as {_sign} }} from {Text.Quote(source)}; {Declare(_frame)}";

    /// <summary>What has to be last in the file.</summary>
    public string End => _components.Count == 0 ? ""
        : $"\nvar {string.Join(", ", _components.Select(c => c.Name))};\n{string.Concat(_components.Select(c => $"{_register}({c.Name}, {Text.Quote($"{file} {c.Id}")});\n"))}";

    public void Run()
    {
        foreach (var reference in tree.References)
        {
            _scopes[reference.Ident] = reference.Scope;
        }

        Visit(tree.Program);
        foreach (var (statement, (depth, texts)) in _after)
        {
            var inner = statement.Kind is K.ExportNamed or K.ExportDefault ? statement.A! : statement;
            var isClosed = tree.Source[statement.End - 1] == ';' || inner.Kind == K.Function && inner.Is(F.Declaration);
            Insert(statement.End, true, depth, $"{(isClosed ? "" : ";")} {string.Join(' ', texts)}");
        }

        foreach (var insertion in _insertions.OrderBy(i => i.Position).ThenByDescending(i => i.IsEnd)
            .ThenBy(i => i.IsEnd ? -i.Depth : i.Depth).ThenBy(i => i.IsEnd ? -i.Order : i.Order))
        {
            rewriter.Replace(insertion.Position, insertion.Position, insertion.Text);
        }
    }

    private void Visit(Node? node)
    {
        if (node is null)
        {
            return;
        }

        _path.Add(node);
        switch (node.Kind)
        {
            case K.Function:
                if (node.Is(F.Declaration) && node.A is { } name && IsComponent(name.Text!) && AtTop(_path.Count - 1) is { } own)
                {
                    After(own, $"{Register(name.Text!)} = {name.Text};");
                }

                _frame = new(node, _frame) { IsInParameters = true };
                node.Items?.ForEach(Visit);
                _frame.IsInParameters = false;
                Visit(node.B);
                Leave();
                break;
            case K.Var when node.Items is [{ A.Kind: K.Ident } declarator] && AtTop(_path.Count - 1) is { } place:
                RegisterVariable(declarator, place);
                VisitParts(node);
                break;
            case K.ExportDefault when Inner(node.A!) is { Kind: K.Call } call:
                Find("%default%", call, (id, found) => Insert(found.Start, false, (_path.Count - 1) * 4, $"{Register(id)} = "));
                VisitParts(node);
                break;
            case K.Call when HookOf(node) is { } hook && _frame.Outer is not null:
                _frame.Hooks.Add((Bare(node.A!), hook, KeyOf(node, hook)));
                VisitParts(node);
                break;
            default:
                VisitParts(node);
                break;
        }

        _path.RemoveAt(_path.Count - 1);
    }

    private void VisitParts(Node node)
    {
        Visit(node.A);
        Visit(node.B);
        Visit(node.C);
        Visit(node.D);
        for (var i = 0; i < node.Items?.Count; i++)
        {
            Visit(node.Items[i]);
        }
    }

    // Components

    private static bool IsComponent(string name) => name[0] is >= 'A' and <= 'Z';

    private string Register(string id)
    {
        var name = tree.UniqueName("_c");
        _components.Add((name, id));
        return name;
    }

    private void RegisterVariable(Node declarator, int place)
    {
        var name = declarator.A!.Text!;
        if (declarator.B is null || !IsComponent(name))
        {
            return;
        }

        var value = Inner(declarator.B);
        if (value.Kind is not (K.Function or K.Call or K.Tagged)
            || value is { Kind: K.Call, A: { Kind: K.Ident, Text: var callee } } && (callee!.StartsWith("require", StringComparison.Ordinal) || callee.StartsWith("import", StringComparison.Ordinal)))
        {
            return;
        }

        void Add(string id, Node node)
        {
            if (node == value)
            {
                After(place, $"{Register(id)} = {name};");
            }
            else
            {
                Insert(node.Start, false, (_path.Count - 1) * 4, $"{Register(id)} = ");
            }
        }

        // Such as styled.div``, which is a component if it is used as one.
        if (!Find(name, value, Add) && (_elements ??= Elements()).Contains(name))
        {
            Add(name, value);
        }
    }

    /// <summary>Finds the components in something like memo(forwardRef(() => ...)), from the inside out.</summary>
    private bool Find(string id, Node node, Action<string, Node> found)
    {
        node = Inner(node);
        switch (node.Kind)
        {
            case K.Ident:
                return IsComponent(node.Text!);
            // A function that gives another function isn't a component.
            case K.Function when !node.Is(F.Arrow) || Inner(node.B!) is not { Kind: K.Function, Flags: var flags } || (flags & F.Arrow) == 0:
                found(id, node);
                return true;
            case K.Call when node.Items is [var first, ..] && Bare(node.A!) is { Kind: K.Ident or K.Dot or K.Index } callee && !IsOptional(node):
                if (!Find($"{id}${SourceOf(callee)}", first, found))
                {
                    return false;
                }

                found(id, node);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The variables at the top of the file that are used as elements, such as A in &lt;A /> and jsx(A).</summary>
    private HashSet<string> Elements()
    {
        var names = new HashSet<string>();
        Look(tree.Program);
        return names;

        void Look(Node? node)
        {
            if (node is null)
            {
                return;
            }

            if (node.Kind == K.Jsx)
            {
                Add(node.A);
            }
            else if (node.Kind == K.Call && NameOf(node.A!) is "createElement" or "jsx" or "jsxs" or "jsxDEV")
            {
                node.Items!.ForEach(i => Add(Bare(i)));
            }

            Look(node.A);
            Look(node.B);
            Look(node.C);
            Look(node.D);
            node.Items?.ForEach(Look);
        }

        void Add(Node? node)
        {
            if (node is { Kind: K.Ident } && _scopes.GetValueOrDefault(node)?.Find(node.Text!)?.Scope == tree.Scope)
            {
                names.Add(node.Text!);
            }
        }
    }

    // Hooks

    private static string? HookOf(Node call) =>
        NameOf(call.A!) is { Length: > 3 } name && name.StartsWith("use", StringComparison.Ordinal) && name[3] is >= 'A' and <= 'Z' && !IsOptional(call) ? name : null;

    private static string? NameOf(Node callee) => Bare(callee) is { Kind: K.Ident or K.Dot } node ? node.Text : null;

    /// <summary>What makes the state another one: the name of the variable, and what the state is from the start.</summary>
    private string KeyOf(Node call, string hook)
    {
        var parent = _path.Count - 2;
        while (_path[parent].Kind == K.Paren)
        {
            parent--;
        }

        var key = _path[parent].Kind == K.Declarator ? SourceOf(_path[parent].A!) : "";
        return hook switch
        {
            "useState" when call.Items is [var first, ..] => $"{key}({SourceOf(Bare(first))})",
            "useReducer" when call.Items is [_, var second, ..] => $"{key}({SourceOf(Bare(second))})",
            _ => key,
        };
    }

    private void Leave()
    {
        var frame = _frame;
        var node = frame.Node;
        _frame = frame.Outer!;
        var call = "";
        if (frame.Hooks.Count > 0 && !node.Is(F.Method | F.Get | F.Set) && !(node.Is(F.Declaration) && (node.A is null || InList(_path.Count - 1) is null)))
        {
            var sign = tree.UniqueName("_s");
            var holder = _frame;
            while (holder.IsInParameters)
            {
                holder = holder.Outer!;
            }

            holder.Signs.Add(sign);
            call = $" {sign}();";
            var signature = SignatureOf(frame);
            var parent = _path.Count - 2;
            while (_path[parent].Kind is K.Paren or K.As)
            {
                parent--;
            }

            if (node.Is(F.Declaration))
            {
                After(InList(_path.Count - 1)!.Value, $"{sign}({node.A!.Text}, {signature});");
            }
            else if (_path[parent] is { Kind: K.Declarator, A: { Kind: K.Ident, Text: var name } } && InList(parent - 1) is { } place)
            {
                After(place, $"{sign}({name}, {signature});");
            }
            else
            {
                Around(_path.Count - 1, sign, signature);
                SignCallsAround(sign, signature);
            }
        }

        var start = call + (frame.Signs.Count > 0 ? $" {Declare(frame).TrimEnd()}" : "");
        if (start == "")
        {
            return;
        }

        var body = node.B!;
        var depth = (_path.Count - 1) * 4 + 2;
        if (body.Kind == K.Block)
        {
            var directive = body.Items!.TakeWhile(s => s is { Kind: K.ExprStmt, A.Kind: K.String }).LastOrDefault();
            Insert(directive?.End ?? body.Start + 1, false, depth, directive is null || tree.Source[directive.End - 1] == ';' ? start : $";{start}");
        }
        else
        {
            Insert(body.Start, false, depth, $"{{{start} return ");
            Insert(body.End, true, depth, "; }");
        }
    }

    /// <summary>What memo and others make of a function has the same signature as the function.</summary>
    private void SignCallsAround(string sign, string signature)
    {
        for (var i = _path.Count - 1; i > 0; i--)
        {
            var (node, parent) = (_path[i], _path[i - 1]);
            if (parent.Kind == K.Call && parent.A != node && !IsOptional(parent))
            {
                Around(i - 1, sign, signature);
            }
            else if (parent.Kind is not (K.Paren or K.As) && !(parent.Kind == K.Assign && parent.B == node))
            {
                return;
            }
        }
    }

    private string SignatureOf(Frame frame)
    {
        // It is a way to say that the state always should be lost.
        var isReset = tree.Source.Contains("@refresh reset", StringComparison.Ordinal);
        var others = new List<string>();
        foreach (var (callee, name, _) in frame.Hooks.Where(h => !s_hooksInReact.Contains(h.Name)))
        {
            var first = callee.Kind == K.Dot ? callee.A! : callee;
            if (first.Kind == K.Ident && IsKnownOutside(first))
            {
                others.Add(callee.Kind == K.Dot ? $"{first.Text}.{name}" : name);
            }
            else
            {
                // It can't be seen where the signature is, so it could have changed.
                isReset = true;
            }
        }

        var key = Text.Quote(string.Join('\n', frame.Hooks.Select(h => $"{h.Name}{{{h.Key}}}")));
        return key + (isReset || others.Count > 0 ? $", {(isReset ? "true" : "false")}" : "") + (others.Count > 0 ? $", () => [{string.Join(", ", others)}]" : "");
    }

    /// <summary>Whether something that is used directly in a function comes from outside of the function.</summary>
    private bool IsKnownOutside(Node ident)
    {
        var scope = _scopes[ident];
        while (scope.Symbols?.ContainsKey(ident.Text!) != true)
        {
            if (scope is { IsFunction: true, IsBody: false })
            {
                return scope.Parent?.Find(ident.Text!) is not null;
            }

            scope = scope.Parent!;
        }

        return false;
    }

    // Writing

    private string Declare(Frame frame) =>
        frame.Signs.Count == 0 ? "" : $"var {string.Join(", ", frame.Signs.Select(s => $"{s} = {_sign}()"))}; ";

    private void Insert(int position, bool isEnd, int depth, string text) => _insertions.Add(new(position, isEnd, depth, _insertions.Count, text));

    private void Around(int index, string sign, string signature)
    {
        Insert(_path[index].Start, false, index * 4 + 1, $"{sign}(");
        Insert(_path[index].End, true, index * 4 + 1, $", {signature})");
    }

    /// <summary>What is written last comes first.</summary>
    private void After(int statement, string text)
    {
        if (!_after.TryGetValue(_path[statement], out var after))
        {
            _after[_path[statement]] = after = (statement * 4, []);
        }

        after.Texts.Insert(0, text);
    }

    /// <summary>The place in the path of the statement that something is in, if the statement is at the top of the file.</summary>
    private int? AtTop(int index) => InList(index) is { } place && _path[place - 1].Kind == K.Program ? place : null;

    /// <summary>The place in the path of a declaration, or of the export that it is in, if something can be written after it.</summary>
    private int? InList(int index)
    {
        index = _path[index - 1].Kind is K.ExportNamed or K.ExportDefault ? index - 1 : index;
        return _path[index - 1].Kind is K.Program or K.Block or K.Case ? index : null;
    }

    private string SourceOf(Node node) => tree.Source[node.Start..node.End];

    private static Node Bare(Node node) => node.Kind == K.Paren ? Bare(node.A!) : node;

    /// <summary>Without parentheses and types.</summary>
    private static Node Inner(Node node) => node.Kind is K.Paren or K.As ? Inner(node.A!) : node;

    private static bool IsOptional(Node? node) => node?.Kind is K.Call or K.Dot or K.Index && (node.Is(F.Optional) || IsOptional(node.A));
}
