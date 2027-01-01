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

/// <summary>A file in the bundle, and how it belongs together with the others there.</summary>
/// <param name="file">What is in it.</param>
/// <param name="id">The path, and what is after ? in the import.</param>
internal sealed class Module(ModuleFile file, string id)
{
    private static readonly HashSet<string> s_pureGlobals =
    [
        "undefined", "NaN", "Infinity", "Object", "Array", "Math", "Symbol", "String", "Number", "Boolean", "Date", "Map", "Set", "WeakMap", "WeakSet", "Error",
        "TypeError", "RegExp", "Promise", "JSON", "Reflect", "Proxy", "globalThis",
    ];

    public ModuleFile File => file;
    public string Id => id;
    public string Path => file.Path;
    public string Source => file.Source;
    public Tree Tree => file.Tree;
    public bool IsCommonJs => file.IsCommonJs;
    public bool IsNodeModule => file.IsNodeModule;
    public bool HasSideEffects => file.HasSideEffects;
    public Stylesheet? Sheet => file.Sheet;
    public IReadOnlyList<StyleImport> StyleImports => file.StyleImports;
    public IReadOnlyList<Asset> Assets => file.Assets;
    public IReadOnlyList<string> Imported => file.Imported;
    public IReadOnlyList<(Node Call, string Name)> RequireCalls => file.RequireCalls;
    public IReadOnlyList<(Node Call, string Name)> ImportCalls => file.ImportCalls;

    /// <summary>Which files the names in the imports lead to.</summary>
    public Dictionary<string, string> Paths { get; } = [];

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

    /// <summary>Whether some code asks for all of it, with require or import().</summary>
    public bool IsAsked;

    /// <summary>Whether it is an ES module that runs first when some code asks for it.</summary>
    public bool IsLazy;

    /// <summary>The function that it is in together with others, if it is lazy and all is in one script.</summary>
    public Bundler.Group? Group;

    /// <summary>Whether it is in the file that only has packages, see <see cref="BundleOptions.HasPackagesApart"/>.</summary>
    public bool IsApart;

    /// <summary>Whether it is in a function of its own. What it exports is then in an object.</summary>
    public bool IsWrapped => IsCommonJs || IsLazy;

    /// <summary>The modules that have something this one uses, wherever it imports it from.</summary>
    public HashSet<Module> Needs { get; } = [];

    /// <summary>The modules that it asks for with require or import().</summary>
    public HashSet<Module> Asks { get; } = [];

    /// <summary>Which entries need it. Each has a bit of its own.</summary>
    public BigInteger Entries { get; set; }

    private bool _isLinked = file.IsCommonJs;

    /// <summary>
    /// Finds out what is imported and exported, and what each statement uses. The dependencies have to be known. It happens by itself when
    /// somebody looks for what the module exports, but not for several threads at the same time.
    /// </summary>
    public void Link()
    {
        if (_isLinked)
        {
            return;
        }

        _isLinked = true;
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
                            : Tree.Scope.Find(ModuleFile.DefaultName)!;
                        Exports["default"] = Default;
                        part.Declares.Add(Default);
                    }

                    if (declaration.Kind is K.Function or K.Class && declaration.Is(F.Declaration) && declaration.A is not null || declaration.Kind == K.Var)
                    {
                        foreach (var name in declaration.Kind == K.Var ? declaration.Items!.SelectMany(d => ModuleFile.NamesIn(d.A!)) : [declaration.A!.Text!])
                        {
                            var symbol = Tree.Scope.Find(name)!;
                            part.Declares.Add(symbol);
                            if (statement.Kind == K.ExportNamed)
                            {
                                Exports[name] = symbol;
                            }
                        }
                    }

                    part.IsPure = !file.HasEval && IsPureStatement(statement);
                    break;
            }
        }

        // The statements and the references are in the same order, but for what is declared.
        foreach (var reference in Tree.References)
        {
            if (!file.IsDead(reference.Ident) && reference.Scope.Find(reference.Ident.Text!) is { } symbol && symbol.Scope == Tree.Scope && PartAt(reference.Ident.Start) is { } part)
            {
                if (reference.IsDeclaration)
                {
                    // A var can be inside something else, such as a loop.
                    if (!part.Declares.Contains(symbol))
                    {
                        part.Declares.Add(symbol);
                    }
                }
                else if (Imports.TryGetValue(symbol, out var import) && import.Name == "*" && file.Members.TryGetValue(reference.Ident, out var member))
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

        return !IsApart ? FindInside(name, seen) : FindInside(name, seen) is null ? null : new(this, null, name);
    }

    /// <summary>The same, but also for a module in the file with packages, where others only know its names.</summary>
    public Target? FindInside(string name, HashSet<(Module, string)>? seen = null)
    {
        Link();
        if (Exports.TryGetValue(name, out var symbol) && !Imports.ContainsKey(symbol))
        {
            return new(this, symbol, null);
        }

        // Two modules can say that they have it from each other.
        seen ??= [];
        if (!seen.Add((this, name)))
        {
            return null;
        }

        if (symbol is not null && Imports.TryGetValue(symbol, out var other) || ReExports.TryGetValue(name, out other))
        {
            return other.Module.Find(other.Name, seen);
        }

        if (name == "default")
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
        Link();
        return seen.Add(this)
            ? Exports.Keys.Concat(ReExports.Keys).Concat(ExportsAll.SelectMany(m => m.AllExports(seen)).Where(n => n != "default")).Distinct()
            : [];
    }

    /// <summary>The names of what this module itself has, and somebody uses.</summary>
    public IEnumerable<string> OwnExports() => Exports.Where(e => Parts.Exists(p => p.IsIncluded && p.Declares.Contains(e.Value))).Select(e => e.Key);

    // Writing

    /// <summary>What the module is, with the names that it and others have got in the bundle.</summary>
    /// <param name="output">Where to write.</param>
    /// <param name="nameOf">The name of a variable at the top of a module.</param>
    /// <param name="valueOf">The code for something in another module, as this module sees it.</param>
    /// <param name="require">The code for a call to require or import.</param>
    public void Write(Output output, Func<Symbol, string> nameOf, Func<Target?, string, string> valueOf, Func<Module, bool, string> require)
    {
        var rewriter = new Rewriter(Source, output);
        foreach (var (start, end, with) in file.Constants)
        {
            rewriter.Replace(start, end, with);
        }

        // What nobody uses isn't written, and neither is what only that would have loaded.
        bool IsWritten(Node call) => IsCommonJs || PartAt(call.Start) is { IsIncluded: true };
        foreach (var (call, name) in RequireCalls.Where(c => IsWritten(c.Call)))
        {
            rewriter.Replace(call.Start, call.End, Dependencies.TryGetValue(name, out var required) ? require(required, false) : $"__missing({Text.Quote(name)})");
        }

        foreach (var (call, name) in ImportCalls.Where(c => IsWritten(c.Call)))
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
            if (reference.Scope.Find(ident.Text!) is not { } symbol || symbol.Scope != Tree.Scope || PartAt(ident.Start) is not { IsIncluded: true } || file.IsDead(ident))
            {
                continue;
            }

            var (start, end, callee) = (ident.Start, ident.End, ident);
            string value;
            if (!Imports.TryGetValue(symbol, out var import))
            {
                value = nameOf(symbol);
            }
            else if (import.Name == "*" && file.Members.TryGetValue(ident, out var member))
            {
                (end, callee) = (member.End, member);
                value = valueOf(import.Module.Find(member.Text!), member.Text!);
            }
            else
            {
                value = valueOf(import.Module.Find(import.Name), import.Name);
            }

            if (value.Contains('.') && callee == ident && file.Callees.Contains(callee))
            {
                // Otherwise this in the function would be what is before the dot.
                value = $"{(file.StatementStarts.Contains(start) ? ";" : "")}(0, {value})";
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
            if (statement.Kind == K.ExportDefault && Default!.Name == ModuleFile.DefaultName)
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
