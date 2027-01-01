namespace Pageside.Compiler;

public readonly record struct Language(bool IsTypeScript, bool HasJsx)
{
    public static Language Of(string path) => Path.GetExtension(path) switch
    {
        ".ts" or ".mts" or ".cts" => new(true, false),
        ".tsx" => new(true, true),
        _ => new(false, true),
    };
}

/// <summary>
/// Reads JavaScript, TypeScript and JSX. Types are not kept: the parser only notes where they are, so that they can be left out.
/// </summary>
public sealed partial class Parser
{
    private readonly Language _language;
    private readonly bool _isScript;
    private readonly List<Erasure> _erasures = [];
    private readonly List<Reference> _references = [];
    private readonly List<Scope> _scopes = [];
    private readonly List<Node> _jsx = [];
    private readonly List<(Node Enum, Symbol Symbol)> _enums = [];
    private readonly List<(Node, Node)> _parameterProperties = [];
    private Scope _scope;
    private bool _hasModuleSyntax;

    // What the code around allows.
    private bool _isAsync, _isGenerator, _isInForInit, _isBeforeColon, _isAmbient;

    /// <summary>Whether the last statement or field ended without a semicolon. When types are left out, the next line could continue it.</summary>
    private bool _isOpenEnded;

    private Parser(string source, Language language, bool isScript = false)
    {
        _source = source;
        _language = language;
        _isScript = isScript;
        _isAsync = !isScript;
        _scope = new(null, isFunction: true);
    }

    /// <param name="source">The code.</param>
    /// <param name="language">What it is written in.</param>
    /// <param name="isScript">Whether it is known that it isn't a module. Then await is an ordinary name, and &lt;!-- begins a comment.</param>
    /// <exception cref="SyntaxException">Something can't be read. <see cref="Checker"/> finds what is wrong in other ways.</exception>
    public static Tree Parse(string source, Language language, bool isScript = false)
    {
        var parser = new Parser(source, language, isScript);
        var root = parser._scope;
        parser._scopes.Add(root);
        if (source.StartsWith("#!", StringComparison.Ordinal))
        {
            parser.SkipLine();
        }

        parser.Next();
        var program = new Node(K.Program, 0) { Items = parser.ParseStatements(T.End), End = source.Length };
        foreach (var reference in parser._references)
        {
            if (!reference.IsDeclaration && reference.Scope.Find(reference.Ident.Text!) is { } symbol)
            {
                symbol.Uses++;
            }
        }

        return new()
        {
            Source = source, Language = language, Program = program, Scope = root, Scopes = parser._scopes, References = parser._references, Erasures = parser._erasures,
            Jsx = parser._jsx, Enums = parser._enums, ParameterProperties = parser._parameterProperties, HasModuleSyntax = parser._hasModuleSyntax,
            Licenses = [.. parser._licenses.Values],
        };
    }

    private Node Done(Node node)
    {
        node.End = _previousEnd;
        return node;
    }

    private bool Eat(T token)
    {
        if (_token != token)
        {
            return false;
        }

        Next();
        return true;
    }

    private void Expect(T token)
    {
        if (!Eat(token))
        {
            throw Unexpected();
        }
    }

    // With an escape in it, such as l\u0065t, it never means anything special.
    private bool IsName(string name) => _token == T.Name && _value == name && !HasEscape;

    /// <summary>Whether the name is written with an escape in it.</summary>
    private bool HasEscape => _end - _start != _value!.Length;

    private bool EatName(string name)
    {
        if (!IsName(name))
        {
            return false;
        }

        Next();
        return true;
    }

    private bool IsAnyName => _token is T.Name or >= T.Break;

    /// <summary>Whether something is true of what comes after the token.</summary>
    private bool Peek(Func<bool> isTrue)
    {
        var state = Save();
        Next();
        var answer = isTrue();
        Restore(state);
        return answer;
    }

    private Scope Enter(bool isFunction)
    {
        var outer = _scope;
        _scope = new(outer, isFunction);
        _scopes.Add(_scope);
        return outer;
    }

    /// <summary>Leaves out what is from the end of the last token, or from start, to the last token.</summary>
    private void EraseTo(int start, string with = "") => _erasures.Add(new(start, _previousEnd, with));

    // Statements

    private List<Node> ParseStatements(T end)
    {
        var statements = new List<Node>();
        _isOpenEnded = false;
        while (_token != end)
        {
            var wasOpenEnded = _isOpenEnded;
            var (start, token) = (_start, _token);
            _isOpenEnded = false;
            var statement = ParseStatement();
            if (IsErased(statement))
            {
                _isOpenEnded |= wasOpenEnded;
            }
            else if (wasOpenEnded && token is T.LParen or T.LBracket or T.Template or T.TemplateHead or T.Plus or T.Minus or T.Slash or T.Lt)
            {
                _erasures.Add(new(start, start, ";"));
            }

            statements.Add(statement);
        }

        return statements;
    }

    private static bool IsErased(Node statement) => statement.Kind == K.Erased;

    private void EndStatement()
    {
        if (!Eat(T.Semicolon))
        {
            if (_token is not (T.RBrace or T.End) && !_afterNewline)
            {
                throw Unexpected();
            }

            _isOpenEnded = true;
        }
    }

    private Node Erased(int start)
    {
        EraseTo(start);
        return Done(new(K.Erased, start));
    }

    private Node ParseBlock(bool hasScope = true)
    {
        var node = new Node(K.Block, _start);
        Expect(T.LBrace);
        var outer = hasScope ? Enter(isFunction: false) : _scope;
        node.Items = ParseStatements(T.RBrace);
        _scope = outer;
        Next();
        _isOpenEnded = false;
        return Done(node);
    }

    /// <summary>A statement in another one. There nothing can be declared, so let is only a name when it is alone on its line.</summary>
    private Node ParseInner()
    {
        if (!IsName("let") || !Peek(() => _afterNewline && _token is T.Name or T.LBrace))
        {
            return ParseStatement();
        }

        var start = _start;
        var name = ParsePrimary();
        EndStatement();
        return Done(new(K.ExprStmt, start) { A = name });
    }

    private Node ParseStatement()
    {
        var start = _start;
        Node node;
        switch (_token)
        {
            case T.LBrace:
                return ParseBlock();
            case T.Semicolon:
                Next();
                return Done(new(K.Empty, start));
            case T.Var:
                node = ParseVariables("var");
                EndStatement();
                return Done(node);
            case T.Const:
                if (_language.IsTypeScript && Peek(() => _token == T.Enum))
                {
                    Next();
                    return ParseEnum(start);
                }

                node = ParseVariables("const");
                EndStatement();
                return Done(node);
            case T.Enum when _language.IsTypeScript:
                return ParseEnum(start);
            case T.Function:
                return ParseFunction(start, F.Declaration);
            case T.Class:
                return ParseClass(start, F.Declaration);
            case T.If:
                Next();
                node = new(K.If, start) { A = ParseParenthesized(), B = ParseInner() };
                node.C = Eat(T.Else) ? ParseInner() : null;
                return Done(node);
            case T.For:
                return ParseFor();
            case T.While:
                Next();
                return Done(new(K.While, start) { A = ParseParenthesized(), D = ParseInner() });
            case T.Do:
                Next();
                node = new(K.DoWhile, start) { D = ParseInner() };
                Expect(T.While);
                node.A = ParseParenthesized();
                Eat(T.Semicolon);
                _isOpenEnded = false;
                return Done(node);
            case T.Return:
            case T.Throw:
                node = new(_token == T.Return ? K.Return : K.Throw, start);
                Next();
                node.A = _token is T.Semicolon or T.RBrace or T.End || _afterNewline ? null : ParseExpression();
                if (node is { Kind: K.Throw, A: null })
                {
                    throw Unexpected();
                }

                EndStatement();
                return Done(node);
            case T.Break:
            case T.Continue:
                node = new(_token == T.Break ? K.Break : K.Continue, start);
                Next();
                if (_token == T.Name && !_afterNewline)
                {
                    node.Text = _value;
                    Next();
                }

                EndStatement();
                return Done(node);
            case T.Try:
                return ParseTry();
            case T.Switch:
                return ParseSwitch();
            case T.With:
                Next();
                return Done(new(K.With, start) { A = ParseParenthesized(), D = ParseInner() });
            case T.Debugger:
                Next();
                EndStatement();
                return Done(new(K.Debugger, start));
            case T.Import when !Peek(() => _token is T.LParen or T.Dot):
                return ParseImport();
            case T.Export:
                return ParseExport();
            case T.At:
                throw Error("Decorators aren't supported.", start);
            case T.Name when !HasEscape:
                if (ParseNamedStatement(start) is { } named)
                {
                    return named;
                }

                break;
        }

        var expression = ParseExpression();
        if (expression.Kind == K.Ident && _token == T.Colon)
        {
            Next();
            _references.RemoveAt(_references.Count - 1);
            return Done(new(K.Labeled, start) { Text = expression.Text, A = ParseInner() });
        }

        EndStatement();
        return Done(new(K.ExprStmt, start) { A = expression });
    }

    /// <summary>Statements that begin with a word that also can be the name of a variable.</summary>
    private Node? ParseNamedStatement(int start)
    {
        switch (_value)
        {
            case "let" when Peek(() => _token is T.Name or T.LBracket or T.LBrace):
                var variables = ParseVariables("let");
                EndStatement();
                return Done(variables);
            case "using" when Peek(() => _token == T.Name && !_afterNewline):
                variables = ParseVariables("using");
                EndStatement();
                return Done(variables);
            case "await" when IsAwaitUsing():
                variables = ParseVariables("using");
                EndStatement();
                return Done(variables);
            case "async" when Peek(() => _token == T.Function && !_afterNewline):
                Next();
                return ParseFunction(start, F.Declaration | F.Async);
        }

        if (!_language.IsTypeScript)
        {
            return null;
        }

        switch (_value)
        {
            case "type" when Peek(() => _token == T.Name && !_afterNewline):
                Next();
                Next();
                SkipTypeParameters();
                Expect(T.Eq);
                SkipType();
                EndStatement();
                _isOpenEnded = false;
                return Erased(start);
            case "interface" when Peek(() => _token == T.Name && !_afterNewline):
                Next();
                Next();
                SkipTypeParameters();
                if (Eat(T.Extends))
                {
                    SkipTypes();
                }

                SkipObjectType();
                return Erased(start);
            case "abstract" when Peek(() => _token == T.Class && !_afterNewline):
                Next();
                _erasures.Add(new(start, _start, ""));
                return ParseClass(start, F.Declaration);
            case "declare" when Peek(() => !_afterNewline && _token is T.Name or T.Const or T.Var or T.Function or T.Class or T.Enum or T.Import):
                var (state, isAmbient) = (Save(), _isAmbient);
                Next();
                _isAmbient = true;
                Enter(isFunction: true);
                ParseStatement();
                _isAmbient = isAmbient;
                _isOpenEnded = false;
                return Discard(state, start);
            case "namespace" or "module" when Peek(() => _token is T.Name or T.String && !_afterNewline):
                return ParseNamespace(start);
            case "global" when _isAmbient && Peek(() => _token == T.LBrace):
                return ParseNamespace(start);
            default:
                return null;
        }
    }

    /// <summary>Leaves out everything since the state, also what was found in it.</summary>
    private Node Discard(State before, int start)
    {
        var now = Save();
        Restore(now with
        {
            Erasures = before.Erasures, References = before.References, Scopes = before.Scopes, Jsx = before.Jsx, Enums = before.Enums,
            ParameterProperties = before.ParameterProperties, Scope = before.Scope,
        });
        return Erased(start);
    }

    private Node ParseNamespace(int start)
    {
        var state = Save();
        Next();
        if (_token == T.String)
        {
            Next();
        }
        else if (_token != T.LBrace)
        {
            do
            {
                Next();
            }
            while (Eat(T.Dot));
        }

        if (_token == T.LBrace)
        {
            Next();
            Enter(isFunction: true);
            var hasCode = ParseStatements(T.RBrace).Any(s => !IsErased(s));
            Next();
            if (hasCode && !_isAmbient)
            {
                throw Error("A namespace with code in it isn't supported. Use a module instead.", start);
            }
        }
        else
        {
            EndStatement();
        }

        _isOpenEnded = false;
        return Discard(state, start);
    }

    private Node ParseEnum(int start)
    {
        var node = new Node(K.Enum, start);
        Next();
        node.A = ParseBindingName(isVar: false);
        Expect(T.LBrace);
        node.Items = [];
        var outer = Enter(isFunction: true);
        while (_token != T.RBrace)
        {
            var member = new Node(K.EnumMember, _start) { Text = ParsePropertyKey(out _).Text };
            if (Eat(T.Eq))
            {
                member.A = ParseAssign();
            }

            node.Items.Add(Done(member));
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        _scope = outer;
        Expect(T.RBrace);
        _enums.Add((node, _scope.Find(node.A.Text!)!));
        return Done(node);
    }

    /// <summary>Whether there is an await using x here, which waits for what it is about to be disposed of.</summary>
    private bool IsAwaitUsing() => _isAsync && IsName("await") && Peek(() => IsName("using") && !_afterNewline && Peek(() => _token == T.Name && !_afterNewline));

    private Node ParseVariables(string kind)
    {
        var node = new Node(K.Var, _start) { Text = kind, Items = [], Flags = EatName("await") ? F.Async : F.None };
        Next();
        do
        {
            var declarator = new Node(K.Declarator, _start) { A = ParseBindingTarget(kind == "var") };
            SkipAnnotation(canBeCertain: true);
            if (Eat(T.Eq))
            {
                declarator.B = ParseAssign();
            }

            node.Items.Add(Done(declarator));
        }
        while (Eat(T.Comma));
        return Done(node);
    }

    private Node ParseFor()
    {
        var node = new Node(K.For, _start);
        Next();
        var (awaitStart, isAwait) = (_start, EatName("await"));
        Expect(T.LParen);
        var outer = Enter(isFunction: false);
        _isInForInit = true;
        if (_token == T.Var || _token == T.Const)
        {
            node.A = ParseVariables(_token == T.Var ? "var" : "const");
        }
        else if (IsName("let") && Peek(() => _token is T.Name or T.LBracket or T.LBrace))
        {
            node.A = ParseVariables("let");
        }
        else if (IsName("using") && Peek(() => _token == T.Name && !_afterNewline && (!IsName("of") || Peek(() => _token is T.Eq or T.Semicolon or T.Comma))) || IsAwaitUsing())
        {
            node.A = ParseVariables("using");
        }
        else if (_token != T.Semicolon)
        {
            node.A = ParseExpression();
        }

        _isInForInit = false;
        if (IsName("of") || _token == T.In)
        {
            node.Kind = _token == T.In ? K.ForIn : K.ForOf;
            node.Flags = isAwait ? F.Async : F.None;
            Next();
            node.B = node.Kind == K.ForIn ? ParseExpression() : ParseAssign();
        }
        else if (isAwait)
        {
            throw Error("'await' can't be here.", awaitStart);
        }
        else
        {
            Expect(T.Semicolon);
            node.B = _token == T.Semicolon ? null : ParseExpression();
            Expect(T.Semicolon);
            node.C = _token == T.RParen ? null : ParseExpression();
        }

        Expect(T.RParen);
        node.D = ParseInner();
        _scope = outer;
        return Done(node);
    }

    private Node ParseTry()
    {
        var node = new Node(K.Try, _start);
        Next();
        node.A = ParseBlock();
        if (Eat(T.Catch))
        {
            var outer = Enter(isFunction: false);
            if (Eat(T.LParen))
            {
                node.B = ParseBindingTarget(isVar: false);
                SkipAnnotation();
                Expect(T.RParen);
            }

            node.C = ParseBlock();
            _scope = outer;
        }

        node.D = Eat(T.Finally) ? ParseBlock() : null;
        return Done(node);
    }

    private Node ParseSwitch()
    {
        var node = new Node(K.Switch, _start) { Items = [] };
        Next();
        node.A = ParseParenthesized();
        Expect(T.LBrace);
        var outer = Enter(isFunction: false);
        while (_token != T.RBrace)
        {
            var item = new Node(K.Case, _start) { Items = [] };
            if (Eat(T.Case))
            {
                var isBeforeColon = _isBeforeColon;
                _isBeforeColon = true;
                item.A = ParseExpression();
                _isBeforeColon = isBeforeColon;
            }
            else
            {
                Expect(T.Default);
            }

            Expect(T.Colon);
            while (_token is not (T.Case or T.Default or T.RBrace))
            {
                item.Items.Add(ParseStatement());
            }

            node.Items.Add(Done(item));
        }

        _scope = outer;
        Next();
        _isOpenEnded = false;
        return Done(node);
    }

    // Modules

    private string ParseModuleName()
    {
        if (_token != T.String)
        {
            throw Unexpected();
        }

        var name = ValueOf(_source.AsSpan(_start, _end - _start));
        Next();
        return name;
    }

    private Node? ParseImportAttributes()
    {
        if (_token != T.With)
        {
            return null;
        }

        Next();
        return ParseObject();
    }

    private Node ParseImport()
    {
        var node = new Node(K.Import, _start) { Items = [] };
        _hasModuleSyntax |= !_isAmbient;
        Next();
        if (_token == T.String)
        {
            node.Text = ParseModuleName();
            node.Items = null;
            node.D = ParseImportAttributes();
            EndStatement();
            return Done(node);
        }

        var isType = _language.IsTypeScript && IsName("type")
            && Peek(() => _token is T.LBrace or T.Star || _token == T.Name && (!IsName("from") || Peek(() => IsName("from") || _token == T.Eq)));
        var outer = _scope;
        if (isType)
        {
            // What is imported can't be used as a value, or exported as one.
            Next();
            _scope = new(outer, isFunction: true);
        }

        if (_token == T.Name)
        {
            var name = ParseBindingName(isVar: false);
            if (_language.IsTypeScript && Eat(T.Eq))
            {
                node.Kind = K.ImportEquals;
                node.A = name;
                if (IsName("require") && Peek(() => _token == T.LParen))
                {
                    _hasModuleSyntax = true;
                }

                node.B = ParseAssign();
                EndStatement();
                _scope = outer;
                return isType ? Erased(node.Start) : Done(node);
            }

            node.Items.Add(new(K.ImportSpec, name.Start) { Text = "default", A = name, End = name.End });
            if (!Eat(T.Comma))
            {
                goto from;
            }
        }

        if (_token == T.Star)
        {
            var item = new Node(K.ImportSpec, _start) { Text = "*" };
            Next();
            if (!EatName("as"))
            {
                throw Unexpected();
            }

            item.A = ParseBindingName(isVar: false);
            node.Items.Add(Done(item));
        }
        else
        {
            Expect(T.LBrace);
            var scope = _scope;
            while (_token != T.RBrace)
            {
                var item = new Node(K.ImportSpec, _start);
                var isTypeItem = EatTypeInList();
                _scope = isTypeItem ? new(scope, isFunction: true) : scope;
                var (text, start, isReserved) = ParseExternalName();
                item.Text = text;
                if (EatName("as"))
                {
                    item.A = ParseBindingName(isVar: false);
                }
                else
                {
                    if (isReserved)
                    {
                        throw Unexpected();
                    }

                    item.A = Declare(new(K.Ident, start) { Text = text, End = _previousEnd }, isVar: false);
                }

                item.Flags = isTypeItem ? F.TypeOnly : F.None;
                node.Items.Add(Done(item));
                if (!Eat(T.Comma))
                {
                    break;
                }
            }

            _scope = scope;
            Expect(T.RBrace);
        }

    from:
        _scope = outer;
        if (!EatName("from"))
        {
            throw Unexpected();
        }

        node.Text = ParseModuleName();
        node.D = ParseImportAttributes();
        EndStatement();
        return isType ? Erased(node.Start) : Done(node);
    }

    /// <summary>The word type before a name in a list, which can be a name too.</summary>
    private bool EatTypeInList()
    {
        if (!_language.IsTypeScript || !IsName("type")
            || !Peek(() => _token == T.String || IsAnyName && (!IsName("as") || Peek(() => _token is T.Comma or T.RBrace || IsName("as") && Peek(() => IsAnyName)))))
        {
            return false;
        }

        Next();
        return true;
    }

    private (string Text, int Start, bool IsReserved) ParseExternalName()
    {
        var start = _start;
        if (_token == T.String)
        {
            return (ParseModuleName(), start, true);
        }

        if (!IsAnyName)
        {
            throw Unexpected();
        }

        var (name, isReserved) = (_value!, _token != T.Name);
        Next();
        return (name, start, isReserved);
    }

    private Node ParseExport()
    {
        var node = new Node(K.ExportNamed, _start);
        _hasModuleSyntax |= !_isAmbient;
        Next();
        switch (_token)
        {
            case T.Default:
                return ParseExportDefault(node);
            case T.Star:
                Next();
                node.Kind = K.ExportAll;
                if (EatName("as"))
                {
                    var (text, start, _) = ParseExternalName();
                    node.A = new(K.Ident, start) { Text = text, End = _previousEnd };
                }

                if (!EatName("from"))
                {
                    throw Unexpected();
                }

                node.Text = ParseModuleName();
                node.D = ParseImportAttributes();
                EndStatement();
                return Done(node);
            case T.LBrace:
                return ParseExportList(node);
            case T.Eq when _language.IsTypeScript:
                if (!_isAmbient)
                {
                    throw Error("'export =' isn't supported. Use 'export default' instead.", node.Start);
                }

                Next();
                ParseExpression();
                EndStatement();
                return Done(node);
            case T.Name when _language.IsTypeScript && IsName("as"):
                Next();
                Next();
                Next();
                EndStatement();
                return Erased(node.Start);
            case T.Name when _language.IsTypeScript && IsName("type") && Peek(() => _token is T.LBrace or T.Star):
                var state = Save();
                Next();
                if (_token == T.LBrace)
                {
                    ParseExportList(node);
                }
                else
                {
                    Next();
                    if (EatName("as"))
                    {
                        Next();
                    }

                    EatName("from");
                    ParseModuleName();
                    EndStatement();
                }

                return Discard(state, node.Start);
        }

        node.A = ParseStatement();
        if (node.A.Kind is not (K.Var or K.Function or K.Class or K.Enum or K.ImportEquals or K.Erased))
        {
            throw Error("Only a declaration can be exported, such as 'export const a = 1'. Other names are written in braces, as in 'export { a }'.", node.A.Start);
        }

        if (IsErased(node.A))
        {
            EraseTo(node.Start);
            node.Kind = K.Erased;
        }

        return Done(node);
    }

    private Node ParseExportDefault(Node node)
    {
        node.Kind = K.ExportDefault;
        Next();
        var start = _start;
        if (_token == T.Function)
        {
            node.A = ParseFunction(start, F.Declaration);
        }
        else if (IsName("async") && Peek(() => _token == T.Function && !_afterNewline))
        {
            Next();
            node.A = ParseFunction(start, F.Declaration | F.Async);
        }
        else if (_token == T.Class)
        {
            node.A = ParseClass(start, F.Declaration);
        }
        else if (_language.IsTypeScript && _token == T.Name && _value is "abstract" or "interface" && ParseNamedStatement(start) is { } statement)
        {
            node.A = statement;
        }
        else
        {
            node.A = ParseAssign();
            EndStatement();
        }

        if (IsErased(node.A))
        {
            EraseTo(node.Start);
            node.Kind = K.Erased;
        }

        return Done(node);
    }

    private Node ParseExportList(Node node)
    {
        node.Items = [];
        Next();
        while (_token != T.RBrace)
        {
            var item = new Node(K.ExportSpec, _start);
            item.Flags = EatTypeInList() ? F.TypeOnly : F.None;
            var (text, start, _) = ParseExternalName();
            item.A = new(K.Ident, start) { Text = text, End = _previousEnd };
            item.Text = EatName("as") ? ParseExternalName().Text : text;
            node.Items.Add(Done(item));
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RBrace);
        if (EatName("from"))
        {
            node.Text = ParseModuleName();
            node.D = ParseImportAttributes();
        }
        else
        {
            foreach (var item in node.Items.Where(i => !i.Is(F.TypeOnly)))
            {
                _references.Add(new(item.A!, _scope));
            }
        }

        EndStatement();
        return Done(node);
    }

    // Functions and classes

    private Node ParseFunction(int start, F flags)
    {
        var node = new Node(K.Function, start) { Flags = flags };
        var state = Save();
        Next();
        node.Flags |= Eat(T.Star) ? F.Generator : F.None;
        Node? name = null;
        if (_token == T.Name)
        {
            name = new(K.Ident, _start) { Text = _value, End = _end };
            Next();
        }

        node.A = name;
        if (name is not null && node.Is(F.Declaration))
        {
            Declare(name, isVar: false);
        }

        var outer = Enter(isFunction: true);
        if (name is not null && !node.Is(F.Declaration))
        {
            Declare(name, isVar: false);
        }

        ParseFunctionRest(node);
        _scope = outer;
        if (node.B is null)
        {
            // Only one of several ways to call it, or a declaration of something that is elsewhere.
            if (!_language.IsTypeScript)
            {
                throw Unexpected();
            }

            EndStatement();
            _isOpenEnded = false;
            return Discard(state, start);
        }

        return Done(node);
    }

    /// <summary>The parameters and the body. The function has a scope already.</summary>
    private void ParseFunctionRest(Node node, bool isConstructor = false)
    {
        var (isAsync, isGenerator, isInForInit, isBeforeColon) = (_isAsync, _isGenerator, _isInForInit, _isBeforeColon);
        (_isAsync, _isGenerator, _isInForInit, _isBeforeColon) = (node.Is(F.Async), node.Is(F.Generator), false, false);
        SkipTypeParameters();
        ParseParameters(node, isConstructor);
        if (_token == T.Colon && _language.IsTypeScript)
        {
            var start = _previousEnd;
            Next();
            SkipReturnType();
            EraseTo(start);
        }

        if (_token == T.LBrace)
        {
            node.B = ParseBody(node);
        }

        (_isAsync, _isGenerator, _isInForInit, _isBeforeColon) = (isAsync, isGenerator, isInForInit, isBeforeColon);
    }

    private Node ParseBody(Node function)
    {
        var outer = _scope;
        if (function.Items!.Exists(p => p.Kind != K.Ident))
        {
            _scope = new(outer, isFunction: true) { IsBody = true };
            _scopes.Add(_scope);
        }

        var body = ParseBlock(hasScope: false);
        _scope = outer;
        return body;
    }

    private void ParseParameters(Node node, bool isConstructor)
    {
        node.Items = [];
        Expect(T.LParen);
        while (_token != T.RParen)
        {
            if (_token == T.At)
            {
                throw Error("Decorators aren't supported.", _start);
            }

            if (_token == T.This && _language.IsTypeScript)
            {
                var start = _start;
                Next();
                Expect(T.Colon);
                SkipType();
                Eat(T.Comma);
                EraseTo(start);
                continue;
            }

            var isProperty = false;
            while (isConstructor && _language.IsTypeScript && _token == T.Name && _value is "public" or "private" or "protected" or "readonly" or "override"
                && Peek(() => _token is T.Name or T.LBrace or T.LBracket))
            {
                var start = _start;
                Next();
                _erasures.Add(new(start, _start, ""));
                isProperty = true;
            }

            var parameter = ParseBindingElement();
            parameter.Flags |= isProperty ? F.ParameterProperty : F.None;
            node.Items.Add(parameter);
            if (parameter.Kind == K.Rest && !_isAmbient || !Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RParen);
    }

    /// <summary>A parameter or a part of a pattern, with what it is when it is missing.</summary>
    private Node ParseBindingElement(bool isVar = false)
    {
        var start = _start;
        if (Eat(T.Ellipsis))
        {
            var rest = Done(new(K.Rest, start) { A = ParseBindingTarget(isVar) });
            SkipAnnotation();
            return rest;
        }

        var target = ParseBindingTarget(isVar);
        if (_token == T.Question && _language.IsTypeScript)
        {
            var before = _previousEnd;
            Next();
            EraseTo(before);
        }

        SkipAnnotation();
        return Eat(T.Eq) ? Done(new(K.AssignPattern, start) { A = target, B = ParseAssign() }) : target;
    }

    private Node Declare(Node name, bool isVar)
    {
        var scope = _scope;
        while (isVar && !scope.IsFunction)
        {
            scope = scope.Parent!;
        }

        if (scope.IsBody && scope.Parent!.Symbols?.ContainsKey(name.Text!) == true)
        {
            scope = scope.Parent;
        }

        scope.Declare(name.Text!);
        _references.Add(new(name, scope, IsDeclaration: true));
        return name;
    }

    private Node ParseBindingName(bool isVar)
    {
        if (_token != T.Name)
        {
            throw Unexpected();
        }

        var name = new Node(K.Ident, _start) { Text = _value, End = _end };
        Next();
        return Declare(name, isVar);
    }

    private Node ParseBindingTarget(bool isVar)
    {
        var start = _start;
        if (_token == T.LBracket)
        {
            var array = new Node(K.ArrayPattern, start) { Items = [] };
            Next();
            while (_token != T.RBracket)
            {
                if (_token == T.Comma)
                {
                    array.Items.Add(new(K.Hole, _start) { End = _start });
                    Next();
                    continue;
                }

                array.Items.Add(ParseBindingElement(isVar));
                if (array.Items[^1].Kind == K.Rest || !Eat(T.Comma))
                {
                    break;
                }
            }

            Expect(T.RBracket);
            return Done(array);
        }

        if (_token != T.LBrace)
        {
            return ParseBindingName(isVar);
        }

        var pattern = new Node(K.ObjectPattern, start) { Items = [] };
        Next();
        while (_token != T.RBrace)
        {
            var property = new Node(K.Property, _start);
            if (_token == T.Ellipsis)
            {
                property = ParseBindingElement(isVar);
            }
            else
            {
                var isName = _token == T.Name;
                property.A = ParsePropertyKey(out var isComputed);
                property.Flags = isComputed ? F.Computed : F.None;
                if (Eat(T.Colon))
                {
                    property.B = ParseBindingElement(isVar);
                }
                else if (!isName)
                {
                    throw Unexpected();
                }
                else
                {
                    property.Flags |= F.Shorthand;
                    var name = Declare(new(K.Ident, property.A.Start) { Text = property.A.Text, End = property.A.End, Flags = F.ShortName }, isVar);
                    property.B = Eat(T.Eq) ? Done(new(K.AssignPattern, property.Start) { A = name, B = ParseAssign() }) : name;
                }

                Done(property);
            }

            pattern.Items.Add(property);
            if (property.Kind == K.Rest || !Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RBrace);
        return Done(pattern);
    }

    /// <summary>The name of a property. A computed one is an expression, and the others have their name as text.</summary>
    private Node ParsePropertyKey(out bool isComputed)
    {
        isComputed = false;
        var node = new Node(K.Ident, _start) { End = _end };
        switch (_token)
        {
            case T.LBracket:
                isComputed = true;
                Next();
                var isInForInit = _isInForInit;
                _isInForInit = false;
                node = ParseAssign();
                _isInForInit = isInForInit;
                Expect(T.RBracket);
                return node;
            case T.String:
                node.Kind = K.String;
                node.Text = ValueOf(_source.AsSpan(_start, _end - _start));
                break;
            case T.Number or T.BigInt:
                node.Kind = K.Number;
                node.Text = _source[_start.._end];
                break;
            case T.Private:
                node.Kind = K.PrivateName;
                node.Text = _value;
                break;
            case var _ when IsAnyName:
                node.Text = _value;
                break;
            default:
                throw Unexpected();
        }

        Next();
        return node;
    }

    private Node ParseClass(int start, F flags)
    {
        var node = new Node(K.Class, start) { Flags = flags, Items = [] };
        Next();
        Node? name = null;
        if (_token == T.Name && !(IsName("implements") && Peek(() => _token == T.Name)))
        {
            name = new(K.Ident, _start) { Text = _value, End = _end };
            Next();
        }

        node.A = name;
        if (name is not null && node.Is(F.Declaration))
        {
            Declare(name, isVar: false);
        }

        var outer = Enter(isFunction: false);
        if (name is not null && !node.Is(F.Declaration))
        {
            Declare(name, isVar: false);
        }

        SkipTypeParameters();
        if (Eat(T.Extends))
        {
            node.B = ParseCallChain();
            if (_token == T.Lt && _language.IsTypeScript)
            {
                var before = _previousEnd;
                SkipTypeArguments();
                EraseTo(before);
            }
        }

        if (IsName("implements") && _language.IsTypeScript)
        {
            var before = _previousEnd;
            Next();
            SkipTypes();
            EraseTo(before);
        }

        Expect(T.LBrace);
        _isOpenEnded = false;
        while (_token != T.RBrace)
        {
            if (Eat(T.Semicolon))
            {
                _isOpenEnded = false;
                continue;
            }

            if (ParseMember(node) is { } member)
            {
                node.Items.Add(member);
            }
        }

        _scope = outer;
        Next();
        _isOpenEnded = false;
        return Done(node);
    }

    private Node? ParseMember(Node type)
    {
        var (start, wasOpenEnded, state) = (_start, _isOpenEnded, Save());
        var member = new Node(K.Member, start);
        var (isAsync, isLeftOut) = (false, false);
        if (_token == T.At)
        {
            throw Error("Decorators aren't supported.", start);
        }

        while (_token == T.Name && IsModifier())
        {
            var before = _start;
            var modifier = _value;
            Next();
            switch (modifier)
            {
                case "static" when _token == T.LBrace:
                    var outerScope = Enter(isFunction: true);
                    var isInAsync = _isAsync;
                    _isAsync = false;
                    member.Flags |= F.Static;
                    member.B = ParseBlock(hasScope: false);
                    _isAsync = isInAsync;
                    _scope = outerScope;
                    return Done(member);
                case "static": member.Flags |= F.Static; break;
                case "async": isAsync = true; break;
                case "get": member.Flags |= F.Get; break;
                case "set": member.Flags |= F.Set; break;
                case "accessor": throw Error("'accessor' isn't supported.", before);
                default:
                    isLeftOut |= modifier is "declare" or "abstract";
                    _erasures.Add(new(before, _start, ""));
                    break;
            }
        }

        if (wasOpenEnded && _token is T.LBracket or T.Star && member.Flags == F.None && !isAsync)
        {
            _erasures.Add(new(_start, _start, ";"));
        }

        _isOpenEnded = false;
        var isGenerator = Eat(T.Star);
        if (_token == T.LBracket && _language.IsTypeScript && Peek(() => _token == T.Name && Peek(() => _token == T.Colon)))
        {
            // An index signature.
            Next();
            Next();
            Next();
            SkipType();
            Expect(T.RBracket);
            Expect(T.Colon);
            SkipType();
            return LeaveOut();
        }

        member.A = ParsePropertyKey(out var isComputed);
        member.Flags |= isComputed ? F.Computed : F.None;
        if (_token is T.Question or T.Bang && _language.IsTypeScript)
        {
            var before = _previousEnd;
            Next();
            EraseTo(before);
        }

        var outer = Enter(isFunction: true);
        if (_token is T.LParen or T.Lt)
        {
            member.Flags |= F.Method;
            var isConstructor = member.A.Text == "constructor" && !member.Is(F.Static | F.Computed);
            var function = new Node(K.Function, _start) { Flags = F.Method | (isAsync ? F.Async : F.None) | (isGenerator ? F.Generator : F.None) };
            ParseFunctionRest(function, isConstructor);
            _scope = outer;
            if (function.B is null || isLeftOut)
            {
                return LeaveOut();
            }

            member.B = Done(function);
            if (isConstructor && function.Items!.Exists(p => p.Is(F.ParameterProperty)))
            {
                _parameterProperties.Add((type, function));
            }

            return Done(member);
        }

        SkipAnnotation(canBeCertain: true);
        if (Eat(T.Eq))
        {
            var (isInAsync, isInGenerator) = (_isAsync, _isGenerator);
            (_isAsync, _isGenerator) = (false, false);
            member.B = ParseAssign();
            (_isAsync, _isGenerator) = (isInAsync, isInGenerator);
        }

        _scope = outer;
        if (isLeftOut)
        {
            return LeaveOut();
        }

        EndStatement();
        if (_isOpenEnded && member.B is null && member.A.Text is "get" or "set" or "static" or "accessor")
        {
            // Without its type, a property that is called get would belong to what is on the next line.
            _erasures.Add(new(_previousEnd, _previousEnd, ";"));
        }

        return Done(member);

        Node? LeaveOut()
        {
            if (!_language.IsTypeScript)
            {
                throw Unexpected();
            }

            Eat(T.Semicolon);
            _isOpenEnded = wasOpenEnded;
            Discard(state, start);
            return null;
        }

        bool IsModifier()
        {
            if (_end - _start != _value!.Length)
            {
                return false;
            }

            var isType = _language.IsTypeScript && _value is "public" or "private" or "protected" or "readonly" or "declare" or "abstract" or "override";
            if (!isType && _value is not ("static" or "async" or "get" or "set" or "accessor"))
            {
                return false;
            }

            var needsSameLine = _value is not ("static" or "get" or "set");
            // get and set don't come before a generator, so there it is the name of a field.
            var isAccessor = _value is "get" or "set";
            return Peek(() => !(needsSameLine && _afterNewline || isAccessor && _token == T.Star)
                && _token is not (T.LParen or T.Eq or T.Semicolon or T.RBrace or T.Colon or T.Question or T.Bang or T.Lt or T.Comma or T.End));
        }
    }
}
