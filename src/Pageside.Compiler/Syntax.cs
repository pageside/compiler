namespace Pageside.Compiler;

/// <summary>What a node is. What its parts are is written beside each kind.</summary>
public enum K : byte
{
    // Statements
    Program,        // Items
    Block,          // Items
    Var,            // Text = var, let, const, using; Items = Declarator
    Declarator,     // A = target, B = value
    ExprStmt,       // A
    If,             // A = test, B = then, C = else
    For,            // A = init, B = test, C = update, D = body
    ForIn,          // A = target, B = object, D = body
    ForOf,          // A = target, B = object, D = body
    While,          // A = test, D = body
    DoWhile,        // A = test, D = body
    Return,         // A
    Throw,          // A
    Break,          // Text = label
    Continue,       // Text = label
    Try,            // A = block, B = parameter, C = handler, D = finalizer
    Switch,         // A, Items = Case
    Case,           // A = test or nothing for default, Items
    Labeled,        // Text, A
    With,           // A, D
    Empty,
    Debugger,
    Import,         // Text = module, Items = ImportSpec, D = attributes, also for the exports with a module
    ImportSpec,     // Text = name in the module, * or default; A = local
    ExportNamed,    // A = declaration, or Items = ExportSpec and Text = module
    ExportSpec,     // Text = name outside, A = local
    ExportDefault,  // A
    ExportAll,      // Text = module, A = name of the namespace
    Erased,         // Only types
    Enum,           // A = name, Items = EnumMember
    EnumMember,     // Text, A = value
    ImportEquals,   // A = name, B = value

    // Functions and classes, both statements and expressions
    Function,       // A = name, Items = parameters, B = body
    Class,          // A = name, B = extends, Items = Member
    Member,         // A = key, B = value

    // Patterns
    ObjectPattern,  // Items = Property
    ArrayPattern,   // Items
    AssignPattern,  // A = target, B = default
    Rest,           // A

    // Expressions
    Ident,          // Text
    String,         // Text = value
    Number,
    BigInt,
    Regex,
    Template,       // Items = expressions
    Tagged,         // A = tag, B = template
    This,
    Super,
    Null,
    True,
    False,
    Hole,
    Array,          // Items
    Object,         // Items = Property, Spread
    Property,       // A = key, B = value
    Spread,         // A
    Unary,          // Text, A
    Update,         // Text, A, Postfix
    Binary,         // Text, A, B
    Assign,         // Text, A, B
    Conditional,    // A, B, C
    Sequence,       // Items
    Paren,          // A
    Call,           // A, Items
    New,            // A, Items
    Dot,            // A, Text = name
    Index,          // A, B
    PrivateName,    // Text
    ImportCall,     // A, B = options
    ImportMeta,
    NewTarget,
    Await,          // A
    Yield,          // A, Generator for yield*
    As,             // A, without the type

    // JSX
    Jsx,            // A = name or nothing for a fragment, B.Items = JsxAttribute, Spread; Items = children
    JsxAttributes,
    JsxAttribute,   // Text = name, A = value or nothing
    JsxName,        // Text, for an element in HTML
    JsxText,        // Text as it is written
    JsxExpression,  // A, or nothing for a comment
}

[Flags]
public enum F : ushort
{
    None = 0,
    Async = 1,
    Generator = 2,
    Arrow = 4,
    Declaration = 8,
    Static = 16,
    Computed = 32,
    Shorthand = 64,
    Method = 128,
    Get = 256,
    Set = 512,
    Optional = 1024,
    Pure = 2048,
    TypeOnly = 4096,
    /// <summary>An identifier that is the short form of a property, so a new name needs the old one as key.</summary>
    ShortName = 8192,
    /// <summary>A parameter of a constructor that also is a property in TypeScript.</summary>
    ParameterProperty = 16384,
    /// <summary>a++ and not ++a.</summary>
    Postfix = 32768,
}

public sealed class Node(K kind, int start)
{
    public K Kind = kind;
    public F Flags;
    public int Start = start;
    public int End;
    public Node? A, B, C, D;
    public List<Node>? Items;
    public string? Text;

    public bool Is(F flag) => (Flags & flag) != 0;

    /// <summary>Whether it is eval(a). If that is the real eval, the code that it is given can use all variables that it could use if it was written there.</summary>
    internal bool IsEval
    {
        get
        {
            var callee = Kind == K.Call && !Is(F.Optional) ? A! : null;
            while (callee?.Kind == K.Paren)
            {
                callee = callee.A!;
            }

            return callee is { Kind: K.Ident, Text: "eval" };
        }
    }

    /// <summary>The texts between the expressions of a template, as they are written.</summary>
    internal List<string> TextsOf(string source)
    {
        var texts = new List<string>();
        var position = Start + 1;
        foreach (var item in Items!.Append(null))
        {
            var start = position;
            while (item is null ? source[position] != '`' : source[position] != '$' || source[position + 1] != '{')
            {
                position += source[position] == '\\' ? 2 : 1;
            }

            texts.Add(source[start..position].Replace("\r\n", "\n").Replace('\r', '\n'));
            if (item is not null)
            {
                position = item.End;
                while (source[position] != '}')
                {
                    position = source[position] != '/' ? position + 1
                        : source[position + 1] == '/' ? source.IndexOf('\n', position)
                        : source.IndexOf("*/", position, StringComparison.Ordinal) + 2;
                }

                position++;
            }
        }

        return texts;
    }

    /// <summary>What a text in a template means, or nothing if an escape in it is wrong. That is only allowed after a tag.</summary>
    internal static string? TryTextOf(string raw)
    {
        for (var i = raw.IndexOf('\\'); i >= 0; i = i + 2 < raw.Length ? raw.IndexOf('\\', i + 2) : -1)
        {
            // Old numbers in octal can't be in a template.
            if (raw[i + 1] is >= '1' and <= '9' || raw[i + 1] == '0' && i + 2 < raw.Length && char.IsAsciiDigit(raw[i + 2]))
            {
                return null;
            }
        }

        try
        {
            return TextOf(raw);
        }
        catch (SyntaxException)
        {
            return null;
        }
    }

    /// <summary>What a text in a template means.</summary>
    internal static string TextOf(string raw) => Parser.ValueOf($"`{raw}`");

    public override string ToString() => $"{Kind} {Text} [{Start}, {End})";
}

public sealed class Symbol(string name, Scope scope)
{
    public readonly string Name = name;
    public readonly Scope Scope = scope;

    /// <summary>How many times its value is used. What is only used as a type has none.</summary>
    public int Uses;
}

public sealed class Scope(Scope? parent, bool isFunction)
{
    public readonly Scope? Parent = parent;
    public readonly bool IsFunction = isFunction;

    /// <summary>
    /// Whether it is only the body of a function, and the parameters are in the scope outside of it. In (a = b) => { let b }, they aren't
    /// the same b.
    /// </summary>
    public bool IsBody { get; init; }
    public Dictionary<string, Symbol>? Symbols;

    public Symbol Declare(string name)
    {
        Symbols ??= [];
        if (!Symbols.TryGetValue(name, out var symbol))
        {
            Symbols[name] = symbol = new(name, this);
        }

        return symbol;
    }

    public Symbol? Find(string name)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope.Symbols is { } symbols && symbols.TryGetValue(name, out var symbol))
            {
                return symbol;
            }
        }

        return null;
    }
}

/// <summary>A name in the code that stands for a variable.</summary>
public readonly record struct Reference(Node Ident, Scope Scope, bool IsDeclaration = false);

/// <summary>A part of the source to write something else for.</summary>
public readonly record struct Erasure(int Start, int End, string With);

public sealed class Tree
{
    public required string Source { get; init; }
    public required Language Language { get; init; }
    public required Node Program { get; init; }
    public required Scope Scope { get; init; }
    public required List<Scope> Scopes { get; init; }
    public required List<Reference> References { get; init; }
    public required List<Erasure> Erasures { get; init; }
    public required List<Node> Jsx { get; init; }
    public required List<(Node Enum, Symbol Symbol)> Enums { get; init; }
    public required List<(Node Class, Node Constructor)> ParameterProperties { get; init; }
    public required bool HasModuleSyntax { get; init; }

    /// <summary>What a file is that has this in it.</summary>
    internal Goal GoalOf(string path) => HasModuleSyntax || Path.GetExtension(path) is ".mjs" or ".mts" ? Goal.Module : Goal.File;

    /// <summary>Comments about licenses, which have to stay.</summary>
    public required List<string> Licenses { get; init; }

    private HashSet<string>? _taken;

    /// <summary>The name, or the name and a number if something in the file is called that already.</summary>
    public string UniqueName(string name)
    {
        _taken ??= [.. References.Select(r => r.Ident.Text!)];
        for (var (unique, number) = (name, 2); ; unique = $"{name}{number++}")
        {
            if (_taken.Add(unique))
            {
                return unique;
            }
        }
    }
}

public sealed class SyntaxException(string message, string source, int position) : Exception(message)
{
    public int Position { get; } = position;
    public int Line { get; } = source.AsSpan(0, Math.Min(position, source.Length)).Count('\n') + 1;
    public int Column { get; } = position - (position == 0 ? 0 : source.LastIndexOf('\n', Math.Min(position, source.Length) - 1) + 1) + 1;
}
