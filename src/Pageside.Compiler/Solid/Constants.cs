using System.Globalization;

namespace Pageside.Compiler;

/// <summary>Finds what the names in a file stand for, and works out the values that are known without running it.</summary>
internal sealed class Constants(Tree tree)
{
    /// <summary>What isn't a text, a number or a boolean.</summary>
    public enum Special
    {
        Undefined,
        Null,
        /// <summary>A list or an object with only known values in it.</summary>
        Object,
    }

    /// <param name="Kind">What declares it: var, let, const, import, function, or nothing for a parameter and the rest.</param>
    /// <param name="Declarator">The variable with its value, or the statement or import that declares it.</param>
    public sealed class Binding(string? kind, Node declarator)
    {
        public string? Kind => kind;

        public Node Declarator => declarator;

        /// <summary>Whether it gets another value later.</summary>
        public bool IsChanged { get; set; }

        public bool IsConstant => kind is "const" or "using" or "await using" or "import";
    }

    /// <summary>The texts between the expressions in templates that aren't in the source.</summary>
    public Dictionary<Node, List<string>> Templates { get; } = [];

    /// <summary>The texts between the expressions of a template, as they are written.</summary>
    public List<string> TextsOf(Node template) => Templates.GetValueOrDefault(template) ?? template.TextsOf(tree.Source);

    private readonly Dictionary<Symbol, Binding> _bindings = [];
    private readonly Dictionary<Node, Scope> _scopes = [];
    private readonly HashSet<Node> _asking = [];
    private bool _isRead;

    public Symbol? SymbolOf(Node ident)
    {
        Read();
        return _scopes.GetValueOrDefault(ident)?.Find(ident.Text!);
    }

    /// <summary>What declares a name, or nothing if it is a parameter or isn't declared in the file.</summary>
    public Binding? BindingOf(Node ident) => SymbolOf(ident) is { } symbol ? _bindings.GetValueOrDefault(symbol) : null;

    private void Read()
    {
        if (_isRead)
        {
            return;
        }

        _isRead = true;
        foreach (var reference in tree.References)
        {
            _scopes[reference.Ident] = reference.Scope;
        }

        var changed = new List<Node>();
        Visit(tree.Program);
        foreach (var name in changed)
        {
            if (BindingOf(name) is { } binding)
            {
                binding.IsChanged = true;
            }
        }

        void Declare(Node name, Binding binding)
        {
            if (SymbolOf(name) is { } symbol && !_bindings.TryAdd(symbol, binding))
            {
                _bindings[symbol].IsChanged = true;
            }
        }

        void Visit(Node? node)
        {
            switch (node)
            {
                case null:
                    return;
                case { Kind: K.Var }:
                    foreach (var declarator in node.Items!)
                    {
                        foreach (var name in NamesIn(declarator.A!))
                        {
                            Declare(name, new(node.Text, declarator));
                        }
                    }

                    break;
                case { Kind: K.Function, A: { } name } when node.Is(F.Declaration):
                    Declare(name, new("function", node));
                    break;
                case { Kind: K.Import, Items: { } items }:
                    items.ForEach(i => Declare(i.A!, new("import", i)));
                    break;
                case { Kind: K.Assign or K.Update }:
                    changed.AddRange(NamesIn(node.A!));
                    break;
                case { Kind: K.ForIn or K.ForOf, A: { Kind: not K.Var } target }:
                    changed.AddRange(NamesIn(target));
                    break;
                case { Kind: K.ForIn or K.ForOf, A.Items: { } declarators }:
                    changed.AddRange(declarators.SelectMany(d => NamesIn(d.A!)));
                    break;
            }

            Visit(node.A);
            Visit(node.B);
            Visit(node.C);
            Visit(node.D);
            node.Items?.ForEach(Visit);
        }
    }

    private static IEnumerable<Node> NamesIn(Node? target) => target?.Kind switch
    {
        K.Ident => [target],
        K.Paren or K.As or K.AssignPattern or K.Rest or K.Spread or K.Assign => NamesIn(target.A),
        K.ObjectPattern or K.Object => target.Items!.SelectMany(p => NamesIn(p.Kind == K.Property ? p.B : p.A)),
        K.ArrayPattern or K.Array => target.Items!.SelectMany(NamesIn),
        _ => [],
    };

    /// <summary>
    /// The value of an expression: a string, a double, a bool or a <see cref="Special"/>. It is nothing if it can't be known, such as when
    /// something is called.
    /// </summary>
    public object? ValueOf(Node? node)
    {
        switch (node?.Kind)
        {
            case K.String:
                return node.Text;
            case K.Number:
                return Printer.ValueOf(node.Text!);
            case K.True or K.False:
                return node.Kind == K.True;
            case K.Null:
                return Special.Null;
            case K.Paren or K.As:
                return ValueOf(node.A);
            case K.Sequence:
                return ValueOf(node.Items![^1]);
            case K.Template:
                return TextOf(node);
            case K.Ident:
                return ValueOfName(node);
            case K.Conditional:
                return ValueOf(node.A) is { } test ? ValueOf(IsTrue(test) ? node.B : node.C) : null;
            case K.Dot when ValueOf(Literal(node.A!)) is string text && node.Text == "length":
                return (double)text.Length;
            case K.Unary when node.Text == "void":
                return Special.Undefined;
            case K.Unary when ValueOf(node.A) is { } value:
                return node.Text switch
                {
                    "!" => !IsTrue(value),
                    "-" => -NumberOf(value),
                    "+" => NumberOf(value),
                    "~" => NumberOf(value) is { } number ? (double)~ToInt32(number) : null,
                    "typeof" => value switch { string => "string", double => "number", bool => "boolean", Special.Undefined => "undefined", _ => "object" },
                    _ => null,
                };
            case K.Array:
                return node.Items!.TrueForAll(i => i.Kind != K.Spread && ValueOf(i) is not null) ? Special.Object : null;
            case K.Object:
                return node.Items!.TrueForAll(p => p.Kind == K.Property && !p.Is(F.Method) && (!p.Is(F.Computed) || ValueOf(p.A) is not null) && ValueOf(p.B) is not null)
                    ? Special.Object : null;
            case K.Binary:
                return ValueOfBinary(node);
            default:
                return null;
        }
    }

    private static Node? Literal(Node node) => node.Kind is K.String ? node : node.Kind == K.Paren ? Literal(node.A!) : null;

    private string? TextOf(Node template)
    {
        var texts = TextsOf(template);
        var text = Node.TryTextOf(texts[0]);
        for (var i = 0; i < template.Items!.Count && text is not null; i++)
        {
            text = ValueOf(template.Items[i]) is { } value and not Special.Object && Node.TryTextOf(texts[i + 1]) is { } next ? text + Show(value) + next : null;
        }

        return text;
    }

    private object? ValueOfName(Node name)
    {
        if (SymbolOf(name) is null)
        {
            return name.Text switch { "undefined" => Special.Undefined, "Infinity" => double.PositiveInfinity, "NaN" => double.NaN, _ => null };
        }

        // Something that is used before it is declared, such as in a function, can have another value then.
        if (BindingOf(name) is not { IsChanged: false, Declarator: { Kind: K.Declarator, A.Kind: K.Ident, B: { } init } } binding
            || binding.Kind == "var" || name.Start < binding.Declarator.End || !_asking.Add(init))
        {
            return null;
        }

        var value = ValueOf(init);
        _asking.Remove(init);
        // An object can be changed through one of the other places that it is used in.
        return value is Special.Object && SymbolOf(name)!.Uses > 1 ? null : value;
    }

    private object? ValueOfBinary(Node node)
    {
        var (left, right) = (ValueOf(node.A), ValueOf(node.B));
        if (left is null)
        {
            return null;
        }

        switch (node.Text)
        {
            case "||": return IsTrue(left) ? left : right;
            case "&&": return IsTrue(left) ? right : left;
            case "??": return left is Special.Null or Special.Undefined ? right : left;
        }

        if (right is null || left is Special.Object || right is Special.Object)
        {
            return null;
        }

        switch (node.Text)
        {
            case "===": return left.Equals(right) && left is not double.NaN;
            case "!==": return !left.Equals(right) || left is double.NaN;
            case "+" when left is string || right is string: return Show(left) + Show(right);
        }

        if (left is string || right is string || NumberOf(left) is not { } a || NumberOf(right) is not { } b)
        {
            return null;
        }

        return node.Text switch
        {
            "+" => a + b, "-" => a - b, "*" => a * b, "/" => a / b, "%" => a % b,
            "<" => a < b, ">" => a > b, "<=" => a <= b, ">=" => a >= b,
            "|" => (double)(ToInt32(a) | ToInt32(b)), "&" => (double)(ToInt32(a) & ToInt32(b)), "^" => (double)(ToInt32(a) ^ ToInt32(b)),
            "<<" => (double)(ToInt32(a) << ToInt32(b)), ">>" => (double)(ToInt32(a) >> ToInt32(b)), ">>>" => (double)((uint)ToInt32(a) >>> ToInt32(b)),
            _ => null,
        };
    }

    private static bool IsTrue(object value) => value switch
    {
        string text => text != "", double number => number != 0 && !double.IsNaN(number), bool boolean => boolean, _ => value is Special.Object,
    };

    private static double? NumberOf(object value) => value switch
    {
        double number => number, bool boolean => boolean ? 1 : 0, Special.Null => 0, Special.Undefined => double.NaN, _ => null,
    };

    private static int ToInt32(double value) => double.IsFinite(value) ? unchecked((int)(long)(Math.Truncate(value) % 4294967296)) : 0;

    /// <summary>A value as String(value) writes it.</summary>
    public static string Show(object value) => value switch
    {
        string text => text,
        double number => Show(number),
        bool boolean => boolean ? "true" : "false",
        Special.Null => "null",
        _ => "undefined",
    };

    private static string Show(double value)
    {
        if (!double.IsFinite(value) || value == 0)
        {
            return double.IsNaN(value) ? "NaN" : value == 0 ? "0" : value > 0 ? "Infinity" : "-Infinity";
        }

        // Such as 1.25E-07, where the digits are the fewest that mean this number.
        var parts = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture).Split('E');
        var digits = parts[0].Replace(".", "").TrimStart('0');
        var point = parts[0].Split('.')[0].Length - (parts[0].Replace(".", "").Length - digits.Length)
            + (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
        digits = digits.TrimEnd('0');
        var text = point is > 0 and <= 21
            ? digits.Length <= point ? digits.PadRight(point, '0') : $"{digits[..point]}.{digits[point..]}"
            : point is > -6 and <= 0 ? $"0.{new string('0', -point)}{digits}"
            : $"{digits[0]}{(digits.Length > 1 ? "." : "")}{digits[1..]}e{(point > 0 ? "+" : "-")}{Math.Abs(point - 1)}";
        return value < 0 ? $"-{text}" : text;
    }
}
