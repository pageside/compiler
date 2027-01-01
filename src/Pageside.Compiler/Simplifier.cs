namespace Pageside.Compiler;

/// <summary>Changes a tree of JavaScript to something shorter that does the same.</summary>
internal sealed class Simplifier
{
    private readonly Dictionary<Node, List<string>> _templates;
    private readonly HashSet<Node> _globals = [];
    private readonly HashSet<Symbol> _changed = [];
    private readonly Dictionary<Node, Symbol> _symbols = [];

    // Then variables can be used and changed in ways that can't be seen.
    private bool _hasEval;
    private bool _isInWith;

    /// <param name="tree">What to change.</param>
    /// <param name="templates">The texts in each template.</param>
    public Simplifier(Tree tree, Dictionary<Node, List<string>> templates)
    {
        _templates = templates;
        foreach (var (ident, scope, _) in tree.References)
        {
            if (scope.Find(ident.Text!) is { } symbol)
            {
                _symbols[ident] = symbol;
            }
            else if (ident.Text is "undefined" or "Infinity")
            {
                _globals.Add(ident);
            }
        }

        FindChanged(tree.Program);
        tree.Program.Items = Statements(tree.Program.Items!, End.None, hasDirectives: true);
    }

    /// <summary>What happens after the last statement in a list.</summary>
    private enum End { None, Function, Loop }

    /// <summary>A const that something tries to change gives an error, so it can't become a let.</summary>
    private void FindChanged(Node? node)
    {
        if (node is null)
        {
            return;
        }

        _hasEval |= node.IsEval;
        if (node.Kind is K.Assign or K.Update || node.Kind is K.ForIn or K.ForOf && node.A!.Kind != K.Var)
        {
            Mark(node.A!);
        }

        FindChanged(node.A);
        FindChanged(node.B);
        FindChanged(node.C);
        FindChanged(node.D);
        node.Items?.ForEach(FindChanged);

        void Mark(Node target)
        {
            switch (target.Kind)
            {
                case K.Ident:
                    if (_symbols.TryGetValue(target, out var symbol))
                    {
                        _changed.Add(symbol);
                    }

                    break;
                case K.Object or K.Array or K.ObjectPattern or K.ArrayPattern:
                    target.Items!.ForEach(Mark);
                    break;
                case K.Property:
                    Mark(target.B!);
                    break;
                case K.Paren or K.Spread or K.Rest or K.AssignPattern or K.Assign:
                    Mark(target.A!);
                    break;
            }
        }
    }

    // Making parts

    private static Node Make(K kind, Node at, Node? a = null, Node? b = null, Node? c = null, string? text = null, List<Node>? items = null) =>
        new(kind, at.Start) { End = at.End, A = a, B = b, C = c, Text = text, Items = items };

    private static Node Number(Node at, string text) => Make(K.Number, at, text: text);

    private static Node Nothing(Node at) => Make(K.Unary, at, Number(at, "0"), text: "void");

    private static Node Sequence(Node first, Node second)
    {
        var items = new List<Node>();
        Add(first);
        Add(second);
        return Make(K.Sequence, first, items: items);

        void Add(Node node)
        {
            if (node.Kind == K.Sequence)
            {
                items.AddRange(node.Items!);
            }
            else
            {
                items.Add(node);
            }
        }
    }

    private static Node Binary(string text, Node a, Node b)
    {
        // a && (b && c) is the same as (a && b) && c.
        if (text is "&&" or "||" && b is { Kind: K.Binary } && b.Text == text)
        {
            return Make(K.Binary, a, Binary(text, a, b.A!), b.B, text: text);
        }

        return Make(K.Binary, a, a, b, text: text);
    }

    private static bool IsNothing(Node? node) => node is null or { Kind: K.Unary, Text: "void", A.Kind: K.Number };

    private static bool IsBoolean(Node node) => node.Kind switch
    {
        K.Unary => node.Text is "!" or "delete",
        K.Binary => node.Text is "==" or "!=" or "===" or "!==" or "<" or ">" or "<=" or ">=" or "in" or "instanceof" || node.Text is "&&" or "||" && IsBoolean(node.A!) && IsBoolean(node.B!),
        _ => false,
    };

    /// <summary>Whether a value counts as true, if that can be known, and running it does nothing.</summary>
    private static bool? Truth(Node node) => node.Kind switch
    {
        K.Number => Printer.ValueOf(node.Text!) is { } value && !node.Text!.EndsWith('n') ? value != 0 : null,
        K.String => node.Text != "",
        K.Null => false,
        K.Regex or K.Function => true,
        K.Unary when node.Text == "!" => !Truth(node.A!),
        K.Unary when IsNothing(node) => false,
        _ => null,
    };

    /// <summary>Whether a value counts as true. Running it can still do something.</summary>
    private static bool? Outcome(Node node) => Truth(node) ?? node switch
    {
        { Kind: K.Unary, Text: "!" } => !Outcome(node.A!),
        { Kind: K.Binary, Text: "&&" } when Outcome(node.A!) == false || Outcome(node.B!) == false => false,
        { Kind: K.Binary, Text: "||" } when Outcome(node.A!) == true || Outcome(node.B!) == true => true,
        { Kind: K.Sequence } => Outcome(node.Items![^1]),
        _ => null,
    };

    private static Node Not(Node node, bool isTest = false)
    {
        switch (node.Kind)
        {
            case K.Unary when node.Text == "!" && (isTest || IsBoolean(node.A!)):
                return node.A!;
            case K.Binary when node.Text is "==" or "!=" or "===" or "!==":
                return Make(K.Binary, node, node.A, node.B, text: node.Text switch { "==" => "!=", "!=" => "==", "===" => "!==", _ => "===" });
            case K.Sequence:
                return Make(K.Sequence, node, items: [.. node.Items![..^1], Not(node.Items[^1], isTest)]);
            // !(a != b && c != d) is longer than a == b || c == d.
            case K.Binary when node.Text is "&&" or "||" && CanTurn(node.A!) && CanTurn(node.B!):
                return Make(K.Binary, node, Not(node.A!, isTest), Not(node.B!, isTest), text: node.Text == "&&" ? "||" : "&&");
            default:
                return Make(K.Unary, node, node, text: "!");
        }

        bool CanTurn(Node part) => part.Kind == K.Unary && part.Text == "!" && (isTest || IsBoolean(part.A!)) || part.Kind == K.Binary
            && (part.Text is "==" or "!=" or "===" or "!==" || part.Text is "&&" or "||" && CanTurn(part.A!) && CanTurn(part.B!));
    }

    /// <summary>Something that only matters as true or false.</summary>
    private static Node Test(Node node)
    {
        switch (node.Kind)
        {
            case K.Unary when node.Text == "!":
                var inner = Test(node.A!);
                return inner.Kind == K.Unary && inner.Text == "!" ? inner.A! : inner == node.A ? node : Not(inner, isTest: true);
            case K.Binary when node.Text is "&&" or "||":
                var (left, right) = (Test(node.A!), Test(node.B!));
                return left == node.A && right == node.B ? node : Make(K.Binary, node, left, right, text: node.Text);
            case K.Sequence:
                var last = Test(node.Items![^1]);
                return last == node.Items[^1] ? node : Make(K.Sequence, node, items: [.. node.Items[..^1], last]);
            case K.Conditional:
                var (b, c) = (Test(node.B!), Test(node.C!));
                return b == node.B && c == node.C ? node : Choose(node.A!, b, c, isTest: true);
            default:
                return node;
        }
    }

    private bool AreSame(Node? a, Node? b)
    {
        if (a is null || b is null)
        {
            return a == b;
        }

        return a.Kind == b.Kind && a.Flags == b.Flags && a.Kind switch
        {
            K.Ident => a.Text == b.Text && _symbols.GetValueOrDefault(a) == _symbols.GetValueOrDefault(b),
            K.String or K.Number or K.Null or K.This or K.Super => a.Text == b.Text,
            K.Dot => a.Text == b.Text && AreSame(a.A, b.A),
            K.Unary => a.Text == b.Text && AreSame(a.A, b.A) && a.Text != "delete",
            _ => false,
        };
    }

    private static bool HasNoEffects(Node node) => node.Kind is K.String or K.Number or K.BigInt or K.Regex or K.Null or K.This or K.True or K.False or K.Function
        || node.Kind == K.Unary && node.Text is "!" or "void" or "typeof" && HasNoEffects(node.A!);

    // Expressions

    private void Expressions(List<Node> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            nodes[i] = Expression(nodes[i]);
        }
    }

    private Node? Optional(Node? node) => node is null ? null : Expression(node);

    private Node Expression(Node node)
    {
        switch (node.Kind)
        {
            case K.Paren:
                var inner = Expression(node.A!);
                if (IsOptional(inner))
                {
                    node.A = inner;
                    return node;
                }

                return inner;
            case K.True or K.False:
                return Make(K.Unary, node, Number(node, node.Kind == K.True ? "0" : "1"), text: "!");
            case K.Ident:
                return !_globals.Contains(node) || _isInWith ? node : node.Text == "undefined" ? Nothing(node) : Make(K.Binary, node, Number(node, "1"), Number(node, "0"), text: "/");
            case K.Template when node.Items!.Count == 0:
                return Make(K.String, node, text: Node.TextOf(_templates[node][0]));
            case K.Tagged:
                node.A = Expression(node.A!);
                Expressions(node.B!.Items!);
                return node;
            case K.Function:
                Function(node);
                return node;
            case K.Class:
                Class(node);
                return node;
            case K.Property:
                if (node.Is(F.Computed))
                {
                    node.A = Expression(node.A!);
                }

                node.B = Expression(node.B!);
                return node;
        }

        node.A = Optional(node.A);
        node.B = Optional(node.B);
        node.C = Optional(node.C);
        if (node.Items is not null)
        {
            Expressions(node.Items);
        }

        switch (node.Kind)
        {
            case K.Index when node.B is { Kind: K.String, Text: var key }:
                if (Text.IsIdentifier(key!))
                {
                    return new(K.Dot, node.Start) { End = node.End, A = node.A, Text = key, Flags = node.Flags };
                }

                break;
            case K.Unary when node.Text == "!":
                if (node.A!.Kind == K.Number)
                {
                    return node;
                }

                return Truth(node.A!) is { } isTrue ? Make(K.Unary, node, Number(node, isTrue ? "1" : "0"), text: "!") : Not(Test(node.A!));
            case K.Binary:
                return Binary(node);
            case K.Conditional:
                return Choose(node.A!, node.B!, node.C!);
            case K.Sequence:
                var items = node.Items!.SelectMany(i => i.Kind == K.Sequence ? i.Items! : [i]).ToList();
                // In (0, a.b)(), the 0 means that this is nothing in the function. In with, a can be like that too.
                if (items is not [_, { Kind: K.Dot or K.Index } or { Kind: K.Ident, Text: "eval" }] && !(_isInWith && items is [_, { Kind: K.Ident }]))
                {
                    items = [.. items[..^1].Where(i => !HasNoEffects(i)), items[^1]];
                }

                return items.Count == 1 ? items[0] : Make(K.Sequence, node, items: items);
        }

        return node;
    }

    private static bool IsOptional(Node? node) => node?.Kind is K.Call or K.Dot or K.Index && (node.Is(F.Optional) || IsOptional(node.A));

    private Node Binary(Node node)
    {
        var (a, b) = (node.A!, node.B!);
        switch (node.Text)
        {
            case "&&" or "||":
                if (Truth(a) is { } isTrue)
                {
                    return isTrue == (node.Text == "&&") ? b : a;
                }

                if (Outcome(a) is { } outcome && outcome == (node.Text == "||"))
                {
                    return a;
                }

                // a === null || a === void 0
                if (a is { Kind: K.Binary } && b is { Kind: K.Binary } && a.Text == b.Text && a.Text == (node.Text == "||" ? "===" : "!==") && a.A!.Kind == K.Ident && AreSame(a.A, b.A)
                    && (a.B!.Kind == K.Null && IsNothing(b.B) || IsNothing(a.B) && b.B!.Kind == K.Null))
                {
                    return Make(K.Binary, node, a.A, a.B.Kind == K.Null ? a.B : b.B, text: node.Text == "||" ? "==" : "!=");
                }

                return Binary(node.Text, a, b);
            case "??" when a.Kind == K.Null || IsNothing(a):
                return b;
            case "+" when b.Kind == K.String:
                if (a.Kind == K.String)
                {
                    return Make(K.String, node, text: a.Text + b.Text);
                }

                if (a is { Kind: K.Binary, Text: "+", B.Kind: K.String })
                {
                    return Make(K.Binary, node, a.A, Make(K.String, node, text: a.B!.Text + b.Text), text: "+");
                }

                break;
            case "===" or "!==" when IsText(a) && IsText(b) || IsBoolean(a) && IsBoolean(b):
                node.Text = node.Text[..2];
                break;
        }

        if (a.Kind == b.Kind && a.Kind is K.String or K.Number && node.Text is "==" or "!=" or "===" or "!==")
        {
            var isSame = a.Kind == K.Number ? Printer.ValueOf(a.Text!) == Printer.ValueOf(b.Text!) : a.Text == b.Text;
            return Make(K.Unary, node, Number(node, isSame == (node.Text[0] == '=') ? "0" : "1"), text: "!");
        }

        // typeof a == "undefined". No other type is after u.
        if (node.Text is "==" or "!=")
        {
            if (a.Kind == K.String && b is { Kind: K.Unary, Text: "typeof" })
            {
                (a, b) = (node.A, node.B) = (b, a);
            }

            if (a is { Kind: K.Unary, Text: "typeof" } && b is { Kind: K.String, Text: "undefined" })
            {
                return Make(K.Binary, node, a, Make(K.String, b, text: "u"), text: node.Text == "==" ? ">" : "<");
            }
        }

        return node;

        static bool IsText(Node part) => part.Kind is K.String or K.Template || part is { Kind: K.Unary, Text: "typeof" };
    }

    private static readonly Func<Node, Node, bool> s_never = (_, _) => false;

    private Node Choose(Node test, Node yes, Node no) => Choose(test, yes, no, false, AreSame);

    private static Node Choose(Node test, Node yes, Node no, bool isTest) => Choose(test, yes, no, isTest, s_never);

    private static Node Choose(Node test, Node yes, Node no, bool isTest, Func<Node, Node, bool> areSame)
    {
        test = Test(test);
        if (test.Kind == K.Sequence)
        {
            return Sequence(Make(K.Sequence, test, items: test.Items![..^1]), Choose(test.Items[^1], yes, no, isTest, areSame));
        }

        if (test is { Kind: K.Unary, Text: "!" })
        {
            (test, yes, no) = (test.A!, no, yes);
        }

        if (Truth(test) is { } isTrue)
        {
            return isTrue ? yes : no;
        }

        if (Outcome(test) is { } outcome)
        {
            return Sequence(test, outcome ? yes : no);
        }

        if (areSame(yes, no))
        {
            return Sequence(test, yes);
        }

        var isKnown = isTest || IsBoolean(test);
        switch (Truth(yes), Truth(no))
        {
            case (true, false) when IsBoolean(yes) && IsBoolean(no):
                return isKnown ? test : Not(Not(test));
            case (false, true) when IsBoolean(yes) && IsBoolean(no):
                return Not(test, isTest);
            case (_, false) when isKnown && IsBoolean(no):
                return Binary("&&", test, yes);
            case (true, _) when isKnown && IsBoolean(yes):
                return Binary("||", test, no);
            case (false, _) when isKnown && IsBoolean(yes):
                return Binary("&&", Not(test, isTest), no);
            case (_, true) when isKnown && IsBoolean(no):
                return Binary("||", Not(test, isTest), yes);
        }

        if (test.Kind == K.Ident && areSame(test, yes))
        {
            return Binary("||", test, no);
        }

        if (test.Kind == K.Ident && areSame(test, no))
        {
            return Binary("&&", test, yes);
        }

        // a != null ? a : b
        if (test is { Kind: K.Binary, Text: "!=" or "==", A.Kind: K.Ident, B.Kind: K.Null } && areSame(test.A, test.Text == "!=" ? yes : no))
        {
            return Make(K.Binary, test, test.A, test.Text == "!=" ? no : yes, text: "??");
        }

        // a ? b : c ? b : d
        if (no.Kind == K.Conditional && areSame(yes, no.B!))
        {
            return Make(K.Conditional, test, Binary("||", test, no.A!), yes, no.C);
        }

        // a ? b ? c : d : d
        if (yes.Kind == K.Conditional && areSame(yes.C!, no))
        {
            return Make(K.Conditional, test, Binary("&&", test, yes.A!), yes.B, no);
        }

        // a ? (b = c) : (b = d)
        if (yes is { Kind: K.Assign, Text: "=" } && no is { Kind: K.Assign, Text: "=" } && yes.A!.Kind == K.Ident && areSame(yes.A, no.A!))
        {
            return Make(K.Assign, test, yes.A, Choose(test, yes.B!, no.B!, false, areSame), text: yes.Text);
        }

        // a ? b(c) : b(d)
        if (yes.Kind == K.Call && no.Kind == K.Call && yes.A!.Kind == K.Ident && areSame(yes.A, no.A!) && yes.Flags == no.Flags && !yes.Is(F.Optional)
            && yes.Items is [{ Kind: not K.Spread } first] && no.Items is [{ Kind: not K.Spread } second] && yes.A.Text != "eval")
        {
            var call = Make(K.Call, test, yes.A, items: [Choose(test, first, second, false, areSame)]);
            call.Flags = yes.Flags;
            // The name has to be read before the test is run, and it isn't the same if the test changes it.
            return IsSimple(test) ? call : Make(K.Conditional, test, test, yes, no);
        }

        // a != b ? c : d
        if (test is { Kind: K.Binary, Text: "!=" or "!==" })
        {
            return Make(K.Conditional, test, Not(test), no, yes);
        }

        return Make(K.Conditional, test, test, yes, no);
    }

    /// <summary>Whether running something can't change a variable.</summary>
    private static bool IsSimple(Node node) => node.Kind is K.Ident or K.This or K.Null || HasNoEffects(node) || node.Kind == K.Unary && node.Text is "!" or "typeof" && IsSimple(node.A!)
        || node.Kind == K.Binary && node.Text is "&&" or "||" or "??" or "===" or "!==" && IsSimple(node.A!) && IsSimple(node.B!);

    // Functions and classes

    private void Function(Node node)
    {
        Expressions(node.Items!);
        if (node.B!.Kind != K.Block)
        {
            node.B = Expression(node.B);
            return;
        }

        var body = node.B.Items = Statements(node.B.Items!, End.Function, hasDirectives: true);
        if (node.Is(F.Arrow) && body is [{ Kind: K.Return, A: { } value }])
        {
            node.B = value;
        }
    }

    private void Class(Node node)
    {
        node.B = Optional(node.B);
        foreach (var member in node.Items!)
        {
            if (member.Is(F.Computed))
            {
                member.A = Expression(member.A!);
            }

            if (member.B is { Kind: K.Block })
            {
                member.B.Items = Statements(member.B.Items!, End.None);
            }
            else
            {
                member.B = Optional(member.B);
            }
        }
    }

    // Statements

    private static bool IsLexical(Node statement) => statement.Kind is K.Class or K.Function || statement.Kind == K.Var && statement.Text != "var";

    private static bool IsJump(Node statement) => statement.Kind is K.Return or K.Throw or K.Break or K.Continue;

    private List<Node> Statements(List<Node> statements, End end, bool hasDirectives = false)
    {
        var result = new List<Node>(statements.Count);
        var isDead = false;
        foreach (var statement in statements)
        {
            if (hasDirectives && statement is { Kind: K.ExprStmt, A.Kind: K.String })
            {
                result.Add(statement);
                continue;
            }

            hasDirectives = false;
            if (isDead)
            {
                // Functions can be used before they are declared, and var makes a variable no matter where it is.
                if (statement.Kind == K.Function)
                {
                    Function(statement);
                    result.Add(statement);
                }
                else if (Variables(statement) is { } variables)
                {
                    result.Add(variables);
                }

                continue;
            }

            Add(Statement(statement));
            isDead = result.Count > 0 && IsJump(result[^1]);
        }

        return Join(result, end);

        void Add(Node statement)
        {
            if (statement.Kind == K.Empty)
            {
                return;
            }

            if (statement.Kind == K.Block && !statement.Items!.Exists(IsLexical))
            {
                statement.Items.ForEach(Add);
                return;
            }

            result.Add(statement);
        }
    }

    /// <summary>The variables that are declared with var in code that never runs.</summary>
    private static Node? Variables(Node statement)
    {
        var names = new List<Node>();
        Look(statement);
        return names.Count == 0 ? null : Make(K.Var, statement, text: "var", items: names);

        void Look(Node? node)
        {
            if (node is null || node.Kind is K.Function or K.Class)
            {
                return;
            }

            if (node is { Kind: K.Var, Text: "var" })
            {
                node.Items!.ForEach(d => Names(d.A!));
            }

            Look(node.A);
            Look(node.B);
            Look(node.C);
            Look(node.D);
            node.Items?.ForEach(Look);
        }

        void Names(Node target)
        {
            switch (target.Kind)
            {
                case K.Ident: names.Add(Make(K.Declarator, target, target)); break;
                case K.AssignPattern or K.Rest: Names(target.A!); break;
                case K.Property: Names(target.B!); break;
                case K.ObjectPattern or K.ArrayPattern: target.Items!.ForEach(Names); break;
            }
        }
    }

    /// <summary>Puts statements together with those after them.</summary>
    private List<Node> Join(List<Node> statements, End end)
    {
        var result = new List<Node>();
        for (var i = statements.Count - 1; i >= 0; i--)
        {
            // From the end, since what is last decides what those before it can become.
            var statement = statements[i];
            if (statement is { Kind: K.ExprStmt, A.Kind: K.String })
            {
                // Only directives are left of these.
                result.Add(statement);
                continue;
            }

            if (result.Count == 0 && (end == End.Function && statement.Kind == K.Return && IsNothing(statement.A) || end == End.Loop && statement is { Kind: K.Continue, Text: null }))
            {
                continue;
            }

            if (statement.Kind == K.If && end != End.None && statement.C is null && result.Count > 0
                && (end == End.Function ? statement.B is { Kind: K.Return, A: null } : statement.B is { Kind: K.Continue, Text: null }) && !result.Exists(IsLexical))
            {
                // if (a) return; b()
                var rest = Enumerable.Reverse(result).ToList();
                result.Clear();
                statement = If(Make(K.If, statement, Not(statement.A!, isTest: true), rest.Count == 1 ? rest[0] : Make(K.Block, rest[0], items: rest)));
            }

            if (statement.Kind == K.Empty)
            {
                continue;
            }

            if (result.Count > 0 && Join(statement, result[^1]) is { } both)
            {
                result[^1] = both;
            }
            else
            {
                result.Add(statement);
            }
        }

        result.Reverse();
        return result;
    }

    private Node? Join(Node first, Node second)
    {
        switch (first.Kind)
        {
            case K.ExprStmt:
                switch (second.Kind)
                {
                    case K.ExprStmt or K.Throw or K.Switch:
                    case K.Return when second.A is not null:
                        second.A = Sequence(first.A!, second.A!);
                        return second;
                    case K.If:
                        second.A = Sequence(first.A!, second.A!);
                        return second;
                    case K.For when second.A is null || second.A.Kind != K.Var:
                        second.A = second.A is null ? first.A : Sequence(first.A!, second.A);
                        return second;
                }

                break;
            case K.Var when second.Kind == K.Var && first.Text == second.Text && first.Text != "using":
                second.Items!.InsertRange(0, first.Items!);
                return second;
            case K.Var when first.Text == "var" && second.Kind == K.For && second.A is null or { Kind: K.Var, Text: "var" }:
                second.A ??= Make(K.Var, first, text: "var", items: []);
                second.A.Items!.InsertRange(0, first.Items!);
                return second;
            case K.If when first.C is null && first.B!.Kind == K.Return && second.Kind == K.Return && (first.B.A is not null || second.A is not null):
                second.A = Choose(first.A!, first.B.A ?? Nothing(first), second.A ?? Nothing(first));
                return second;
            case K.If when first.C is null && first.B!.Kind == K.Throw && second.Kind == K.Throw:
                second.A = Choose(first.A!, first.B.A!, second.A!);
                return second;
        }

        return null;
    }

    private Node Body(Node statement, End end)
    {
        var items = Statements(statement.Kind == K.Block ? statement.Items! : [statement], end);
        return items.Count == 0 ? Make(K.Empty, statement) : items.Count == 1 && !IsLexical(items[0]) ? items[0] : Make(K.Block, statement, items: items);
    }

    private Node Statement(Node node)
    {
        switch (node.Kind)
        {
            case K.Block:
                node.Items = Statements(node.Items!, End.None);
                return node.Items.Count == 0 ? Make(K.Empty, node) : node.Items.Count == 1 && !IsLexical(node.Items[0]) ? node.Items[0] : node;
            case K.ExprStmt:
                node.A = Expression(node.A!);
                return Effect(node.A);
            case K.Var:
                if (node.Text == "const" && !_hasEval && node.Items!.TrueForAll(d => ModuleFile.IdentsIn(d.A!).All(i => _symbols.TryGetValue(i, out var symbol) && !_changed.Contains(symbol))))
                {
                    node.Text = "let";
                }

                foreach (var declarator in node.Items!)
                {
                    declarator.A = Expression(declarator.A!);
                    declarator.B = Optional(declarator.B);
                    if (node.Text == "let" && declarator.A.Kind == K.Ident && IsNothing(declarator.B))
                    {
                        declarator.B = null;
                    }
                }

                return node;
            case K.If:
                node.A = Expression(node.A!);
                node.B = Body(node.B!, End.None);
                node.C = node.C is null ? null : Body(node.C, End.None);
                return If(node);
            case K.While:
                return Loop(Make(K.For, node, b: Expression(node.A!)), node.D!);
            case K.For:
                node.A = node.A is null ? null : node.A.Kind == K.Var ? Statement(node.A) : Expression(node.A);
                node.B = Optional(node.B);
                node.C = Optional(node.C);
                return Loop(node, node.D!);
            case K.ForIn or K.ForOf:
                node.A = node.A!.Kind == K.Var ? Statement(node.A) : Expression(node.A);
                node.B = Expression(node.B!);
                node.D = Body(node.D!, End.Loop);
                return node;
            case K.DoWhile:
                node.D = Body(node.D!, End.Loop);
                node.A = Test(Expression(node.A!));
                return node;
            case K.With:
                node.A = Expression(node.A!);
                var isInWith = _isInWith;
                _isInWith = true;
                node.D = Body(node.D!, End.None);
                _isInWith = isInWith;
                return node;
            case K.Return:
                node.A = Optional(node.A);
                node.A = IsNothing(node.A) ? null : node.A;
                return node;
            case K.Throw or K.ExportDefault when node.A!.Is(F.Declaration):
                return Declaration(node.A!, node);
            case K.Throw or K.ExportDefault:
                node.A = Expression(node.A!);
                return node;
            case K.Try:
                node.A!.Items = Statements(node.A.Items!, End.None);
                node.B = Optional(node.B);
                if (node.C is not null)
                {
                    node.C.Items = Statements(node.C.Items!, End.None);
                    if (node.B is { Kind: K.Ident } error && _symbols[error].Uses == 0 && !_hasEval)
                    {
                        node.B = null;
                    }
                }

                if (node.D is not null)
                {
                    node.D.Items = Statements(node.D.Items!, End.None);
                }

                return node;
            case K.Switch:
                node.A = Expression(node.A!);
                foreach (var item in node.Items!)
                {
                    item.A = Optional(item.A);
                    item.Items = Statements(item.Items!, End.None);
                }

                return node;
            case K.Labeled:
                node.A = Statement(node.A!);
                return node;
            case K.Function or K.Class:
                return Declaration(node, node);
            case K.ExportNamed when node.A is not null:
                node.A = Statement(node.A);
                return node;
            default:
                return node;
        }
    }

    private Node Declaration(Node node, Node statement)
    {
        if (node.Kind == K.Function)
        {
            Function(node);
        }
        else
        {
            Class(node);
        }

        return statement;
    }

    /// <summary>A statement for something that is only run, and its value isn't used.</summary>
    private static Node Effect(Node node)
    {
        // !function () { }() is the same as the call.
        while (node.Kind == K.Unary && node.Text is "!" or "void")
        {
            node = node.A!;
        }

        if (node.Kind == K.Binary && node.Text is "&&" or "||" or "??" && HasNoEffects(node.B!))
        {
            return Effect(node.A!);
        }

        if (node.Kind == K.Binary && node.Text is "&&" or "||" && node.A is { Kind: K.Unary, Text: "!" })
        {
            node = Make(K.Binary, node, node.A.A, node.B, text: node.Text == "&&" ? "||" : "&&");
        }

        return HasNoEffects(node) ? Make(K.Empty, node) : Make(K.ExprStmt, node, node);
    }

    private Node Loop(Node loop, Node body)
    {
        loop.B = loop.B is null ? null : Test(loop.B);
        if (loop.B is not null && Truth(loop.B) == true)
        {
            loop.B = null;
        }

        loop.D = Body(body, End.Loop);
        // for (;;) { if (a) break; b() }
        var first = loop.D.Kind == K.Block ? loop.D.Items![0] : loop.D;
        if (first is { Kind: K.If, C: null, B: { Kind: K.Break, Text: null } } && loop.D.Items?.Exists(s => s.Kind == K.Function) != true)
        {
            var test = Not(first.A!, isTest: true);
            loop.B = loop.B is null ? test : Binary("&&", loop.B, test);
            var rest = loop.D.Kind == K.Block ? loop.D.Items![1..] : [];
            loop.D = rest.Count == 0 ? Make(K.Empty, loop) : rest.Count == 1 && !IsLexical(rest[0]) ? rest[0] : Make(K.Block, loop, items: rest);
        }

        return loop;
    }

    private Node If(Node node)
    {
        var test = Test(node.A!);
        var (yes, no) = (node.B!, node.C);
        no = no is { Kind: K.Empty } ? null : no;
        if (Truth(test) is { } isTrue)
        {
            var (live, dead) = isTrue ? (yes, no) : (no, yes);
            var variables = dead is null ? null : Variables(dead);
            live ??= Make(K.Empty, node);
            return variables is null ? live : Make(K.Block, node, items: [variables, live]);
        }

        if (Outcome(test) is { } outcome)
        {
            // What the test does stays, but one of the two never runs.
            return Make(K.Block, node, items: [Effect(test), If(Make(K.If, node, Number(node, outcome ? "1" : "0"), yes, no))]);
        }

        if (yes.Kind == K.Empty)
        {
            if (no is null)
            {
                return Effect(test);
            }

            (test, yes, no) = (Not(test, isTest: true), no, null);
        }

        if (no is null)
        {
            switch (yes.Kind)
            {
                case K.ExprStmt:
                    return Effect(test is { Kind: K.Unary, Text: "!" } ? Binary("||", test.A!, yes.A!) : Binary("&&", test, yes.A!));
                case K.If when yes.C is null:
                    test = Binary("&&", test, yes.A!);
                    yes = yes.B!;
                    break;
            }
        }
        else if (yes.Kind == K.ExprStmt && no.Kind == K.ExprStmt)
        {
            return Effect(Choose(test, yes.A!, no.A!));
        }
        else if (yes.Kind == K.Return && no.Kind == K.Return)
        {
            return yes.A is null && no.A is null ? Make(K.Block, node, items: [Effect(test), yes])
                : Make(K.Return, node, Choose(test, yes.A ?? Nothing(node), no.A ?? Nothing(node)));
        }
        else if (yes.Kind == K.Throw && no.Kind == K.Throw)
        {
            return Make(K.Throw, node, Choose(test, yes.A!, no.A!));
        }
        else if (IsJump(yes))
        {
            // if (a) return b; else c()
            return Make(K.Block, node, items: [Make(K.If, node, test, yes), no]);
        }
        else if (test is { Kind: K.Unary, Text: "!" })
        {
            (test, yes, no) = (test.A!, no, yes);
        }

        return Make(K.If, node, test, yes, no);
    }
}
