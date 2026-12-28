namespace Pageside.Compiler;

// Types are only read to know where they end. Nothing in them is code that runs.
public sealed partial class Parser
{
    private bool _isInExtends;

    /// <summary>Leaves out the type after a colon, if there is one.</summary>
    /// <param name="canBeCertain">Whether it can begin with ! as in let a!: string.</param>
    private void SkipAnnotation(bool canBeCertain = false)
    {
        if (!_language.IsTypeScript)
        {
            return;
        }

        var before = _previousEnd;
        if (canBeCertain && _token == T.Bang && !_afterNewline)
        {
            Next();
        }

        if (_token == T.Colon)
        {
            Next();
            SkipType();
        }

        if (_previousEnd != before)
        {
            EraseTo(before);
        }
    }

    private void SkipReturnType()
    {
        // asserts a, asserts a is B and a is B
        if (IsName("asserts") && Peek(() => !_afterNewline && _token is T.Name or T.This))
        {
            Next();
        }

        if (_token is T.Name or T.This && Peek(() => !_afterNewline && IsName("is")))
        {
            Next();
            Next();
        }

        SkipType();
    }

    private void SkipTypeParameters()
    {
        if (_token != T.Lt || !_language.IsTypeScript)
        {
            return;
        }

        var before = _previousEnd;
        Next();
        while (_token != T.Gt)
        {
            while (_token is T.Const or T.In || IsName("out") && Peek(() => _token == T.Name))
            {
                Next();
            }

            if (_token != T.Name)
            {
                throw Unexpected();
            }

            Next();
            if (Eat(T.Extends))
            {
                SkipType();
            }

            if (Eat(T.Eq))
            {
                SkipType();
            }

            if (!Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.Gt);
        EraseTo(before);
    }

    private void SkipTypeArguments()
    {
        if (!TrySkipTypeArguments())
        {
            throw Unexpected();
        }
    }

    /// <summary>Reads what is between &lt; and &gt;. It isn't left out yet.</summary>
    private bool TrySkipTypeArguments()
    {
        if (_token == T.Shl)
        {
            // f<<T>(a: T) => T>()
            (_token, _position, _end) = (T.Lt, _start + 1, _start + 1);
        }

        Next();
        while (_token != T.Gt)
        {
            SkipType();
            if (!Eat(T.Comma))
            {
                break;
            }
        }

        return Eat(T.Gt);
    }

    /// <summary>Leaves out the type arguments of a call, if that is what they are and not a comparison.</summary>
    private bool SkipTypeArgumentsOfCall()
    {
        if (!_language.IsTypeScript)
        {
            return false;
        }

        var state = Save();
        try
        {
            if (TrySkipTypeArguments())
            {
                var follows = _token is T.LParen or T.Template or T.TemplateHead
                    || _token is not (T.Lt or T.Gt or T.Plus or T.Minus) && (_afterNewline || Precedence() > 0 || !StartsExpression());
                if (follows)
                {
                    EraseTo(state.PreviousEnd);
                    return true;
                }
            }
        }
        catch (SyntaxException)
        {
            // It was something else.
        }

        Restore(state);
        return false;
    }

    private bool StartsExpression() => _token is T.Name or T.Private or T.Number or T.BigInt or T.String or T.LBrace or T.LBracket or T.Slash or T.SlashEq
        or T.Bang or T.Tilde or T.PlusPlus or T.MinusMinus or T.Class or T.Delete or T.False or T.Function or T.Import or T.New or T.Null or T.Super or T.This
        or T.True or T.Typeof or T.Void;

    private void SkipTypes()
    {
        do
        {
            SkipType();
        }
        while (Eat(T.Comma));
    }

    private void SkipType()
    {
        var isInExtends = _isInExtends;
        _isInExtends = false;
        SkipUnionType();
        if (_token == T.Extends && !_afterNewline)
        {
            Next();
            _isInExtends = true;
            SkipUnionType();
            _isInExtends = false;
            Expect(T.Question);
            SkipType();
            Expect(T.Colon);
            SkipType();
        }

        _isInExtends = isInExtends;
    }

    private void SkipUnionType()
    {
        if (_token is T.Pipe or T.Amp)
        {
            Next();
        }

        do
        {
            SkipPrefixedType();
        }
        while (Eat(T.Pipe) || Eat(T.Amp));
    }

    private void SkipPrefixedType()
    {
        while (_token == T.Name && _value is "keyof" or "unique" or "readonly" && Peek(StartsType))
        {
            Next();
        }

        if (IsName("infer") && Peek(() => _token == T.Name))
        {
            Next();
            Next();
            if (_token == T.Extends)
            {
                var state = Save();
                Next();
                SkipUnionType();
                // In A extends infer B extends C ? D : E, the question mark belongs to the first extends.
                if (_token == T.Question && !_isInExtends)
                {
                    Restore(state);
                }
            }

            return;
        }

        // A function type goes on as far as it can.
        if (_token == T.New || IsName("abstract") && Peek(() => _token == T.New) || _token == T.Lt || _token == T.LParen && IsFunctionType())
        {
            EatName("abstract");
            Eat(T.New);
            SkipSignature();
            Expect(T.Arrow);
            SkipReturnType();
            return;
        }

        SkipPrimaryType();
        while (_token == T.LBracket && !_afterNewline)
        {
            Next();
            if (_token != T.RBracket)
            {
                SkipType();
            }

            Expect(T.RBracket);
        }
    }

    private bool StartsType() => _token is T.Name or T.LBrace or T.LParen or T.LBracket or T.String or T.Number or T.BigInt or T.Minus or T.Template or T.TemplateHead
        or T.This or T.Typeof or T.Import or T.Void or T.Null or T.True or T.False or T.New or T.Lt;

    private bool IsFunctionType() => Peek(() =>
    {
        if (_token is T.RParen or T.Ellipsis)
        {
            return true;
        }

        if (_token is T.LBrace or T.LBracket)
        {
            (_position, var token) = (AfterBrackets(_start), _token);
            _end = _position;
            Next();
        }
        else if (_token is T.Name or T.This)
        {
            Next();
        }
        else
        {
            return false;
        }

        return _token is T.Colon or T.Comma or T.Question or T.Eq || _token == T.RParen && Peek(() => _token == T.Arrow);
    });

    /// <summary>Type parameters and parameters, without what comes after them.</summary>
    private void SkipSignature()
    {
        SkipTypeParameters();
        Expect(T.LParen);
        while (_token != T.RParen)
        {
            Eat(T.Ellipsis);
            if (_token is T.LBrace or T.LBracket)
            {
                _end = _position = AfterBrackets(_start);
            }

            Next();
            Eat(T.Question);
            if (Eat(T.Colon))
            {
                SkipType();
            }

            if (!Eat(T.Comma))
            {
                break;
            }
        }

        Expect(T.RParen);
    }

    private void SkipPrimaryType()
    {
        switch (_token)
        {
            case T.LParen:
                Next();
                SkipType();
                Expect(T.RParen);
                return;
            case T.LBracket:
                Next();
                while (_token != T.RBracket)
                {
                    Eat(T.Ellipsis);
                    // [name: A, other?: B]
                    if (IsAnyName && Peek(() => _token == T.Colon || _token == T.Question && Peek(() => _token == T.Colon)))
                    {
                        Next();
                        Eat(T.Question);
                        Expect(T.Colon);
                    }

                    SkipType();
                    Eat(T.Question);
                    if (!Eat(T.Comma))
                    {
                        break;
                    }
                }

                Expect(T.RBracket);
                return;
            case T.LBrace:
                SkipObjectType();
                return;
            case T.Minus:
                Next();
                Next();
                return;
            case T.String or T.Number or T.BigInt or T.Null or T.True or T.False or T.Void or T.Template:
                Next();
                return;
            case T.TemplateHead:
                while (_token == T.TemplateHead)
                {
                    Next();
                    SkipType();
                    if (_token != T.RBrace)
                    {
                        throw Unexpected();
                    }

                    _position = _end;
                    ScanTemplate();
                    _end = _position;
                }

                Next();
                return;
            case T.Typeof:
                Next();
                if (_token == T.Import)
                {
                    goto case T.Import;
                }

                goto name;
            case T.Import:
                Next();
                Expect(T.LParen);
                SkipType();
                if (Eat(T.Comma))
                {
                    SkipType();
                }

                Expect(T.RParen);
                if (_token != T.Dot)
                {
                    break;
                }

                Next();
                goto name;
            case T.Name or T.This:
            name:
                if (!IsAnyName && _token != T.Private)
                {
                    throw Unexpected();
                }

                Next();
                while (_token == T.Dot)
                {
                    Next();
                    Next();
                }

                break;
            default:
                throw Unexpected();
        }

        if (_token is T.Lt or T.Shl && !_afterNewline)
        {
            SkipTypeArguments();
        }
    }

    private void SkipObjectType()
    {
        Expect(T.LBrace);
        while (_token != T.RBrace)
        {
            if (_token is T.Semicolon or T.Comma)
            {
                Next();
                continue;
            }

            // +readonly and -readonly
            if (_token is T.Plus or T.Minus)
            {
                Next();
            }

            while (_token == T.Name && _value is "readonly" or "get" or "set" && Peek(() => _token is T.LBracket or T.String or T.Number or T.Private || IsAnyName))
            {
                Next();
            }

            if (_token is not (T.LParen or T.Lt or T.New) || _token == T.New && Peek(() => _token is T.Colon or T.Question))
            {
                if (Eat(T.LBracket))
                {
                    // [key: string], [K in keyof T as U], or a computed name
                    if (_token == T.Name && Peek(() => _token is T.Colon or T.In))
                    {
                        Next();
                        Next();
                        SkipType();
                        if (EatName("as"))
                        {
                            SkipType();
                        }
                    }
                    else
                    {
                        var state = Save();
                        ParseExpression();
                        Restore(Save() with { Erasures = state.Erasures, References = state.References, Scopes = state.Scopes, Jsx = state.Jsx });
                    }

                    Expect(T.RBracket);
                }
                else
                {
                    Next();
                }

                if (_token is T.Plus or T.Minus)
                {
                    Next();
                }

                Eat(T.Question);
            }
            else
            {
                Eat(T.New);
            }

            if (_token is T.LParen or T.Lt)
            {
                SkipSignature();
            }

            if (Eat(T.Colon))
            {
                SkipReturnType();
            }

            if (_token is not (T.Semicolon or T.Comma or T.RBrace) && !_afterNewline)
            {
                throw Unexpected();
            }
        }

        Next();
    }
}
