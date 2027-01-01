using System.Globalization;
using System.Text;

namespace Pageside.Compiler;

/// <summary>Writes a tree of JavaScript with as few characters as possible.</summary>
internal sealed class Printer(string source, IReadOnlyDictionary<Node, List<string>> templates)
{
    // How strongly the parts of an expression are held together. A part that is held together less than where it is needs parentheses.
    private const int Lowest = 0, Assign = 1, Conditional = 2, Coalesce = 3, Or = 4, And = 5, Compare = 10, Power = 14, Prefix = 15, Postfix = 16, New = 17, Call = 18,
        Member = 19;

    private readonly StringBuilder _out = new();
    private bool _needsSemicolon;

    // Where a { or a word such as function would mean something else than an expression.
    private int _statementStart = -1, _exportStart = -1, _arrowStart = -1;
    private int _numberEnd = -1, _regexEnd = -1;

    public string Print(Node program)
    {
        Statements(program.Items!, hasDirectives: true);
        if (_needsSemicolon)
        {
            _out.Append(';');
        }

        return _out.Append('\n').ToString();
    }

    // Characters

    private char Last => _out.Length > 0 ? _out[^1] : '\0';

    private static bool IsPartOfName(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$' or '\\' or > '\u007f';

    /// <summary>Writes something that begins as a name does.</summary>
    private void Word(string text)
    {
        if (IsPartOfName(Last) || _regexEnd == _out.Length)
        {
            _out.Append(' ');
        }

        _out.Append(text);
    }

    private void Operator(string text)
    {
        var last = Last;
        if (last == text[0] && text[0] is '+' or '-' || text == "--" && last == '!' && _out.Length > 1 && _out[^2] == '<')
        {
            _out.Append(' ');
        }

        _out.Append(text);
    }

    private void Begin()
    {
        if (_needsSemicolon)
        {
            _out.Append(';');
            _needsSemicolon = false;
        }
    }

    // Statements

    private void Statements(List<Node> statements, bool hasDirectives = false)
    {
        foreach (var statement in statements)
        {
            if (statement is { Kind: K.ExprStmt, A.Kind: K.String } && hasDirectives)
            {
                Begin();
                _out.Append(source, statement.A.Start, statement.A.End - statement.A.Start);
                _needsSemicolon = true;
                continue;
            }

            hasDirectives = false;
            Statement(statement);
        }
    }

    private void Block(List<Node> statements, bool hasDirectives = false)
    {
        _out.Append('{');
        Statements(statements, hasDirectives);
        _needsSemicolon = false;
        _out.Append('}');
    }

    private void Statement(Node node)
    {
        Begin();
        switch (node.Kind)
        {
            case K.Block:
                Block(node.Items!);
                break;
            case K.Var:
                Variables(node, false);
                _needsSemicolon = true;
                break;
            case K.ExprStmt:
                _statementStart = _out.Length;
                // A text that isn't a directive must not become one.
                Expression(node.A!, node.A!.Kind == K.Paren && Bare(node.A).Kind == K.String ? Member + 1 : Lowest);
                _needsSemicolon = true;
                break;
            case K.If:
                Word("if(");
                Expression(node.A!, Lowest);
                _out.Append(')');
                if (node.C is null)
                {
                    Statement(node.B!);
                    break;
                }

                if (EndsWithIf(node.B!))
                {
                    Block([node.B!]);
                }
                else
                {
                    Statement(node.B!);
                }

                Begin();
                Word("else");
                Statement(node.C);
                break;
            case K.For:
                Word("for(");
                if (node.A is { Kind: K.Var })
                {
                    Variables(node.A, true);
                }
                else if (node.A is not null)
                {
                    Expression(node.A, Lowest, true);
                }

                _out.Append(';');
                Optional(node.B);
                _out.Append(';');
                Optional(node.C);
                _out.Append(')');
                Statement(node.D!);
                break;
            case K.ForIn or K.ForOf:
                Word(node.Is(F.Async) ? "for await(" : "for(");
                if (node.A!.Kind == K.Var)
                {
                    Variables(node.A, true);
                }
                else
                {
                    Expression(node.A, node.A is { Kind: K.Ident, Text: "async" or "let" } ? Member + 1 : Call);
                }

                Word(node.Kind == K.ForIn ? "in" : "of");
                Expression(node.B!, node.Kind == K.ForIn ? Lowest : Assign);
                _out.Append(')');
                Statement(node.D!);
                break;
            case K.While or K.With:
                Word(node.Kind == K.With ? "with(" : "while(");
                Expression(node.A!, Lowest);
                _out.Append(')');
                Statement(node.D!);
                break;
            case K.DoWhile:
                Word("do");
                Statement(node.D!);
                Begin();
                Word("while(");
                Expression(node.A!, Lowest);
                _out.Append(')');
                _needsSemicolon = true;
                break;
            case K.Return or K.Throw:
                Word(node.Kind == K.Return ? "return" : "throw");
                Optional(node.A);
                _needsSemicolon = true;
                break;
            case K.Break or K.Continue:
                Word(node.Kind == K.Break ? "break" : "continue");
                if (node.Text is not null)
                {
                    Word(node.Text);
                }

                _needsSemicolon = true;
                break;
            case K.Try:
                Word("try");
                Block(node.A!.Items!);
                if (node.C is not null)
                {
                    _out.Append("catch");
                    if (node.B is not null)
                    {
                        _out.Append('(');
                        Expression(node.B, Lowest);
                        _out.Append(')');
                    }

                    Block(node.C.Items!);
                }

                if (node.D is not null)
                {
                    _out.Append("finally");
                    Block(node.D.Items!);
                }

                break;
            case K.Switch:
                Word("switch(");
                Expression(node.A!, Lowest);
                _out.Append("){");
                foreach (var item in node.Items!)
                {
                    Begin();
                    Word(item.A is null ? "default" : "case");
                    Optional(item.A);
                    _out.Append(':');
                    Statements(item.Items!);
                }

                _needsSemicolon = false;
                _out.Append('}');
                break;
            case K.Labeled:
                Word(node.Text!);
                _out.Append(':');
                Statement(node.A!);
                break;
            case K.Empty:
                _out.Append(';');
                break;
            case K.Debugger:
                Word("debugger");
                _needsSemicolon = true;
                break;
            case K.Function:
                Function(node);
                break;
            case K.Class:
                Class(node);
                break;
            case K.Import:
                Import(node);
                break;
            case K.ExportNamed when node.Items is not null:
                Word("export{");
                Specifiers(node.Items);
                From(node);
                break;
            case K.ExportNamed:
                Word("export");
                Statement(node.A!);
                break;
            case K.ExportDefault:
                Word("export default");
                if (node.A!.Kind is K.Function or K.Class && node.A.Is(F.Declaration))
                {
                    Statement(node.A);
                    break;
                }

                _exportStart = _out.Length;
                Expression(node.A, Assign);
                _needsSemicolon = true;
                break;
            case K.ExportAll:
                Word("export*");
                if (node.A is not null)
                {
                    _out.Append("as");
                    ExternalName(node.A.Text!);
                }

                From(node);
                break;
            default:
                throw new InvalidOperationException($"{node.Kind} isn't JavaScript.");
        }
    }

    private void Optional(Node? node)
    {
        if (node is not null)
        {
            Expression(node, Lowest);
        }
    }

    /// <summary>Whether an else after the statement would belong to something in it.</summary>
    private static bool EndsWithIf(Node node) => node.Kind switch
    {
        K.If => node.C is null || EndsWithIf(node.C),
        K.For or K.ForIn or K.ForOf or K.While or K.With => EndsWithIf(node.D!),
        K.Labeled => EndsWithIf(node.A!),
        _ => false,
    };

    private void Variables(Node node, bool isInFor)
    {
        Word(node.Is(F.Async) ? "await using" : node.Text!);
        for (var i = 0; i < node.Items!.Count; i++)
        {
            if (i > 0)
            {
                _out.Append(',');
            }

            Expression(node.Items[i].A!, Assign);
            if (node.Items[i].B is { } value)
            {
                _out.Append('=');
                Expression(value, Assign, isInFor);
            }
        }
    }

    private void Import(Node node)
    {
        Word("import");
        if (node.Items is null)
        {
            Quoted(node.Text!, false);
            Attributes(node);
            return;
        }

        var isFirst = true;
        foreach (var item in node.Items.Where(i => i.Text is "*" || i.Text == "default" && i == node.Items[0]))
        {
            _out.Append(isFirst ? "" : ",");
            isFirst = false;
            if (item.Text == "*")
            {
                _out.Append("*as");
            }

            Word(item.A!.Text!);
        }

        var others = node.Items.Where(i => i.Text != "*" && !(i.Text == "default" && i == node.Items[0])).ToList();
        if (others.Count > 0 || isFirst)
        {
            _out.Append(isFirst ? "{" : ",{");
            for (var i = 0; i < others.Count; i++)
            {
                _out.Append(i > 0 ? "," : "");
                ExternalName(others[i].Text!);
                if (others[i].A!.Text != others[i].Text)
                {
                    Word("as");
                    Word(others[i].A!.Text!);
                }
            }

            _out.Append('}');
        }

        From(node);
    }

    private void Specifiers(List<Node> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            _out.Append(i > 0 ? "," : "");
            ExternalName(items[i].A!.Text!);
            if (items[i].A!.Text != items[i].Text)
            {
                Word("as");
                ExternalName(items[i].Text!);
            }
        }

        _out.Append('}');
    }

    private void From(Node node)
    {
        if (node.Text is not null)
        {
            Word("from");
            Quoted(node.Text, false);
            Attributes(node);
        }

        _needsSemicolon = true;
    }

    private void Attributes(Node node)
    {
        if (node.D is not null)
        {
            _out.Append("with");
            Expression(node.D, Lowest);
        }

        _needsSemicolon = true;
    }

    private void ExternalName(string name)
    {
        if (Text.IsIdentifier(name))
        {
            Word(name);
        }
        else
        {
            Quoted(name, false);
        }
    }

    // Functions and classes

    private void Function(Node node, bool isIn = false)
    {
        if (node.Is(F.Async))
        {
            Word("async");
        }

        if (node.Is(F.Arrow))
        {
            if (node.Items is [{ Kind: K.Ident } only])
            {
                Word(only.Text!);
            }
            else
            {
                Parameters(node);
            }

            _out.Append("=>");
            if (node.B!.Kind == K.Block)
            {
                Block(node.B.Items!, hasDirectives: true);
                return;
            }

            _arrowStart = _out.Length;
            Expression(node.B, Assign, isIn);
            return;
        }

        Word("function");
        if (node.Is(F.Generator))
        {
            _out.Append('*');
        }

        if (node.A is not null)
        {
            Word(node.A.Text!);
        }

        Parameters(node);
        Block(node.B!.Items!, hasDirectives: true);
    }

    private void Parameters(Node function)
    {
        _out.Append('(');
        List(function.Items!);
        _out.Append(')');
    }

    private void List(List<Node> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                _out.Append(',');
            }

            Expression(items[i], Assign);
        }
    }

    private void Class(Node node)
    {
        Word("class");
        if (node.A is not null)
        {
            Word(node.A.Text!);
        }

        if (node.B is not null)
        {
            Word("extends");
            Expression(node.B, New);
        }

        _out.Append('{');
        foreach (var member in node.Items!)
        {
            Begin();
            if (member.Is(F.Static))
            {
                Word("static");
            }

            if (member.A is null)
            {
                Block(member.B!.Items!);
                continue;
            }

            if (member.Is(F.Method))
            {
                Method(member, isInClass: true);
                continue;
            }

            Key(member, isInClass: true);
            if (member.B is not null)
            {
                _out.Append('=');
                Expression(member.B, Assign);
            }

            _needsSemicolon = true;
        }

        _needsSemicolon = false;
        _out.Append('}');
    }

    private void Method(Node member, bool isInClass)
    {
        var function = member.B!;
        if (function.Is(F.Async))
        {
            Word("async");
        }

        if (member.Is(F.Get | F.Set))
        {
            Word(member.Is(F.Get) ? "get" : "set");
        }

        if (function.Is(F.Generator))
        {
            _out.Append('*');
        }

        Key(member, isInClass);
        Parameters(function);
        Block(function.B!.Items!, hasDirectives: true);
    }

    private void Key(Node property, bool isInClass = false)
    {
        var key = property.A!;
        if (property.Is(F.Computed))
        {
            if (Bare(key) is not { Kind: K.String, Text: var text } || text == "__proto__" || isInClass && text is "constructor" or "prototype")
            {
                _out.Append('[');
                Expression(key, Assign);
                _out.Append(']');
                return;
            }

            key = Bare(key);
        }

        switch (key.Kind)
        {
            case K.String when Text.IsIdentifier(key.Text!) && !(isInClass && key.Text == "constructor"):
                Word(key.Text!);
                break;
            case K.String when IsIndex(key.Text!):
                Number(key.Text!);
                break;
            case K.String:
                Quoted(key.Text!, false);
                break;
            case K.Number:
                Number(key.Text!);
                break;
            default:
                Word(key.Text!);
                break;
        }
    }

    private static bool IsIndex(string text) => text == "0" || text.Length < 10 && text.Length > 0 && text[0] is >= '1' and <= '9' && text.All(char.IsAsciiDigit);

    // Expressions

    private static Node Bare(Node node) => node.Kind == K.Paren ? Bare(node.A!) : node;

    private static bool IsOptional(Node? node) => node?.Kind is K.Call or K.Dot or K.Index && (node.Is(F.Optional) || IsOptional(node.A));

    /// <summary>What comes before a dot, a bracket or arguments. The parentheses in (a?.b).c mean something.</summary>
    private void Target(Node node, int level)
    {
        if (node.Kind == K.Paren && IsOptional(Bare(node)))
        {
            _out.Append('(');
            Expression(node, Lowest);
            _out.Append(')');
            return;
        }

        Expression(node, level);
    }

    private static bool HasCall(Node? node) => node?.Kind switch
    {
        K.Call or K.ImportCall => true,
        K.Dot or K.Index or K.Tagged or K.Paren => HasCall(node.A),
        _ => false,
    };

    /// <param name="node">The expression, or a pattern.</param>
    /// <param name="level">How strongly it has to be held together.</param>
    /// <param name="isIn">Whether the word in would mean something else, as in the start of a loop.</param>
    private void Expression(Node node, int level, bool isIn = false)
    {
        node = Bare(node);
        var own = LevelOf(node, isIn);
        var start = _out.Length;
        var needsParentheses = own < level
            || start == _statementStart && StartsAs(node, isExport: false)
            || start == _exportStart && StartsAs(node, isExport: true)
            || start == _arrowStart && node.Kind == K.Object
            || (start == _statementStart || start == _arrowStart) && node.Kind == K.Assign && node.A!.Kind is K.Object or K.ObjectPattern;
        if (!needsParentheses)
        {
            Write(node, level, isIn);
            return;
        }

        _out.Append('(');
        Write(node, Lowest, false);
        _out.Append(')');
    }

    private static bool StartsAs(Node node, bool isExport) => node.Kind switch
    {
        K.Function => !node.Is(F.Arrow),
        K.Class => true,
        K.Object => !isExport,
        // let[a] would be a declaration.
        K.Index => !isExport && node.A is { Kind: K.Ident, Text: "let" },
        _ => false,
    };

    private static int LevelOf(Node node, bool isIn) => node.Kind switch
    {
        K.Sequence => Lowest,
        K.Assign or K.Yield => Assign,
        K.Function when node.Is(F.Arrow) => Assign,
        K.Conditional => Conditional,
        K.Binary => isIn && node.Text == "in" ? Lowest - 1 : LevelOf(node.Text!),
        K.Unary or K.Await => Prefix,
        K.Update => node.Is(F.Postfix) ? Postfix : Prefix,
        K.New => Member,
        K.Call or K.ImportCall => Call,
        _ => Member,
    };

    private static int LevelOf(string text) => text switch
    {
        "??" => Coalesce,
        "||" => Or,
        "&&" => And,
        "|" => 6,
        "^" => 7,
        "&" => 8,
        "==" or "!=" or "===" or "!==" => 9,
        "<" or ">" or "<=" or ">=" or "in" or "instanceof" => Compare,
        "<<" or ">>" or ">>>" => 11,
        "+" or "-" => 12,
        "*" or "/" or "%" => 13,
        "**" => Power,
        _ => throw new InvalidOperationException($"{text} isn't an operator."),
    };

    private void Write(Node node, int level, bool isIn)
    {
        switch (node.Kind)
        {
            case K.Ident or K.PrivateName:
                Word(node.Text!);
                break;
            case K.String:
                Quoted(node.Text!, true);
                break;
            case K.Number:
                Number(node.Text!);
                break;
            case K.BigInt:
                Word(source[node.Start..node.End]);
                break;
            case K.Regex:
                if (Last is '/' or '<')
                {
                    _out.Append(' ');
                }

                _out.Append(source, node.Start, node.End - node.Start);
                _regexEnd = _out.Length;
                break;
            case K.This: Word("this"); break;
            case K.Super: Word("super"); break;
            case K.Null: Word("null"); break;
            case K.True: Word("true"); break;
            case K.False: Word("false"); break;
            case K.ImportMeta: Word("import.meta"); break;
            case K.NewTarget: Word("new.target"); break;
            case K.Hole: break;
            case K.Template:
                Template(node);
                break;
            case K.Tagged:
                Target(node.A!, Call);
                Template(node.B!);
                break;
            case K.Array or K.ArrayPattern:
                _out.Append('[');
                List(node.Items!);
                _out.Append(node.Items is [.., { Kind: K.Hole }] ? ",]" : "]");
                break;
            case K.Object or K.ObjectPattern:
                _out.Append('{');
                for (var i = 0; i < node.Items!.Count; i++)
                {
                    _out.Append(i > 0 ? "," : "");
                    Property(node.Items[i]);
                }

                _out.Append('}');
                break;
            case K.Spread or K.Rest:
                _out.Append("...");
                Expression(node.A!, Assign);
                break;
            case K.AssignPattern:
                Expression(node.A!, Member);
                _out.Append('=');
                Expression(node.B!, Assign);
                break;
            case K.Function:
                Function(node, isIn);
                break;
            case K.Class:
                Class(node);
                break;
            case K.Unary:
                if (node.Text!.Length > 1)
                {
                    Word(node.Text);
                }
                else
                {
                    Operator(node.Text);
                }

                Expression(node.A!, Prefix);
                break;
            case K.Update when !node.Is(F.Postfix):
                Operator(node.Text!);
                Expression(node.A!, Prefix);
                break;
            case K.Update:
                Expression(node.A!, Call);
                _out.Append(node.Text);
                break;
            case K.Await:
                Word("await");
                Expression(node.A!, Prefix);
                break;
            case K.Yield:
                Word(node.Is(F.Generator) ? "yield*" : "yield");
                if (node.A is not null)
                {
                    Expression(node.A, Assign, isIn);
                }

                break;
            case K.Binary:
                Binary(node, isIn);
                break;
            case K.Assign:
                Expression(node.A!, Call);
                _out.Append(node.Text);
                Expression(node.B!, Assign, isIn);
                break;
            case K.Conditional:
                Expression(node.A!, Coalesce, isIn);
                _out.Append('?');
                Expression(node.B!, Assign);
                _out.Append(':');
                Expression(node.C!, Assign, isIn);
                break;
            case K.Sequence:
                for (var i = 0; i < node.Items!.Count; i++)
                {
                    _out.Append(i > 0 ? "," : "");
                    Expression(node.Items[i], Assign, isIn);
                }

                break;
            case K.Call:
                Target(node.A!, Call);
                _out.Append(node.Is(F.Optional) ? "?.(" : "(");
                List(node.Items!);
                _out.Append(')');
                break;
            case K.New:
                Word("new");
                if (HasCall(node.A) || IsOptional(Bare(node.A!)))
                {
                    _out.Append('(');
                    Expression(node.A!, Lowest);
                    _out.Append(')');
                }
                else
                {
                    Expression(node.A!, Member);
                }

                // new A().b needs the parentheses.
                if (node.Items is { Count: > 0 } || level >= Postfix)
                {
                    _out.Append('(');
                    List(node.Items ?? []);
                    _out.Append(')');
                }

                break;
            case K.ImportCall:
                Word("import(");
                List(node.B is null ? [node.A!] : [node.A!, node.B]);
                _out.Append(')');
                break;
            case K.Dot:
                Target(node.A!, Call);
                if (_numberEnd == _out.Length)
                {
                    _out.Append('.');
                }

                _out.Append(node.Is(F.Optional) ? "?." : ".").Append(node.Text);
                break;
            case K.Index:
                Target(node.A!, Call);
                _out.Append(node.Is(F.Optional) ? "?.[" : "[");
                Expression(node.B!, Lowest);
                _out.Append(']');
                break;
            default:
                throw new InvalidOperationException($"{node.Kind} isn't JavaScript.");
        }
    }

    private void Binary(Node node, bool isIn)
    {
        // Long lines of + are common, so this doesn't go deep for them.
        var chain = new Stack<Node>();
        var first = node;
        while (true)
        {
            chain.Push(first);
            var left = Bare(first.A!);
            if (left.Kind != K.Binary || first.Text == "**" || LevelOf(left, isIn) < LevelOf(first.Text!) || first.Text == "??" && left.Text is "||" or "&&")
            {
                break;
            }

            first = left;
        }

        var isStart = true;
        while (chain.TryPop(out var part))
        {
            var level = LevelOf(part.Text!);
            if (isStart)
            {
                isStart = false;
                Expression(part.A!, NeedsParentheses(part, part.A!) ? Member + 1 : part.Text == "**" ? Postfix : level, isIn);
            }

            if (part.Text![0] is 'i')
            {
                Word(part.Text);
            }
            else
            {
                if (part.Text == ">" && Last == '-')
                {
                    _out.Append(' ');
                }

                _out.Append(part.Text);
            }

            Expression(part.B!, NeedsParentheses(part, part.B!) ? Member + 1 : part.Text == "**" ? level : level + 1, isIn);
        }

        static bool NeedsParentheses(Node parent, Node part) => parent.Text == "??" && Bare(part) is { Kind: K.Binary, Text: "||" or "&&" };
    }

    private void Property(Node property)
    {
        if (property.Kind != K.Property)
        {
            Expression(property, Assign);
            return;
        }

        if (property.Is(F.Method))
        {
            Method(property, isInClass: false);
            return;
        }

        var name = property.B!.Kind == K.AssignPattern ? Bare(property.B.A!) : Bare(property.B);
        if (name.Kind == K.Ident && !property.Is(F.Computed) && property.A!.Text == name.Text && property.A.Kind is K.Ident or K.String && (property.Is(F.Shorthand) || name.Text != "__proto__"))
        {
            Expression(property.B, Assign);
            return;
        }

        Key(property);
        _out.Append(':');
        Expression(property.B, Assign);
    }

    private void Template(Node node)
    {
        var texts = templates[node];
        _out.Append('`').Append(texts[0]);
        for (var i = 0; i < node.Items!.Count; i++)
        {
            _out.Append("${");
            Expression(node.Items[i], Lowest);
            _out.Append('}').Append(texts[i + 1]);
        }

        _out.Append('`');
    }

    // Values

    private void Number(string text)
    {
        var shown = NumberText(text);
        Word(shown);
        _numberEnd = shown.All(char.IsAsciiDigit) ? _out.Length : -1;
    }

    /// <summary>The shortest way to write a number.</summary>
    internal static string NumberText(string text)
    {
        if (text.EndsWith('n') || ValueOf(text) is not { } value || !double.IsFinite(value))
        {
            return text;
        }

        // Such as 1.25E-07
        var parts = value.ToString("R", CultureInfo.InvariantCulture);
        var e = parts.IndexOf('E');
        var exponent = e < 0 ? 0 : int.Parse(parts[(e + 1)..], CultureInfo.InvariantCulture);
        var digits = e < 0 ? parts : parts[..e];
        var point = digits.IndexOf('.');
        if (point >= 0)
        {
            exponent -= digits.Length - point - 1;
            digits = digits.Remove(point, 1);
        }

        digits = digits.TrimStart('0');
        if (digits == "")
        {
            return "0";
        }

        var trimmed = digits.TrimEnd('0');
        exponent += digits.Length - trimmed.Length;
        digits = trimmed;
        var shortest = exponent == 0 ? digits : $"{digits}e{exponent}";
        var plain = exponent >= 0 ? digits + new string('0', Math.Min(exponent, 400))
            : -exponent < digits.Length ? $"{digits[..^-exponent]}.{digits[^-exponent..]}"
            : $".{new string('0', -exponent - digits.Length)}{digits}";
        return plain.Length <= shortest.Length ? plain : shortest;
    }

    internal static double? ValueOf(string text)
    {
        if (text.Length > 1 && text[0] == '0' && char.ToLowerInvariant(text[1]) is ('x' or 'o' or 'b') and var kind)
        {
            var size = kind switch { 'x' => 16, 'o' => 8, _ => 2 };
            return text.Length < 15 ? text[2..].Aggregate(0.0, (sum, c) => sum * size + Convert.ToInt32(c.ToString(), 16)) : null;
        }

        // 010 is 8 in old scripts.
        return text.Length > 1 && text[0] == '0' && char.IsAsciiDigit(text[1]) ? null
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private void Quoted(string text, bool canBeTemplate)
    {
        var (doubles, singles, templates, lines) = (0, 0, 0, 0);
        for (var i = 0; i < text.Length; i++)
        {
            _ = text[i] switch
            {
                '"' => doubles++,
                '\'' => singles++,
                '`' => templates++,
                '\n' => lines++,
                '$' when i + 1 < text.Length && text[i + 1] == '{' => templates++,
                _ => 0,
            };
        }

        var quote = doubles <= singles ? '"' : '\'';
        if (canBeTemplate && templates < Math.Min(doubles, singles) + lines)
        {
            quote = '`';
        }

        _out.Append(quote);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            _ = c switch
            {
                '\\' => _out.Append("\\\\"),
                '\n' when quote != '`' => _out.Append("\\n"),
                '\r' => _out.Append("\\r"),
                '\0' => _out.Append(char.IsAsciiDigit(next) ? "\\x00" : "\\0"),
                '\b' => _out.Append("\\b"),
                '\f' => _out.Append("\\f"),
                '\v' => _out.Append("\\v"),
                '\u001b' => _out.Append("\\x1B"),
                '\u2028' or '\u2029' or '\ufeff' => _out.Append($"\\u{(int)c:X4}"),
                '$' when quote == '`' && next == '{' => _out.Append("\\$"),
                // An element for a script in HTML ends here otherwise.
                '/' when i > 0 && text[i - 1] == '<' && string.Compare(text, i + 1, "script", 0, 6, StringComparison.OrdinalIgnoreCase) == 0 => _out.Append("\\/"),
                _ when c == quote => _out.Append('\\').Append(c),
                _ when char.IsHighSurrogate(c) && !char.IsLowSurrogate(next) || char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(text[i - 1])) =>
                    _out.Append($"\\u{(int)c:X4}"),
                _ => _out.Append(c),
            };
        }

        _out.Append(quote);
    }
}
