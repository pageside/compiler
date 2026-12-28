namespace Pageside.Compiler;

public sealed partial class Parser
{
    private Node ParseParenthesized()
    {
        Expect(T.LParen);
        var node = ParseInside(ParseExpression);
        Expect(T.RParen);
        return node;
    }

    /// <summary>Inside brackets, the word in and a colon mean what they usually do.</summary>
    private Node ParseInside(Func<Node> parse)
    {
        var (isInForInit, isBeforeColon) = (_isInForInit, _isBeforeColon);
        (_isInForInit, _isBeforeColon) = (false, false);
        var node = parse();
        (_isInForInit, _isBeforeColon) = (isInForInit, isBeforeColon);
        return node;
    }

    private Node ParseExpression()
    {
        var first = ParseAssign();
        if (_token != T.Comma)
        {
            return first;
        }

        var node = new Node(K.Sequence, first.Start) { Items = [first] };
        while (Eat(T.Comma))
        {
            node.Items.Add(ParseAssign());
        }

        return Done(node);
    }

    private Node ParseAssign()
    {
        var start = _start;
        if (ParseArrow() is { } arrow)
        {
            return arrow;
        }

        if (_isGenerator && IsName("yield"))
        {
            var node = new Node(K.Yield, start);
            Next();
            if (!_afterNewline && _token is not (T.RParen or T.RBracket or T.RBrace or T.Comma or T.Semicolon or T.Colon or T.End or T.In))
            {
                node.Flags = Eat(T.Star) ? F.Generator : F.None;
                node.A = ParseAssign();
            }

            return Done(node);
        }

        var left = ParseConditional();
        ScanGreater();
        if (_token is < T.Eq or > T.CoalesceEq)
        {
            return left;
        }

        var assign = new Node(K.Assign, start) { A = left, Text = _source[_start.._end] };
        Next();
        assign.B = ParseAssign();
        return Done(assign);
    }

    private Node ParseConditional()
    {
        var test = ParseBinary(1);
        if (_token != T.Question)
        {
            return test;
        }

        Next();
        var node = new Node(K.Conditional, test.Start) { A = test };
        var (isInForInit, isBeforeColon) = (_isInForInit, _isBeforeColon);
        (_isInForInit, _isBeforeColon) = (false, true);
        node.B = ParseAssign();
        (_isInForInit, _isBeforeColon) = (isInForInit, isBeforeColon);
        Expect(T.Colon);
        node.C = ParseAssign();
        return Done(node);
    }

    private int Precedence() => _token switch
    {
        T.Coalesce => 1,
        T.Or => 2,
        T.And => 3,
        T.Pipe => 4,
        T.Caret => 5,
        T.Amp => 6,
        T.EqEq or T.NotEq or T.EqEqEq or T.NotEqEq => 7,
        T.Lt or T.Gt or T.LtEq or T.GtEq or T.Instanceof => 8,
        T.In => _isInForInit ? 0 : 8,
        T.Name when _language.IsTypeScript && !_afterNewline && (IsName("as") || IsName("satisfies")) => 8,
        T.Shl or T.Shr or T.UShr => 9,
        T.Plus or T.Minus => 10,
        T.Star or T.Slash or T.Percent => 11,
        T.Pow => 12,
        _ => 0,
    };

    private Node ParseBinary(int minimum)
    {
        var left = ParseUnary();
        while (true)
        {
            ScanGreater();
            var precedence = Precedence();
            if (precedence == 0 || precedence < minimum)
            {
                return left;
            }

            if (_token == T.Name)
            {
                var before = _previousEnd;
                Next();
                if (!Eat(T.Const))
                {
                    SkipType();
                }

                EraseTo(before);
                left = new(K.As, left.Start) { A = left, End = _previousEnd };
                continue;
            }

            var node = new Node(K.Binary, left.Start) { A = left, Text = _names.GetOperator(_source.AsSpan(_start, _end - _start)) };
            Next();
            node.B = ParseBinary(precedence == 12 ? 12 : precedence + 1);
            left = Done(node);
        }
    }

    private Node ParseUnary()
    {
        var start = _start;
        switch (_token)
        {
            case T.Bang or T.Tilde or T.Plus or T.Minus or T.Typeof or T.Void or T.Delete:
                var node = new Node(K.Unary, start) { Text = _names.GetOperator(_source.AsSpan(_start, _end - _start)) };
                Next();
                node.A = ParseUnary();
                return Done(node);
            case T.PlusPlus or T.MinusMinus:
                node = new Node(K.Update, start) { Text = _source[_start.._end] };
                Next();
                node.A = ParseUnary();
                return Done(node);
            case T.Lt when _language is { IsTypeScript: true, HasJsx: false }:
                Next();
                if (!Eat(T.Const))
                {
                    SkipType();
                }

                Expect(T.Gt);
                _erasures.Add(new(start, _start, ""));
                return Done(new(K.As, start) { A = ParseUnary() });
            case T.Name when _isAsync && IsName("await") && Peek(StartsOperand):
                Next();
                return Done(new(K.Await, start) { A = ParseUnary() });
        }

        var operand = ParseCallChain();
        if (_token is T.PlusPlus or T.MinusMinus && !_afterNewline)
        {
            operand = new(K.Update, start) { Text = _source[_start.._end], A = operand, Flags = F.Postfix };
            Next();
            Done(operand);
        }

        return operand;
    }

    /// <summary>Whether await is an operator here, and not the name of a variable in an old script.</summary>
    private bool StartsOperand() => _token is not (T.End or T.RParen or T.RBracket or T.RBrace or T.Comma or T.Semicolon or T.Colon or T.Dot or T.Arrow or T.In or T.Instanceof or (>= T.Coalesce and <= T.Pow and not (T.Lt or T.Plus or T.Minus or T.Slash)) or (>= T.Eq and <= T.CoalesceEq and not T.SlashEq));

    private Node ParseCallChain(bool canCall = true)
    {
        var (start, isPure) = (_start, _afterPure);
        var node = _token == T.New ? ParseNew() : ParsePrimary();
        while (true)
        {
            switch (_token)
            {
                case T.Dot:
                    Next();
                    node = ParseMemberName(node, F.None);
                    continue;
                case T.QuestionDot when canCall:
                    Next();
                    if (_token == T.LBracket)
                    {
                        node = ParseIndex(node);
                        node.Flags |= F.Optional;
                    }
                    else if (_token == T.LParen || _token == T.Lt && SkipTypeArgumentsOfCall())
                    {
                        node = ParseArguments(new(K.Call, start) { A = node, Flags = F.Optional });
                    }
                    else
                    {
                        node = ParseMemberName(node, F.Optional);
                    }

                    continue;
                case T.LBracket:
                    node = ParseIndex(node);
                    continue;
                case T.LParen when canCall:
                    node = ParseArguments(new(K.Call, start) { A = node });
                    if (isPure)
                    {
                        node.Flags |= F.Pure;
                        isPure = false;
                    }

                    continue;
                case T.Template or T.TemplateHead when IsOptionalChain(node):
                    throw Error("A template can't come after '?.'.", _start);
                case T.Template or T.TemplateHead:
                    node = new(K.Tagged, start) { A = node, B = ParseTemplate() };
                    if (isPure)
                    {
                        node.Flags |= F.Pure;
                        isPure = false;
                    }

                    Done(node);
                    continue;
                case T.Bang when _language.IsTypeScript && !_afterNewline:
                    var before = _previousEnd;
                    Next();
                    EraseTo(before);
                    node = new(K.As, start) { A = node, End = _previousEnd };
                    continue;
                case T.Lt or T.Shl when _language.IsTypeScript && SkipTypeArgumentsOfCall():
                    continue;
            }

            if (isPure && node.Kind == K.New)
            {
                node.Flags |= F.Pure;
            }

            return node;
        }
    }

    internal static bool IsOptionalChain(Node node)
    {
        for (; node.Kind is K.Dot or K.Index or K.Call; node = node.A!)
        {
            if (node.Is(F.Optional))
            {
                return true;
            }
        }

        return false;
    }

    private Node ParseMemberName(Node of, F flags)
    {
        if (!IsAnyName && _token != T.Private)
        {
            throw Unexpected();
        }

        var node = new Node(K.Dot, of.Start) { A = of, Text = _value, Flags = flags, End = _end };
        Next();
        return node;
    }

    private Node ParseIndex(Node of)
    {
        Next();
        var node = new Node(K.Index, of.Start) { A = of, B = ParseInside(ParseExpression) };
        Expect(T.RBracket);
        return Done(node);
    }

    private Node ParseArguments(Node call)
    {
        call.Items = [];
        Expect(T.LParen);
        var (isInForInit, isBeforeColon) = (_isInForInit, _isBeforeColon);
        (_isInForInit, _isBeforeColon) = (false, false);
        while (_token != T.RParen)
        {
            call.Items.Add(ParseSpreadable());
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        (_isInForInit, _isBeforeColon) = (isInForInit, isBeforeColon);
        Expect(T.RParen);
        return Done(call);
    }

    private Node ParseSpreadable()
    {
        var start = _start;
        return Eat(T.Ellipsis) ? Done(new(K.Spread, start) { A = ParseAssign() }) : ParseAssign();
    }

    private Node ParseNew()
    {
        var start = _start;
        Next();
        if (Eat(T.Dot))
        {
            return EatName("target") ? Done(new(K.NewTarget, start)) : throw Unexpected();
        }

        var node = new Node(K.New, start) { A = ParseCallChain(canCall: false) };
        return _token == T.LParen ? ParseArguments(node) : Done(node);
    }

    private Node ParseTemplate()
    {
        var node = new Node(K.Template, _start) { Items = [] };
        while (_token == T.TemplateHead)
        {
            Next();
            node.Items.Add(ParseInside(ParseExpression));
            if (_token != T.RBrace)
            {
                throw Unexpected();
            }

            _position = _end;
            ScanTemplate();
            _end = _position;
        }

        Next();
        return Done(node);
    }

    private Node ParsePrimary()
    {
        var start = _start;
        Node Word(K kind)
        {
            Next();
            return Done(new(kind, start));
        }

        switch (_token)
        {
            case T.Name:
                if (IsName("async") && Peek(() => _token == T.Function && !_afterNewline))
                {
                    Next();
                    return ParseFunction(start, F.Async);
                }

                var name = new Node(K.Ident, start) { Text = _value, End = _end };
                Next();
                _references.Add(new(name, _scope));
                return name;
            case T.String:
                var text = new Node(K.String, start) { Text = ValueOf(_source.AsSpan(_start, _end - _start)) };
                Next();
                return Done(text);
            case T.Number:
                var number = new Node(K.Number, start) { Text = _source[_start.._end].Replace("_", "") };
                Next();
                return Done(number);
            case T.BigInt: return Word(K.BigInt);
            case T.This: return Word(K.This);
            case T.Super: return Word(K.Super);
            case T.Null: return Word(K.Null);
            case T.True: return Word(K.True);
            case T.False: return Word(K.False);
            case T.Slash or T.SlashEq:
                ScanRegex();
                return Word(K.Regex);
            case T.Template or T.TemplateHead:
                return ParseTemplate();
            case T.LParen:
                var paren = new Node(K.Paren, start) { A = ParseParenthesized() };
                return Done(paren);
            case T.LBracket:
                return ParseArray();
            case T.LBrace:
                return ParseObject();
            case T.Function:
                return ParseFunction(start, F.None);
            case T.Class:
                return ParseClass(start, F.None);
            case T.Private:
                // #name in object
                var member = new Node(K.PrivateName, start) { Text = _value };
                Next();
                return Done(member);
            case T.Lt when _language.HasJsx:
                var element = ParseJsx();
                Next();
                return element;
            case T.Import:
                Next();
                if (Eat(T.Dot))
                {
                    _hasModuleSyntax = true;
                    return EatName("meta") ? Done(new(K.ImportMeta, start)) : throw Unexpected();
                }

                Expect(T.LParen);
                var import = new Node(K.ImportCall, start) { A = ParseInside(ParseAssign) };
                if (Eat(T.Comma) && _token != T.RParen)
                {
                    import.B = ParseInside(ParseAssign);
                    Eat(T.Comma);
                }

                Expect(T.RParen);
                return Done(import);
            case T.At:
                throw Error("Decorators aren't supported.", start);
            default:
                throw Unexpected();
        }
    }

    private Node ParseArray() => ParseInside(() =>
    {
        var node = new Node(K.Array, _start) { Items = [] };
        Next();
        while (_token != T.RBracket)
        {
            if (_token == T.Comma)
            {
                node.Items.Add(new(K.Hole, _start) { End = _start });
                Next();
                continue;
            }

            node.Items.Add(ParseSpreadable());
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RBracket);
        return Done(node);
    });

    private Node ParseObject() => ParseInside(() =>
    {
        var node = new Node(K.Object, _start) { Items = [] };
        Next();
        while (_token != T.RBrace)
        {
            node.Items.Add(_token == T.Ellipsis ? ParseSpreadable() : ParseProperty());
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RBrace);
        return Done(node);
    });

    private Node ParseProperty()
    {
        var node = new Node(K.Property, _start);
        var (flags, word) = (F.Method, _token == T.Name && !HasEscape ? _value : null);
        if (word is "async" or "get" or "set"
            && Peek(() => _token is not (T.Comma or T.Colon or T.LParen or T.RBrace or T.Eq or T.Lt) && !(word == "async" && _afterNewline)))
        {
            flags |= word == "async" ? F.Async : F.None;
            node.Flags |= word == "get" ? F.Get : word == "set" ? F.Set : F.None;
            Next();
        }

        flags |= (node.Flags & (F.Get | F.Set)) == 0 && Eat(T.Star) ? F.Generator : F.None;
        var isName = _token == T.Name;
        node.A = ParsePropertyKey(out var isComputed);
        node.Flags |= isComputed ? F.Computed : F.None;
        if (_token == T.LParen || _token == T.Lt && _language.IsTypeScript)
        {
            node.Flags |= F.Method;
            var function = new Node(K.Function, _start) { Flags = flags };
            var outer = Enter(isFunction: true);
            ParseFunctionRest(function);
            _scope = outer;
            node.B = function.B is null ? throw Unexpected() : Done(function);
        }
        else if (flags != F.Method || node.Is(F.Get | F.Set))
        {
            throw Unexpected();
        }
        else if (Eat(T.Colon))
        {
            node.B = ParseAssign();
        }
        else if (isName)
        {
            node.Flags |= F.Shorthand;
            var name = new Node(K.Ident, node.A.Start) { Text = node.A.Text, End = node.A.End, Flags = F.ShortName };
            _references.Add(new(name, _scope));
            // {a = 1} is right only when the object turns out to be a pattern.
            node.B = Eat(T.Eq) ? Done(new(K.AssignPattern, node.Start) { A = name, B = ParseAssign() }) : name;
        }
        else
        {
            throw Unexpected();
        }

        return Done(node);
    }

    // Arrow functions

    private Node? ParseArrow()
    {
        var start = _start;
        if (_token == T.Name)
        {
            if (IsName("async") && Peek(() => !_afterNewline && (_token == T.Name && PeekArrow(_end) || _token == T.LParen && MayBeArrow() != false || _token == T.Lt)))
            {
                var state = Save();
                Next();
                if (_token == T.Name)
                {
                    return ParseArrowOfName(start, F.Async);
                }

                if (_token == T.LParen ? ParseArrowOfList(start, F.Async) is { } arrow : (arrow = TryArrowOfList(start, F.Async)!) is not null)
                {
                    return arrow;
                }

                Restore(state);
                return null;
            }

            return PeekArrow(_end) ? ParseArrowOfName(start, F.None) : null;
        }

        if (_token == T.LParen)
        {
            return ParseArrowOfList(start, F.None);
        }

        // <T,>(a: T) => a. In a file with JSX, the comma or extends tells that it isn't an element.
        if (_token == T.Lt && _language.IsTypeScript
            && (!_language.HasJsx || Peek(() => _token == T.Const || _token == T.Name && Peek(() => _token is T.Comma or T.Eq || _token == T.Extends && Peek(() => _token is not (T.Eq or T.Gt or T.Slash))))))
        {
            return TryArrowOfList(start, F.None);
        }

        return null;
    }

    private bool PeekArrow(int position)
    {
        position = AfterTrivia(position);
        return At(position) == '=' && At(position + 1) == '>';
    }

    private Node ParseArrowOfName(int start, F flags)
    {
        var node = new Node(K.Function, start) { Flags = flags | F.Arrow };
        var outer = Enter(isFunction: true);
        node.Items = [ParseBindingName(isVar: false)];
        return ParseArrowBody(node, outer);
    }

    private Node? ParseArrowOfList(int start, F flags) => MayBeArrow() switch
    {
        true => ReadArrowOfList(start, flags),
        null => TryArrowOfList(start, flags),
        _ => null,
    };

    private Node? TryArrowOfList(int start, F flags)
    {
        var state = Save();
        var context = (_isAsync, _isGenerator, _isInForInit, _isBeforeColon);
        try
        {
            var node = ReadArrowOfList(start, flags);
            // In a ? (b) : c => d, the parentheses aren't parameters with a return type.
            if (!_isBeforeColon || _token == T.Colon)
            {
                return node;
            }
        }
        catch (SyntaxException)
        {
            // It was something else.
        }

        (_isAsync, _isGenerator, _isInForInit, _isBeforeColon) = context;
        Restore(state);
        return null;
    }

    private Node ReadArrowOfList(int start, F flags)
    {
        var node = new Node(K.Function, start) { Flags = flags | F.Arrow };
        var outer = Enter(isFunction: true);
        SkipTypeParameters();
        var (isInForInit, isBeforeColon) = (_isInForInit, _isBeforeColon);
        (_isInForInit, _isBeforeColon) = (false, false);
        ParseParameters(node, isConstructor: false);
        (_isInForInit, _isBeforeColon) = (isInForInit, isBeforeColon);
        if (_token == T.Colon && _language.IsTypeScript)
        {
            // The arrow has to be on the same line as the parenthesis.
            var before = _previousEnd;
            Next();
            SkipReturnType();
            _erasures.Add(new(before, _start, " "));
            _afterNewline = false;
        }

        return ParseArrowBody(node, outer);
    }

    private Node ParseArrowBody(Node node, Scope outer)
    {
        if (_token != T.Arrow || _afterNewline)
        {
            throw Unexpected();
        }

        var (isAsync, isGenerator) = (_isAsync, _isGenerator);
        (_isAsync, _isGenerator) = (node.Is(F.Async), false);
        Next();
        if (_token == T.LBrace)
        {
            var (isInForInit, isBeforeColon) = (_isInForInit, _isBeforeColon);
            (_isInForInit, _isBeforeColon) = (false, false);
            node.B = ParseBody(node);
            (_isInForInit, _isBeforeColon) = (isInForInit, isBeforeColon);
        }
        else
        {
            node.B = ParseAssign();
        }

        (_isAsync, _isGenerator) = (isAsync, isGenerator);
        _scope = outer;
        return Done(node);
    }

    /// <summary>Whether what is in the parentheses are the parameters of an arrow function, or nothing if it takes more to know.</summary>
    private bool? MayBeArrow()
    {
        var position = _position;
        while (true)
        {
            position = AfterTrivia(position);
            var c = At(position);
            if (c == ')')
            {
                position++;
                break;
            }

            if (c == '.' && At(position + 1) == '.' && At(position + 2) == '.')
            {
                position = AfterTrivia(position + 3);
                c = At(position);
            }

            if (c is '{' or '[')
            {
                position = AfterBrackets(position);
            }
            else if (IsNamePart(c) && c is not (>= '0' and <= '9'))
            {
                while (IsNamePart(At(position)))
                {
                    position++;
                }
            }
            else
            {
                return false;
            }

            position = AfterTrivia(position);
            c = At(position);
            if (c == ',')
            {
                position++;
                continue;
            }

            if (c == ')')
            {
                position++;
                break;
            }

            // A default value, a type, or a name after a modifier.
            if (c == '=' && At(position + 1) is not ('=' or '>') || _language.IsTypeScript && c is ':' or '?')
            {
                position = AfterBrackets(_start);
                break;
            }

            return false;
        }

        position = AfterTrivia(position);
        return At(position) == '=' && At(position + 1) == '>' ? true : At(position) == ':' && _language.IsTypeScript ? null : false;
    }

    private int AfterTrivia(int position)
    {
        while (true)
        {
            var c = At(position);
            if (char.IsWhiteSpace(c))
            {
                position++;
            }
            else if (c == '/' && At(position + 1) == '/')
            {
                position = _source.IndexOf('\n', position) is var end and >= 0 ? end : _source.Length;
            }
            else if (c == '/' && At(position + 1) == '*')
            {
                position = _source.IndexOf("*/", position + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : _source.Length;
            }
            else
            {
                return position;
            }
        }
    }

    /// <summary>Finds the end of what begins with a bracket, without reading what is in it closely.</summary>
    private int AfterBrackets(int position)
    {
        var depth = 0;
        var last = '(';
        while (position < _source.Length)
        {
            var c = _source[position];
            switch (c)
            {
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    if (--depth == 0)
                    {
                        return position + 1;
                    }

                    break;
                case '"' or '\'':
                    for (position++; position < _source.Length && _source[position] != c && _source[position] != '\n'; position++)
                    {
                        position += _source[position] == '\\' ? 1 : 0;
                    }

                    break;
                case '`':
                    for (position++; position < _source.Length && _source[position] != '`'; position++)
                    {
                        if (_source[position] == '\\')
                        {
                            position++;
                        }
                        else if (_source[position] == '$' && At(position + 1) == '{')
                        {
                            position = AfterBrackets(position + 1) - 1;
                        }
                    }

                    break;
                case '/' when At(position + 1) is '/' or '*':
                    position = AfterTrivia(position);
                    continue;
                case '/' when !IsNamePart(last) && last is not (')' or ']' or '}' or '"' or '\'' or '`'):
                    for (var isInClass = false; ++position < _source.Length && (_source[position] != '/' || isInClass) && _source[position] != '\n';)
                    {
                        isInClass = _source[position] == '[' || isInClass && _source[position] != ']';
                        position += _source[position] == '\\' ? 1 : 0;
                    }

                    break;
            }

            last = char.IsWhiteSpace(c) ? last : c;
            position++;
        }

        return position;
    }

    // JSX

    /// <summary>Reads an element, and stops at the > that ends it. What comes after it is either code or more JSX.</summary>
    private Node ParseJsx()
    {
        var node = new Node(K.Jsx, _start) { B = new(K.JsxAttributes, _start) { Items = [] }, Items = [] };
        _jsx.Add(node);
        Next();
        if (_token != T.Gt)
        {
            node.A = ParseJsxName();
            if (_token == T.Lt && _language.IsTypeScript)
            {
                SkipTypeArguments();
            }

            while (_token is not (T.Gt or T.Slash))
            {
                node.B.Items!.Add(ParseJsxAttribute());
            }

            if (Eat(T.Slash))
            {
                if (_token != T.Gt)
                {
                    throw Unexpected();
                }

                node.End = _end;
                return node;
            }
        }

        while (true)
        {
            NextChild();
            var start = _start;
            if (_token == T.JsxText)
            {
                node.Items.Add(new(K.JsxText, start) { End = _end, Text = _source[start.._end] });
            }
            else if (_token == T.LBrace)
            {
                Next();
                Node child;
                if (_token == T.Ellipsis)
                {
                    child = ParseInside(ParseSpreadable);
                }
                else
                {
                    child = new(K.JsxExpression, start) { A = _token == T.RBrace ? null : ParseInside(ParseExpression) };
                }

                if (_token != T.RBrace)
                {
                    throw Unexpected();
                }

                (child.Start, child.End) = (start, _end);
                node.Items.Add(child);
            }
            else if (At(AfterTrivia(_position)) == '/')
            {
                Next();
                Next();
                var name = _token == T.Gt ? null : ParseJsxName(isEnd: true);
                if (_token != T.Gt)
                {
                    throw Unexpected();
                }

                if (NameOf(name) != NameOf(node.A))
                {
                    throw Error($"<{NameOf(node.A)}> has no end. The next one is </{NameOf(name)}>.", start);
                }

                node.End = _end;
                return node;
            }
            else
            {
                node.Items.Add(ParseJsx());
            }
        }

        string NameOf(Node? name) => name is null ? "" : string.Concat(_source[name.Start..name.End].Where(c => !char.IsWhiteSpace(c)));
    }

    private Node ParseJsxName(bool isEnd = false)
    {
        ExtendJsxName();
        var start = _start;
        if (!IsAnyName)
        {
            throw Unexpected();
        }

        var text = _value!;
        var isThis = _token == T.This;
        Next();
        if (_token == T.Colon)
        {
            Next();
            ExtendJsxName();
            text += ":" + _value;
            Next();
            return Done(new(K.JsxName, start) { Text = text });
        }

        if (_token != T.Dot && !isThis && (text[0] is >= 'a' and <= 'z' || text.Contains('-')))
        {
            return new(K.JsxName, start) { Text = text, End = _previousEnd };
        }

        var name = new Node(isThis ? K.This : K.Ident, start) { Text = text, End = _previousEnd };
        if (!isEnd && !isThis)
        {
            _references.Add(new(name, _scope));
        }

        while (Eat(T.Dot))
        {
            name = ParseMemberName(name, F.None);
        }

        return name;
    }

    private Node ParseJsxAttribute()
    {
        var node = new Node(K.JsxAttribute, _start);
        if (Eat(T.LBrace))
        {
            node = ParseInside(ParseSpreadable);
            Expect(T.RBrace);
            return node.Kind == K.Spread ? node : throw Error("Only {...props} can be here.", node.Start);
        }

        ExtendJsxName();
        if (!IsAnyName)
        {
            throw Unexpected();
        }

        node.Text = _value;
        Next();
        if (_token == T.Colon)
        {
            Next();
            ExtendJsxName();
            if (node.Text == "use" && Text.IsIdentifier(_value!))
            {
                // In SolidJS, this is a function that is called with the element.
                node.B = new(K.Ident, _start) { Text = _value, End = _end };
                _references.Add(new(node.B, _scope));
            }

            node.Text += ":" + _value;
            Next();
        }

        if (_token != T.Eq)
        {
            return Done(node);
        }

        NextAttributeValue();
        switch (_token)
        {
            case T.String:
                node.A = new(K.String, _start) { Text = System.Net.WebUtility.HtmlDecode(_source[(_start + 1)..(_end - 1)]), End = _end };
                break;
            case T.LBrace:
                Next();
                node.A = ParseInside(ParseAssign);
                if (_token != T.RBrace)
                {
                    throw Unexpected();
                }

                break;
            case T.Lt:
                node.A = ParseJsx();
                break;
            default:
                throw Unexpected();
        }

        Next();
        return Done(node);
    }
}
