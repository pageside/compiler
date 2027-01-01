namespace Pageside.Compiler;

/// <summary>One @import: what it leads to, and the rules that have to be around what is there.</summary>
/// <param name="Start">Where the name is in the file.</param>
internal sealed record StyleImport(string Name, int Start, bool IsOutside, List<CssAtRule> Around);

/// <summary>
/// What a file says by itself, whatever it is bundled with. None of it changes later, so it can be in many bundles, also at the same time.
/// </summary>
internal sealed class ModuleFile
{
    /// <summary>The name of the variable for a default export that has no name of its own.</summary>
    public const string DefaultName = "*default";

    private readonly List<string> _imported = [];
    private readonly List<(Node Call, string Name)> _requireCalls = [], _importCalls = [];
    private readonly List<(int Start, int End, string With)> _constants = [];
    private readonly List<(int Start, int End)> _dead = [];
    private readonly HashSet<Node> _optionalCalls = [], _callees = [];
    private readonly HashSet<int> _statementStarts = [];
    private readonly Dictionary<Node, Node> _memberOf = [];

    public required string Path { get; init; }

    /// <summary>The file as somebody wrote it.</summary>
    public required SourceFile Original { get; init; }

    /// <summary>What it is in JavaScript.</summary>
    public required string Source { get; init; }

    /// <summary>The parts of <see cref="Source"/> that come from the file, if they aren't the same.</summary>
    public Piece[]? Pieces { get; init; }
    public required Tree Tree { get; init; }
    public required bool IsCommonJs { get; init; }

    /// <summary>Whether its package counts it as .mjs, so that the default export of a CommonJS module always is all of it.</summary>
    public required bool IsNodeModule { get; init; }
    public required bool HasSideEffects { get; init; }

    /// <summary>What is in it, if it is CSS.</summary>
    public Stylesheet? Sheet { get; init; }
    public IReadOnlyList<StyleImport> StyleImports { get; init; } = [];

    /// <summary>Images and such that it uses, or that it is.</summary>
    public IReadOnlyList<Asset> Assets { get; init; } = [];

    // What Scan finds.
    public IReadOnlyList<string> Imported => _imported;
    public IReadOnlyList<(Node Call, string Name)> RequireCalls => _requireCalls;

    /// <summary>The calls to require in try. It is no error if those don't lead anywhere.</summary>
    public IReadOnlySet<Node> OptionalCalls => _optionalCalls;
    public IReadOnlyList<(Node Call, string Name)> ImportCalls => _importCalls;

    /// <summary>What to write something else for, since it has a value already or never runs.</summary>
    public IReadOnlyList<(int Start, int End, string With)> Constants => _constants;

    /// <summary>The names that are called, as f or a.f.</summary>
    public IReadOnlySet<Node> Callees => _callees;
    public IReadOnlySet<int> StatementStarts => _statementStarts;

    /// <summary>What comes after the dot, by what is before it.</summary>
    public IReadOnlyDictionary<Node, Node> Members => _memberOf;

    /// <summary>The names in it that aren't declared there.</summary>
    public IReadOnlyCollection<string> Globals { get; private set; } = [];

    /// <summary>The names that are declared inside of something in it.</summary>
    public IReadOnlyCollection<string> NamesInside { get; private set; } = [];

    /// <summary>Whether it waits for something outside of all functions. A module can, but a script or a function around it can't.</summary>
    public bool HasAwait { get; private set; }

    /// <summary>Whether it gives eval something, which then can use all names in it.</summary>
    public bool HasEval { get; private set; }

    /// <summary>Whether it asks for files that no bundle has, see <see cref="LostFiles"/>.</summary>
    public bool HasLostFiles { get; private set; }

    /// <summary>Goes through the code once, and finds what it needs and what never runs.</summary>
    /// <param name="constants">What has a value already.</param>
    /// <param name="hasMeta">Whether import.meta is there when the code runs.</param>
    public void Scan(IReadOnlyDictionary<string, string> constants, bool hasMeta)
    {
        foreach (var statement in Tree.Program.Items!)
        {
            if (statement.Text is not null && statement.Kind is K.Import or K.ExportNamed or K.ExportAll)
            {
                _imported.Add(statement.Text);
            }
            else if (statement.Kind == K.ExportDefault && !(statement.A is { Kind: K.Function or K.Class, A: not null } && statement.A.Is(F.Declaration)))
            {
                Tree.Scope.Declare(DefaultName);
            }
        }

        Globals = Tree.References.Where(r => r.Scope.Find(r.Ident.Text!) is null).Select(r => r.Ident.Text!).ToHashSet();
        NamesInside = Tree.Scopes.Where(s => s != Tree.Scope && s.Symbols is not null).SelectMany(s => s.Symbols!.Keys).ToHashSet();

        // Things such as const isDevelopment = process.env.NODE_ENV !== 'production'
        var known = new Dictionary<string, (bool? Truth, string? Text)>();
        HashSet<Node> knownIdents = [];
        foreach (var statement in Tree.Program.Items!)
        {
            if ((statement.Kind == K.ExportNamed ? statement.A : statement) is { Kind: K.Var, Text: "const" } declaration)
            {
                foreach (var item in declaration.Items!.Where(d => d is { A.Kind: K.Ident, B: not null }))
                {
                    if ((Truth(item.B!), Constant(item.B!)) is var value && value != (null, null))
                    {
                        known[item.A!.Text!] = value;
                    }
                }
            }
        }

        knownIdents = known.Count == 0 ? [] : Tree.References.Where(r => !r.IsDeclaration && known.ContainsKey(r.Ident.Text!) && r.Scope.Find(r.Ident.Text!)?.Scope == Tree.Scope)
            .Select(r => r.Ident).ToHashSet();
        // In code that is a bundle already, or that asks Node for it, require is a variable.
        var ownRequires = Tree.References.Where(r => r.Ident.Text == "require" && r.Scope.Find("require") is not null).Select(r => r.Ident).ToHashSet();
        var (tries, functions) = (0, 0);
        Visit(Tree.Program);

        void Visit(Node? node)
        {
            if (node is null)
            {
                return;
            }

            HasEval |= node.IsEval;
            switch (node.Kind)
            {
                case K.Program or K.Block or K.Case:
                    foreach (var statement in node.Items!)
                    {
                        if (statement.Kind == K.ExprStmt)
                        {
                            _statementStarts.Add(statement.Start);
                        }
                    }

                    break;
                case K.If or K.Conditional when Truth(node.A!) is { } isTrue:
                    var (live, dead) = isTrue ? (node.B, node.C) : (node.C, node.B);
                    _dead.Add((node.A!.Start, node.A.End));
                    var variables = "";
                    if (dead is not null)
                    {
                        _dead.Add((dead.Start, dead.End));
                        variables = node.Kind == K.If ? VariablesIn(dead) : "";
                    }

                    if (node.Kind == K.Conditional)
                    {
                        Put(node.Start, live!.Start, "(");
                        Put(live.End, node.End, ")");
                    }
                    else if (live is null)
                    {
                        Put(node.Start, node.End, variables == "" ? ";" : variables);
                    }
                    else
                    {
                        Put(node.Start, live.Start, $"{{ {variables}");
                        Put(live.End, node.End, " }");
                    }

                    Visit(live);
                    return;
                case K.If or K.Conditional when Outcome(node.A!) is { } outcome:
                    // What the test does stays, but one of the two never runs.
                    if ((outcome ? node.C : node.B) is { } never)
                    {
                        _dead.Add((never.Start, never.End));
                        Put(never.Start, never.End, node.Kind == K.If ? $"{{ {VariablesIn(never)}}}" : "0");
                    }

                    Visit(node.A);
                    Visit(outcome ? node.B : node.C);
                    return;
                case K.Binary when node.Text is "&&" or "||" && Truth(node.A!) is null && Outcome(node.A!) == (node.Text == "||"):
                    _dead.Add((node.B!.Start, node.B.End));
                    Put(node.B.Start, node.B.End, "0");
                    Visit(node.A);
                    return;
                case K.Binary when node.Text is "&&" or "||" && Truth(node.A!) is { } first:
                    if (first == (node.Text == "||"))
                    {
                        _dead.Add((node.B!.Start, node.B.End));
                        Put(node.Start, node.End, first ? "true" : "false");
                        _dead.Add((node.A!.Start, node.A.End));
                        return;
                    }

                    _dead.Add((node.A!.Start, node.A.End));
                    Put(node.A.Start, node.B!.Start, "");
                    Visit(node.B);
                    return;
                case K.Dot when Constant(node) is { } value:
                    Put(node.Start, node.End, Text.Quote(value));
                    return;
                case K.Dot when node.A!.Kind == K.Ident:
                    _memberOf[node.A] = node;
                    break;
                case K.Call when node is { A: { Kind: K.Ident, Text: "require" }, Items: [{ Kind: K.String } name] } && !ownRequires.Contains(node.A):
                    _requireCalls.Add((node, name.Text!));
                    if (tries > 0)
                    {
                        _optionalCalls.Add(node);
                    }

                    return;
                case K.Try:
                    tries++;
                    Visit(node.A);
                    tries--;
                    Visit(node.B);
                    Visit(node.C);
                    Visit(node.D);
                    return;
                case K.Function:
                    functions++;
                    break;
                case var _ when functions == 0 && IsAwait(node):
                    HasAwait = true;
                    break;
                case K.New when IsLost(node, Source):
                    HasLostFiles = true;
                    break;
                case K.ImportMeta when !hasMeta:
                    Put(node.Start, node.End, "({})");
                    return;
                case K.ImportCall when TextOf(node.A!, Source) is { } file:
                    _importCalls.Add((node, file));
                    return;
                case K.ImportCall when IsLost(node, Source):
                    HasLostFiles = true;
                    break;
                case K.Call or K.Tagged when node.A!.Kind == K.Ident:
                    _callees.Add(node.A);
                    break;
                case K.Call or K.Tagged when node.A is { Kind: K.Dot, A.Kind: K.Ident }:
                    _callees.Add(node.A);
                    break;
            }

            Visit(node.A);
            Visit(node.B);
            Visit(node.C);
            Visit(node.D);
            if (node.Items is { } items)
            {
                foreach (var item in items)
                {
                    Visit(item);
                }
            }

            functions -= node.Kind == K.Function ? 1 : 0;
        }

        // In minified code there may be nothing between two words but what is taken away, as in return"a"===b&&c.
        void Put(int start, int end, string with)
        {
            var next = with != "" ? with[0] : end < Source.Length ? Source[end] : ' ';
            _constants.Add((start, end, start > 0 && Text.IsNamePart(Source[start - 1]) && Text.IsNamePart(next) ? $" {with}" : with));
        }

        // Variables are there in the whole function, also when nothing gives them a value.
        string VariablesIn(Node dead)
        {
            var names = new List<string>();
            Find(dead);
            return names.Where(n => IsCommonJs || Tree.Scope.Find(n) is null).Distinct().ToList() is { Count: > 0 } some ? $"var {string.Join(", ", some)}; " : "";

            void Find(Node? node)
            {
                if (node is null or { Kind: K.Function or K.Class })
                {
                    return;
                }

                if (node is { Kind: K.Var, Text: "var" })
                {
                    names.AddRange(node.Items!.SelectMany(d => NamesIn(d.A!)));
                }

                Find(node.A);
                Find(node.B);
                Find(node.C);
                Find(node.D);
                node.Items?.ForEach(Find);
            }
        }

        // What a condition is, when it is the same each time.
        bool? Truth(Node node) => node.Kind switch
        {
            K.True => true,
            K.False => false,
            K.Ident when knownIdents.Contains(node) => known[node.Text!].Truth,
            K.Paren => Truth(node.A!),
            K.Unary when node.Text == "!" => !Truth(node.A!),
            K.Binary when node.Text is "===" or "==" && Constant(node.A!) is { } a && Constant(node.B!) is { } b => a == b,
            K.Binary when node.Text is "!==" or "!=" && Constant(node.A!) is { } a && Constant(node.B!) is { } b => a != b,
            K.Binary when node.Text == "&&" => (Truth(node.A!), Truth(node.B!)) switch { (false, _) => false, (true, var second) => second, _ => null },
            K.Binary when node.Text == "||" => (Truth(node.A!), Truth(node.B!)) switch { (true, _) => true, (false, var second) => second, _ => null },
            _ => null,
        };

        // The same, when the condition also does something that has to stay.
        bool? Outcome(Node node) => Truth(node) ?? node switch
        {
            { Kind: K.Paren } or { Kind: K.Unary, Text: "!" } => node.Kind == K.Paren ? Outcome(node.A!) : !Outcome(node.A!),
            { Kind: K.Binary, Text: "&&" } when Outcome(node.A!) == false || Outcome(node.B!) == false => false,
            { Kind: K.Binary, Text: "||" } when Outcome(node.A!) == true || Outcome(node.B!) == true => true,
            _ => null,
        };

        string? Constant(Node node) => node.Kind switch
        {
            K.String => node.Text,
            K.Ident when knownIdents.Contains(node) => known[node.Text!].Text,
            K.Dot when node is { A: { Kind: K.Dot, A: { Kind: K.Ident, Text: "process" } } } => constants.GetValueOrDefault($"process.{node.A.Text}.{node.Text}"),
            _ => null,
        };
    }

    // Errors. The places are in the file as somebody wrote it, so it is read again.

    /// <summary>Where the name is that something is imported by.</summary>
    public int PlaceOf(string import)
    {
        if (StyleImports.FirstOrDefault(i => i.Name == import) is { } style)
        {
            return style.Start;
        }

        // The other imports in CSS are in composes.
        return Sheet is not null ? Math.Max(0, Original.Content.IndexOf(import, StringComparison.Ordinal) - 1) : In(Parser.Parse(Original.Content, Language.Of(Path)).Program) ?? 0;

        int? In(Node? node) => node is null ? null
            : node.Kind is K.Import or K.ExportNamed or K.ExportAll && node.Text == import ? PlaceIn(node)
            : node is { Kind: K.ImportCall, A: { } name } && TextOf(name, Original.Content) == import ? name.Start
            : node is { Kind: K.Call, A: { Kind: K.Ident, Text: "require" }, Items: [{ Kind: K.String } required] } && required.Text == import ? required.Start
            : In(node.A) ?? In(node.B) ?? In(node.C) ?? In(node.D) ?? node.Items?.Select(In).FirstOrDefault(p => p is not null);

        // The name comes last, unless it is written with escapes.
        int PlaceIn(Node statement) => Math.Max(statement.Start, Original.Content.LastIndexOf(import, statement.End - 1, statement.End - statement.Start, StringComparison.Ordinal) - 1);
    }

    /// <summary>What to say when a module doesn't have what is imported from it.</summary>
    public BundleError NotExported(Symbol local)
    {
        foreach (var statement in Parser.Parse(Original.Content, Language.Of(Path)).Program.Items!.Where(s => s is { Kind: K.Import, Items: not null }))
        {
            if (statement.Items!.Find(i => i.A!.Text == local.Name) is { } item)
            {
                return BundleError.At(Path, Original.Content, item.Start, item.Text == "default" ? $"'{statement.Text}' has no default export." : $"'{statement.Text}' doesn't export '{item.Text}'.");
            }
        }

        return new($"'{local.Name}' is imported from something that doesn't export it.", Path);
    }

    /// <summary>What to say about an await outside of all functions, where nobody can wait for it.</summary>
    public BundleError AwaitOutside(bool isScript)
    {
        var place = Find(node => IsAwait(node), isInFunctions: false).Select(n => n.Start).DefaultIfEmpty(0).Min();
        return BundleError.At(Path, Original.Content, place, "'await' has to be in an async function here, since "
            + (isScript ? "all is put in one script, and a script can't wait." : "somebody loads this file with require, which can't wait."));
    }

    /// <summary>What to say about addresses of files that the bundle doesn't have. Otherwise nobody would know before the browser asks for them.</summary>
    public IEnumerable<BundleError> LostFiles() => Find(node => IsLost(node, Original.Content), isInFunctions: true).OrderBy(n => n.Start).Select(node =>
        BundleError.At(Path, Original.Content, node.Start, node.Kind == K.ImportCall
            ? "Which file this is isn't known when the bundle is made, so the browser won't find it. Write an import() with the whole name for each file."
            : TextOf(node.Items![0], Original.Content) is { } name
                ? $"The bundle doesn't have '{name}', so the browser won't find it.{(Bundler.IsAsset(name) ? $" Import it instead: import url from '{(name[0] == '.' ? "" : "./")}{name}'" : "")}"
                : "Which file this is isn't known when the bundle is made, so the browser won't find it."));

    private List<Node> Find(Predicate<Node> match, bool isInFunctions)
    {
        var found = new List<Node>();
        Visit(Parser.Parse(Original.Content, Language.Of(Path)).Program);
        return found;

        void Visit(Node? node)
        {
            if (node is null || node.Kind == K.Function && !isInFunctions)
            {
                return;
            }

            if (match(node))
            {
                found.Add(node);
            }

            Visit(node.A);
            Visit(node.B);
            Visit(node.C);
            Visit(node.D);
            node.Items?.ForEach(Visit);
        }
    }

    private static bool IsAwait(Node node) => node.Kind == K.Await || node.Kind is K.ForIn or K.ForOf or K.Var && node.Is(F.Async);

    /// <summary>A string, also when it is written as a template with nothing in it.</summary>
    private static string? TextOf(Node node, string source) => node.Kind switch
    {
        K.String => node.Text,
        K.Template when node.Items!.Count == 0 && !source.AsSpan(node.Start, node.End - node.Start).Contains('\\') => source[(node.Start + 1)..(node.End - 1)],
        _ => null,
    };

    /// <summary>
    /// Whether it is new URL('./file', import.meta.url) or import(`./${name}`). The address begins where the code is, but the bundle is somewhere
    /// else. If nothing tells how the address begins, it can be right.
    /// </summary>
    private static bool IsLost(Node node, string source)
    {
        return node switch
        {
            { Kind: K.New, A: { Kind: K.Ident, Text: "URL" }, Items: [var name, { Kind: K.Dot, A.Kind: K.ImportMeta, Text: "url" }] } =>
                StartOf(name) is { Length: > 0 } start && !Bundler.IsOutside(start) && !(TextOf(name, source) is { } all && (all[^1] == '/' || all is "." or "..")),
            { Kind: K.ImportCall, A: { } name } => TextOf(name, source) is null && StartOf(name) is { Length: > 0 } start && !Bundler.IsOutside(start),
            _ => false,
        };

        string? StartOf(Node name) => name.Kind switch
        {
            K.Template when name.Items is [var first, ..] => source[(name.Start + 1)..source.LastIndexOf("${", first.Start, StringComparison.Ordinal)],
            K.Binary when name.Text == "+" => StartOf(name.A!),
            K.Paren or K.As => StartOf(name.A!),
            _ => TextOf(name, source),
        };
    }

    public bool IsDead(Node node) => _dead.Count > 0 && _dead.Exists(d => node.Start >= d.Start && node.End <= d.End);

    public static IEnumerable<string> NamesIn(Node target) => IdentsIn(target).Select(i => i.Text!);

    /// <summary>The variables in a pattern.</summary>
    public static IEnumerable<Node> IdentsIn(Node target) => target.Kind switch
    {
        K.Ident => [target],
        K.AssignPattern or K.Rest => IdentsIn(target.A!),
        K.Property => IdentsIn(target.B!),
        K.ObjectPattern or K.ArrayPattern => target.Items!.SelectMany(IdentsIn),
        _ => [],
    };
}
