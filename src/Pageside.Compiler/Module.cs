using System.Numerics;

namespace Pageside.Compiler;

/// <summary>Where a name that is imported comes from in the end.</summary>
/// <param name="Module">The module that has it.</param>
/// <param name="Symbol">The variable, if the module is an ES module.</param>
/// <param name="Name">The property, if it is a CommonJS module. * means all of the module.</param>
internal readonly record struct Target(Module Module, Symbol? Symbol, string? Name);

/// <summary>A statement at the top of a module, which is left out when nothing needs it.</summary>
internal sealed class Part(Module module, Node statement)
{
    public readonly Module Module = module;
    public readonly Node Statement = statement;
    public readonly List<Symbol> Declares = [];
    public readonly List<Symbol> Uses = [];
    public readonly List<Module> Requires = [];

    /// <summary>What is imported when the code runs, with import().</summary>
    public readonly List<Module> Loads = [];

    /// <summary>The names in other modules that are used through a namespace, as in React.useState.</summary>
    public readonly List<(Module Module, string Name)> Members = [];
    public bool IsPure;
    public bool IsIncluded;
}

/// <summary>A file in the bundle, and what the bundler has to know about it.</summary>
internal sealed class Module
{
    private static readonly HashSet<string> s_pureGlobals =
    [
        "undefined", "NaN", "Infinity", "Object", "Array", "Math", "Symbol", "String", "Number", "Boolean", "Date", "Map", "Set", "WeakMap", "WeakSet", "Error",
        "TypeError", "RegExp", "Promise", "JSON", "Reflect", "Proxy", "globalThis",
    ];

    public required string Path { get; init; }
    public required string Source { get; init; }
    public required Tree Tree { get; init; }
    public required bool IsCommonJs { get; init; }

    /// <summary>Whether its package counts it as .mjs, so that the default export of a CommonJS module always is all of it.</summary>
    public required bool IsNodeModule { get; init; }
    public required bool HasSideEffects { get; init; }

    /// <summary>What is in it, if it is CSS.</summary>
    public Stylesheet? Sheet { get; init; }
    public IReadOnlyList<Bundler.StyleImport> StyleImports { get; init; } = [];

    /// <summary>Images and such that it uses, or that it is.</summary>
    public IReadOnlyList<Asset> Assets { get; init; } = [];

    /// <summary>The modules by the names that this one has for them.</summary>
    public Dictionary<string, Module> Dependencies { get; } = [];
    public List<Part> Parts { get; } = [];
    public Dictionary<Symbol, (Module Module, string Name)> Imports { get; } = [];
    public Dictionary<string, Symbol> Exports { get; } = [];
    public Dictionary<string, (Module Module, string Name)> ReExports { get; } = [];
    public List<Module> ExportsAll { get; } = [];
    public Symbol? Default { get; private set; }
    public bool IsIncluded;
    public bool NeedsNamespace;

    /// <summary>Whether it is an ES module that runs first when some code asks for it, with require or import().</summary>
    public bool IsLazy;

    /// <summary>Whether it is in a function of its own. What it exports is then in an object.</summary>
    public bool IsWrapped => IsCommonJs || IsLazy;

    /// <summary>The modules that have something this one uses, wherever it imports it from.</summary>
    public HashSet<Module> Needs { get; } = [];

    /// <summary>Which entries need it. Each has a bit of its own.</summary>
    public BigInteger Entries { get; set; }

    // What Scan finds.
    public List<string> Imported { get; } = [];
    public List<(Node Call, string Name)> RequireCalls { get; } = [];

    /// <summary>The calls to require in try. It is no error if those don't lead anywhere.</summary>
    public HashSet<Node> OptionalCalls { get; } = [];
    public List<(Node Call, string Name)> ImportCalls { get; } = [];
    public List<(int Start, int End, string With)> Constants { get; } = [];
    private readonly List<(int Start, int End)> _dead = [];
    private readonly HashSet<Node> _callees = [];
    private readonly HashSet<int> _statementStarts = [];
    private readonly Dictionary<Node, Node> _members = [];

    /// <summary>Goes through the code once, and finds what it needs and what never runs.</summary>
    /// <param name="constants">What has a value already.</param>
    /// <param name="hasMeta">Whether import.meta is there when the code runs.</param>
    public void Scan(IReadOnlyDictionary<string, string> constants, bool hasMeta)
    {
        foreach (var statement in Tree.Program.Items!)
        {
            if (statement.Text is not null && statement.Kind is K.Import or K.ExportNamed or K.ExportAll)
            {
                Imported.Add(statement.Text);
            }
        }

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
        var tries = 0;
        Visit(Tree.Program);

        void Visit(Node? node)
        {
            if (node is null)
            {
                return;
            }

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
                        Constants.Add((node.Start, live!.Start, "("));
                        Constants.Add((live.End, node.End, ")"));
                    }
                    else if (live is null)
                    {
                        Constants.Add((node.Start, node.End, variables == "" ? ";" : variables));
                    }
                    else
                    {
                        Constants.Add((node.Start, live.Start, $"{{ {variables}"));
                        Constants.Add((live.End, node.End, " }"));
                    }

                    Visit(live);
                    return;
                case K.If or K.Conditional when Outcome(node.A!) is { } outcome:
                    // What the test does stays, but one of the two never runs.
                    if ((outcome ? node.C : node.B) is { } never)
                    {
                        _dead.Add((never.Start, never.End));
                        Constants.Add((never.Start, never.End, node.Kind == K.If ? $"{{ {VariablesIn(never)}}}" : "0"));
                    }

                    Visit(node.A);
                    Visit(outcome ? node.B : node.C);
                    return;
                case K.Binary when node.Text is "&&" or "||" && Truth(node.A!) is null && Outcome(node.A!) == (node.Text == "||"):
                    _dead.Add((node.B!.Start, node.B.End));
                    Constants.Add((node.B.Start, node.B.End, "0"));
                    Visit(node.A);
                    return;
                case K.Binary when node.Text is "&&" or "||" && Truth(node.A!) is { } first:
                    if (first == (node.Text == "||"))
                    {
                        _dead.Add((node.B!.Start, node.B.End));
                        Constants.Add((node.Start, node.End, first ? "true" : "false"));
                        _dead.Add((node.A!.Start, node.A.End));
                        return;
                    }

                    _dead.Add((node.A!.Start, node.A.End));
                    Constants.Add((node.A.Start, node.B!.Start, ""));
                    Visit(node.B);
                    return;
                case K.Dot when Constant(node) is { } value:
                    Constants.Add((node.Start, node.End, Text.Quote(value)));
                    return;
                case K.Dot when node.A!.Kind == K.Ident:
                    _members[node.A] = node;
                    break;
                case K.Call when node is { A: { Kind: K.Ident, Text: "require" }, Items: [{ Kind: K.String } name] } && Tree.Scope.Find("require") is null:
                    RequireCalls.Add((node, name.Text!));
                    if (tries > 0)
                    {
                        OptionalCalls.Add(node);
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
                case K.ImportMeta when !hasMeta:
                    Constants.Add((node.Start, node.End, "({})"));
                    return;
                case K.ImportCall when node.A!.Kind == K.String:
                    ImportCalls.Add((node, node.A.Text!));
                    return;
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

    /// <summary>Finds out what is imported and exported, and what each statement uses. The dependencies have to be known.</summary>
    public void Link()
    {
        if (IsCommonJs)
        {
            return;
        }

        foreach (var statement in Tree.Program.Items!)
        {
            switch (statement.Kind)
            {
                case K.Import when statement.Items is not null:
                    foreach (var item in statement.Items)
                    {
                        Imports[Tree.Scope.Find(item.A!.Text!)!] = (Dependencies[statement.Text!], item.Text!);
                    }

                    break;
                case K.Import:
                    break;
                case K.ExportAll when statement.A is null:
                    ExportsAll.Add(Dependencies[statement.Text!]);
                    break;
                case K.ExportAll:
                    ReExports[statement.A!.Text!] = (Dependencies[statement.Text!], "*");
                    break;
                case K.ExportNamed when statement.Text is not null:
                    foreach (var item in statement.Items!)
                    {
                        ReExports[item.Text!] = (Dependencies[statement.Text], item.A!.Text!);
                    }

                    break;
                case K.ExportNamed when statement.Items is not null:
                    foreach (var item in statement.Items)
                    {
                        Exports[item.Text!] = Tree.Scope.Find(item.A!.Text!)
                            ?? throw new SyntaxException($"'{item.A.Text}' isn't declared.", Source, item.Start);
                    }

                    break;
                default:
                    var part = new Part(this, statement);
                    Parts.Add(part);
                    var declaration = statement.Kind == K.ExportNamed ? statement.A! : statement;
                    if (statement.Kind == K.ExportDefault)
                    {
                        declaration = statement.A!;
                        Default = declaration is { Kind: K.Function or K.Class, A: { } own } && declaration.Is(F.Declaration)
                            ? Tree.Scope.Find(own.Text!)!
                            : Tree.Scope.Declare("*default");
                        Exports["default"] = Default;
                        part.Declares.Add(Default);
                    }

                    if (declaration.Kind is K.Function or K.Class && declaration.Is(F.Declaration) && declaration.A is not null || declaration.Kind == K.Var)
                    {
                        foreach (var name in declaration.Kind == K.Var ? declaration.Items!.SelectMany(d => NamesIn(d.A!)) : [declaration.A!.Text!])
                        {
                            var symbol = Tree.Scope.Find(name)!;
                            part.Declares.Add(symbol);
                            if (statement.Kind == K.ExportNamed)
                            {
                                Exports[name] = symbol;
                            }
                        }
                    }

                    part.IsPure = IsPureStatement(statement);
                    break;
            }
        }

        // The statements and the references are in the same order, but for what is declared.
        foreach (var reference in Tree.References)
        {
            if (!IsDead(reference.Ident) && reference.Scope.Find(reference.Ident.Text!) is { } symbol && symbol.Scope == Tree.Scope && PartAt(reference.Ident.Start) is { } part)
            {
                if (reference.IsDeclaration)
                {
                    // A var can be inside something else, such as a loop.
                    if (!part.Declares.Contains(symbol))
                    {
                        part.Declares.Add(symbol);
                    }
                }
                else if (Imports.TryGetValue(symbol, out var import) && import.Name == "*" && _members.TryGetValue(reference.Ident, out var member))
                {
                    part.Members.Add((import.Module, member.Text!));
                }
                else
                {
                    part.Uses.Add(symbol);
                }
            }
        }

        foreach (var (call, name) in RequireCalls)
        {
            if (Dependencies.TryGetValue(name, out var required))
            {
                PartAt(call.Start)?.Requires.Add(required);
            }
        }

        foreach (var (call, name) in ImportCalls)
        {
            PartAt(call.Start)?.Loads.Add(Dependencies[name]);
        }
    }

    private Part? PartAt(int position)
    {
        var (low, high) = (0, Parts.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var statement = Parts[middle].Statement;
            if (position < statement.Start)
            {
                high = middle - 1;
            }
            else if (position >= statement.End)
            {
                low = middle + 1;
            }
            else
            {
                return Parts[middle];
            }
        }

        return null;
    }

    private bool IsDead(Node node) => _dead.Count > 0 && _dead.Exists(d => node.Start >= d.Start && node.End <= d.End);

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

    // What can be left out if nobody uses it

    private bool IsPureStatement(Node statement) => statement.Kind switch
    {
        K.Function or K.Empty => true,
        K.Class => IsPure(statement),
        K.ExprStmt => statement.A!.Kind == K.String,
        K.Var => statement.Text != "using" && statement.Items!.TrueForAll(d => d.A!.Kind == K.Ident && IsPure(d.B)),
        K.ExportNamed => IsPureStatement(statement.A!),
        K.ExportDefault => IsPure(statement.A),
        _ => false,
    };

    private bool IsPure(Node? node)
    {
        switch (node?.Kind)
        {
            case null or K.Function or K.String or K.Number or K.BigInt or K.Regex or K.Null or K.True or K.False or K.This or K.Hole or K.ImportMeta:
                return true;
            case K.Ident:
                return Tree.Scope.Find(node.Text!) is not null || s_pureGlobals.Contains(node.Text!);
            case K.Class:
                return (node.B is null || node.B.Kind == K.Ident && IsPure(node.B))
                    && node.Items!.TrueForAll(m => (m.A is not null || !m.Is(F.Static)) && (!m.Is(F.Computed) || IsPure(m.A)) && (!m.Is(F.Static) || IsPure(m.B)));
            case K.Array:
                return node.Items!.TrueForAll(IsPure);
            case K.Object:
                return node.Items!.TrueForAll(p => p.Kind == K.Property && (!p.Is(F.Computed) || p.A!.Kind is K.String or K.Number || IsSymbol(p.A)) && IsPure(p.B));
            case K.Paren or K.As:
                return IsPure(node.A);
            case K.Sequence:
                return node.Items!.TrueForAll(IsPure);
            case K.Conditional:
                return IsPure(node.A) && IsPure(node.B) && IsPure(node.C);
            case K.Template:
                return node.Items!.TrueForAll(IsPrimitive);
            case K.Unary:
                return node.Text is "!" or "typeof" or "void" ? IsPure(node.A) : node.Text != "delete" && IsPrimitive(node.A!);
            case K.Binary:
                return node.Text is "===" or "!==" or "&&" or "||" or "??" ? IsPure(node.A) && IsPure(node.B)
                    : node.Text is not ("in" or "instanceof") && IsPrimitive(node.A!) && IsPrimitive(node.B!);
            case K.Dot:
                return node.A!.Kind == K.Ident && Tree.Scope.Find(node.A.Text!) is null && s_pureGlobals.Contains(node.A.Text!);
            case K.Call or K.Tagged when node.Is(F.Pure):
                return node.Items is null || node.Items.TrueForAll(IsPure);
            case K.Call:
                return node.A is { Kind: K.Ident, Text: "Symbol" } && node.Items!.TrueForAll(IsPrimitive);
            case K.New:
                return node.Is(F.Pure) && (node.Items is null || node.Items.TrueForAll(IsPure))
                    || node.A is { Kind: K.Ident, Text: "Map" or "Set" or "WeakMap" or "WeakSet" } && Tree.Scope.Find(node.A.Text!) is null && node.Items is null or { Count: 0 };
            default:
                return false;
        }
    }

    private static bool IsSymbol(Node node) => node is { Kind: K.Dot, A: { Kind: K.Ident, Text: "Symbol" } };

    private static bool IsPrimitive(Node node) => node.Kind switch
    {
        K.String or K.Number or K.Null or K.True or K.False => true,
        K.Paren => IsPrimitive(node.A!),
        K.Unary => node.Text != "delete" && IsPrimitive(node.A!),
        K.Binary => node.Text is not ("in" or "instanceof") && IsPrimitive(node.A!) && IsPrimitive(node.B!),
        K.Template => node.Items!.TrueForAll(IsPrimitive),
        _ => false,
    };

    /// <summary>Finds where something that this module exports is.</summary>
    public Target? Find(string name, HashSet<(Module, string)>? seen = null)
    {
        if (IsCommonJs || name == "*")
        {
            return new(this, null, name);
        }

        if (Exports.TryGetValue(name, out var symbol))
        {
            return Imports.TryGetValue(symbol, out var import) ? import.Module.Find(import.Name, seen) : new(this, symbol, null);
        }

        if (ReExports.TryGetValue(name, out var other))
        {
            return other.Module.Find(other.Name, seen);
        }

        seen ??= [];
        if (name == "default" || !seen.Add((this, name)))
        {
            return null;
        }

        return ExportsAll.Where(m => !m.IsCommonJs).Select(m => m.Find(name, seen)).FirstOrDefault(t => t is not null)
            ?? (ExportsAll.Find(m => m.IsCommonJs) is { } script ? new(script, null, name) : null);
    }

    /// <summary>All names that this module exports, for when all of it is used as an object.</summary>
    public IEnumerable<string> AllExports(HashSet<Module>? seen = null)
    {
        seen ??= [];
        return seen.Add(this)
            ? Exports.Keys.Concat(ReExports.Keys).Concat(ExportsAll.SelectMany(m => m.AllExports(seen)).Where(n => n != "default")).Distinct()
            : [];
    }

    /// <summary>The names of what this module itself has, and somebody uses.</summary>
    public IEnumerable<string> OwnExports() => Exports.Where(e => Parts.Exists(p => p.IsIncluded && p.Declares.Contains(e.Value))).Select(e => e.Key);

    public IEnumerable<string> NamesInside() => Tree.Scopes.Where(s => s != Tree.Scope && s.Symbols is not null).SelectMany(s => s.Symbols!.Keys);

    public IEnumerable<string> Globals() => Tree.References.Where(r => r.Scope.Find(r.Ident.Text!) is null).Select(r => r.Ident.Text!);

    // Writing

    /// <summary>What the module is, with the names that it and others have got in the bundle.</summary>
    /// <param name="output">Where to write.</param>
    /// <param name="nameOf">The name of a variable at the top of a module.</param>
    /// <param name="valueOf">The code for something in another module, as this module sees it.</param>
    /// <param name="require">The code for a call to require or import.</param>
    public void Write(Output output, Func<Symbol, string> nameOf, Func<Target?, string, string> valueOf, Func<Module, bool, string> require)
    {
        var rewriter = new Rewriter(Source, output);
        foreach (var (start, end, with) in Constants)
        {
            rewriter.Replace(start, end, with);
        }

        foreach (var (call, name) in RequireCalls)
        {
            rewriter.Replace(call.Start, call.End, Dependencies.TryGetValue(name, out var required) ? require(required, false) : $"__missing({Text.Quote(name)})");
        }

        foreach (var (call, name) in ImportCalls)
        {
            rewriter.Replace(call.Start, call.End, require(Dependencies[name], true));
        }

        if (IsCommonJs)
        {
            rewriter.Copy(0, Source.Length);
            return;
        }

        foreach (var reference in Tree.References)
        {
            var ident = reference.Ident;
            if (reference.Scope.Find(ident.Text!) is not { } symbol || symbol.Scope != Tree.Scope || PartAt(ident.Start) is not { IsIncluded: true } || IsDead(ident))
            {
                continue;
            }

            var (start, end, callee) = (ident.Start, ident.End, ident);
            string value;
            if (!Imports.TryGetValue(symbol, out var import))
            {
                value = nameOf(symbol);
            }
            else if (import.Name == "*" && _members.TryGetValue(ident, out var member))
            {
                (end, callee) = (member.End, member);
                value = valueOf(import.Module.Find(member.Text!), member.Text!);
            }
            else
            {
                value = valueOf(import.Module.Find(import.Name), import.Name);
            }

            if (value.Contains('.') && callee == ident && _callees.Contains(callee))
            {
                // Otherwise this in the function would be what is before the dot.
                value = $"{(_statementStarts.Contains(start) ? ";" : "")}(0, {value})";
            }

            if (end != ident.End || value != ident.Text)
            {
                rewriter.Replace(start, end, ident.Is(F.ShortName) ? $"{ident.Text}: {value}" : value);
            }
        }

        foreach (var part in Parts.Where(p => p.IsIncluded))
        {
            var statement = part.Statement;
            var code = statement.Kind is K.ExportNamed or K.ExportDefault ? statement.A! : statement;
            if (statement.Kind == K.ExportDefault && Default!.Name == "*default")
            {
                if (code.Kind is K.Function or K.Class && code.Is(F.Declaration))
                {
                    // function () {} and class {} without a name
                    var end = code.Kind == K.Function ? Source.IndexOf('(', code.Start) : code.Start + "class".Length;
                    output.Copy(code.Start, end);
                    output.Write($" {nameOf(Default)} ");
                    rewriter.Copy(end, code.End);
                    output.Write("\n");
                    continue;
                }

                output.Write($"var {nameOf(Default)} = ");
            }

            rewriter.Copy(code);
            output.Write(Source[code.End - 1] is ';' or '}' && code.Kind is not (K.Var or K.ExprStmt) && statement.Kind != K.ExportDefault || Source[code.End - 1] == ';' ? "\n" : ";\n");
        }
    }
}
