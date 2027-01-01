namespace Pageside.Compiler;

/// <summary>Gives variables short names. Those that are used most get the shortest.</summary>
internal sealed class Renamer
{
    private const string Letters = "etnriaoscludfpmhg_vybxSCwTEDOkAjMNPFILRzBVHUWGKqJYXZQ$";
    private const string Digits = "0123456789";

    // Words that a variable can't be called in a module.
    private static readonly HashSet<string> s_reserved =
    [
        .. Enumerable.Range((int)T.Break, T.With - T.Break + 1).Select(t => ((T)t).ToString().ToLowerInvariant()),
        "let", "static", "yield", "await", "async", "of", "implements", "interface", "package", "private", "protected", "public", "arguments", "eval",
        "undefined", "NaN", "Infinity", "as", "get", "set",
    ];

    private readonly Tree _tree;
    private readonly Dictionary<Symbol, List<Node>> _idents = [];
    private readonly Dictionary<Node, Symbol> _symbols = [];
    private readonly HashSet<string> _taken = [.. s_reserved];
    private readonly HashSet<Symbol> _kept = [];
    private readonly List<(Node Node, int Depth)> _labels = [];

    /// <summary>The private names in a class.</summary>
    /// <param name="Around">The class that it is inside. Its names can be used here too.</param>
    /// <param name="First">How many names there are in the classes around.</param>
    private sealed record PrivateNames(PrivateNames? Around, int First, Dictionary<string, List<Node>> Uses)
    {
        /// <summary>Whether there is an eval in it, which can use the names that it has now.</summary>
        public bool IsKept { get; set; }
    }

    private readonly List<PrivateNames> _privateNames = [];
    private PrivateNames? _class;

    // What calls eval, and what is in with. There, names can be used in ways that can't be seen here.
    private readonly HashSet<Node> _evals = [], _inWith = [];
    private bool _hasEval;

    /// <param name="tree">What to change the names in.</param>
    /// <param name="isInside">Whether nothing else can see the variables at the top, as in a module.</param>
    public Renamer(Tree tree, bool isInside)
    {
        _tree = tree;
        var present = new HashSet<Node>();
        Find(tree.Program);
        foreach (var (ident, scope, _) in tree.References)
        {
            // Some of the code can have been left out.
            if (!present.Contains(ident))
            {
                continue;
            }

            if (scope.Find(ident.Text!) is not { } symbol)
            {
                _taken.Add(ident.Text!);
                continue;
            }

            _symbols[ident] = symbol;
            if (!_idents.TryGetValue(symbol, out var idents))
            {
                _idents[symbol] = idents = [];
                if (!isInside && symbol.Scope == tree.Scope)
                {
                    _kept.Add(symbol);
                }
            }

            idents.Add(ident);
        }

        Visit(tree.Program, []);
        foreach (var (ident, scope, _) in tree.References)
        {
            if (_inWith.Contains(ident) && _symbols.TryGetValue(ident, out var used))
            {
                _kept.Add(used);
            }

            for (var around = _evals.Contains(ident) ? scope : null; around is not null; around = around.Parent)
            {
                _kept.UnionWith(around.Symbols?.Values ?? Enumerable.Empty<Symbol>());
            }
        }

        void Find(Node? node)
        {
            if (node is null)
            {
                return;
            }

            if (node.Kind == K.Ident)
            {
                present.Add(node);
            }

            _hasEval |= node.IsEval;

            Find(node.A);
            Find(node.B);
            Find(node.C);
            Find(node.D);
            node.Items?.ForEach(Find);
        }
    }

    private void Visit(Node? node, List<string> labels)
    {
        if (node is null)
        {
            return;
        }

        switch (node.Kind)
        {
            case K.Call when node.IsEval:
                _evals.Add(node.A!);
                for (var around = _class; around is not null; around = around.Around)
                {
                    around.IsKept = true;
                }

                break;
            case K.With:
                AddIdents(node.D);
                break;
            case K.Function or K.Class:
                if (node.A is not null && !node.Is(F.Declaration) && _symbols[node.A].Uses == 0 && !_hasEval)
                {
                    _idents[_symbols[node.A]].Remove(node.A);
                    node.A = null;
                }

                labels = node.Kind == K.Function ? [] : labels;
                break;
            case K.PrivateName or K.Dot when node.Text![0] == '#':
                for (var around = _class; around is not null; around = around.Around)
                {
                    if (around.Uses.TryGetValue(node.Text, out var uses))
                    {
                        uses.Add(node);
                        break;
                    }
                }

                break;
            case K.ExportNamed when node.A is not null:
                foreach (var name in node.A.Kind == K.Var ? node.A.Items!.SelectMany(d => ModuleFile.NamesIn(d.A!)) : [node.A.A!.Text!])
                {
                    _kept.Add(_tree.Scope.Find(name)!);
                }

                break;
            case K.Labeled:
                _labels.Add((node, labels.Count));
                Visit(node.A, [.. labels, node.Text!]);
                return;
            case K.Break or K.Continue when node.Text is not null:
                _labels.Add((node, labels.LastIndexOf(node.Text)));
                break;
        }

        var outside = _class;
        if (node.Kind == K.Class)
        {
            _class = new(outside, outside is null ? 0 : outside.First + outside.Uses.Count,
                node.Items!.Where(m => m.A?.Kind == K.PrivateName).Select(m => m.A!.Text!).Distinct().ToDictionary(n => n, _ => new List<Node>()));
            _privateNames.Add(_class);
        }

        Visit(node.A, labels);
        Visit(node.B, labels);
        Visit(node.C, labels);
        Visit(node.D, labels);
        for (var i = 0; i < node.Items?.Count; i++)
        {
            Visit(node.Items[i], labels);
        }

        _class = outside;
    }

    private void AddIdents(Node? node)
    {
        if (node is null)
        {
            return;
        }

        if (node.Kind == K.Ident)
        {
            _inWith.Add(node);
        }

        AddIdents(node.A);
        AddIdents(node.B);
        AddIdents(node.C);
        AddIdents(node.D);
        node.Items?.ForEach(AddIdents);
    }

    /// <param name="print">Gives the code with the names that it has now.</param>
    public void Run(Func<string> print)
    {
        // Variables in functions beside each other can have the same names, so each name has a number that is free where it is.
        var ends = new Dictionary<Scope, int>();
        var slots = new List<(int Uses, List<Symbol> Symbols)>();
        foreach (var scope in _tree.Scopes)
        {
            var next = scope.Parent is null ? 0 : ends[scope.Parent];
            foreach (var symbol in (scope.Symbols?.Values ?? Enumerable.Empty<Symbol>()).Where(s => _idents.TryGetValue(s, out var idents) && idents.Count > 0)
                .OrderByDescending(s => _idents[s].Count))
            {
                if (_kept.Contains(symbol))
                {
                    _taken.Add(symbol.Name);
                    continue;
                }

                if (next == slots.Count)
                {
                    slots.Add((0, []));
                }

                slots[next] = (slots[next].Uses + _idents[symbol].Count, slots[next].Symbols);
                slots[next++].Symbols.Add(symbol);
            }

            ends[scope] = next;
        }

        // The second time it is known which characters there are most of besides the names. If names have them too, the file can be
        // compressed more.
        slots = [.. slots.OrderByDescending(s => s.Uses)];
        var (first, others) = (Letters, Letters + Digits);
        Give();
        var uses = new int[128];
        foreach (var c in print())
        {
            uses[c < 128 ? c : 0]++;
        }

        foreach (var c in _labels.Select(l => l.Node.Text!).Concat(_privateNames.SelectMany(n => n.Uses.Values).SelectMany(n => n).Select(n => n.Text!)).Concat(slots.SelectMany(s => s.Symbols).SelectMany(s => _idents[s]).Select(i => i.Text!)).SelectMany(n => n))
        {
            uses[c]--;
        }

        (first, others) = (new([.. Letters.OrderByDescending(c => uses[c])]), new([.. (Letters + Digits).OrderByDescending(c => uses[c])]));
        Give();

        void Give()
        {
            var count = 0;
            var labels = new List<string>();
            foreach (var (node, depth) in _labels)
            {
                while (labels.Count <= depth)
                {
                    labels.Add(Next(ref count, s_reserved));
                }

                node.Text = labels[depth];
            }

            var keptNames = _privateNames.Where(n => n.IsKept).SelectMany(n => n.Uses.Keys).Select(n => n[1..]).ToHashSet();
            foreach (var names in _privateNames.Where(n => !n.IsKept))
            {
                count = names.First;
                foreach (var uses in names.Uses.Values.OrderByDescending(u => u.Count))
                {
                    var name = "#" + Next(ref count, keptNames);
                    uses.ForEach(node => node.Text = name);
                }
            }

            count = 0;
            foreach (var (_, symbols) in slots)
            {
                var name = Next(ref count, _taken);
                symbols.ForEach(symbol => _idents[symbol].ForEach(ident => ident.Text = name));
            }
        }

        string Next(ref int number, HashSet<string> taken)
        {
            while (true)
            {
                var name = first[number % first.Length].ToString();
                for (var rest = number / first.Length; rest > 0; rest = (rest - 1) / others.Length)
                {
                    name += others[(rest - 1) % others.Length];
                }

                number++;
                if (!taken.Contains(name))
                {
                    return name;
                }
            }
        }
    }
}
