using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

internal sealed partial class Emitter
{
    /// <summary>Where a chain such as a?.b.c goes when a is missing.</summary>
    private Label? _missing;

    /// <summary>
    /// Something that can be read and then set, such as a.b in a.b += 1. What it takes to find it is only worked out once. In super.b, the target is this.
    /// </summary>
    private readonly record struct Place(Node Node, LocalBuilder? Target, LocalBuilder? Key);

    /// <summary>Runs an expression for what it does, and not for its value.</summary>
    private void EmitEffect(Node node)
    {
        switch (node.Kind)
        {
            case K.Paren:
                EmitEffect(node.A!);
                break;
            case K.Sequence:
                node.Items!.ForEach(EmitEffect);
                break;
            case K.Assign:
                EmitAssign(node, isNeeded: false);
                break;
            case K.Update:
                EmitUpdate(node, isNeeded: false);
                break;
            case K.Conditional:
                var (otherwise, end) = (_il.DefineLabel(), _il.DefineLabel());
                EmitCondition(node.A!, otherwise, false);
                EmitEffect(node.B!);
                _il.Emit(OpCodes.Br, end);
                _il.MarkLabel(otherwise);
                EmitEffect(node.C!);
                _il.MarkLabel(end);
                break;
            case K.Binary when node.Text is "&&" or "||":
                end = _il.DefineLabel();
                EmitCondition(node.A!, end, node.Text == "||");
                EmitEffect(node.B!);
                _il.MarkLabel(end);
                break;
            case K.Unary when node.Text == "void":
                EmitEffect(node.A!);
                break;
            case K.Call when IsMethod(node, "push"):
                EmitCall(node, () =>
                {
                    EmitAny(node.Items![0]);
                    Do(nameof(Runtime.CallPush));
                });
                break;
            default:
                Emit(node);
                _il.Emit(OpCodes.Pop);
                break;
        }
    }

    /// <summary>Jumps if the expression is true, or if it is false.</summary>
    private void EmitCondition(Node node, Label target, bool jumpsIf)
    {
        switch (node.Kind)
        {
            case K.Paren:
                EmitCondition(node.A!, target, jumpsIf);
                return;
            case K.Unary when node.Text == "!":
                EmitCondition(node.A!, target, !jumpsIf);
                return;
            case K.Binary when node.Text is "&&" or "||":
                if (node.Text == "||" == jumpsIf)
                {
                    EmitCondition(node.A!, target, jumpsIf);
                    EmitCondition(node.B!, target, jumpsIf);
                    return;
                }

                var end = _il.DefineLabel();
                EmitCondition(node.A!, end, !jumpsIf);
                EmitCondition(node.B!, target, jumpsIf);
                _il.MarkLabel(end);
                return;
            default:
                EmitAs(node, Kind.Bool);
                _il.Emit(jumpsIf ? OpCodes.Brtrue : OpCodes.Brfalse, target);
                return;
        }
    }

    /// <summary>Puts the value of an expression on the stack, and tells what kind it is.</summary>
    private Kind Emit(Node node)
    {
        SetPosition(node);
        switch (node.Kind)
        {
            case K.Paren or K.As:
                return Emit(node.A!);
            case K.Ident:
                return EmitIdent(node);
            case K.String:
                LoadText(node.Text!);
                return Kind.Text;
            case K.Number:
                _il.Emit(OpCodes.Ldc_R8, NumberOf(node.Text!));
                return Kind.Number;
            case K.BigInt:
                LoadText(_source[node.Start..(node.End - 1)].Replace("_", ""));
                Do(nameof(Runtime.BigInt));
                return Kind.Any;
            case K.Null:
                _il.Emit(OpCodes.Ldsfld, s_null);
                return Kind.Any;
            case K.True or K.False:
                LoadInt(node.Kind == K.True ? 1 : 0);
                return Kind.Bool;
            case K.This:
                EmitThis();
                return Kind.Any;
            case K.NewTarget:
                Load(_binder.VariableOf[node]);
                return Kind.Any;
            case K.Regex:
                var end = _source.LastIndexOf('/', node.End - 1);
                LoadRealm();
                LoadText(_source[(node.Start + 1)..end]);
                LoadText(_source[(end + 1)..node.End]);
                _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(RegexText)));
                Do(nameof(Runtime.Regex));
                return Kind.Any;
            case K.Template:
                return EmitTemplate(node);
            case K.Tagged:
                EmitCall(node);
                return Kind.Any;
            case K.Array:
                EmitArray(node.Items!);
                return Kind.Any;
            case K.Object:
                EmitObject(node);
                return Kind.Any;
            case K.Function:
                EmitClosure(_binder.FunctionOf[node], node.Is(F.Method) ? FunctionFlags.Method : FunctionFlags.CanConstruct);
                return Kind.Any;
            case K.Class:
                EmitClass(node);
                return Kind.Any;
            case K.Unary:
                return EmitUnary(node);
            case K.Update:
                return EmitUpdate(node, isNeeded: true);
            case K.Binary:
                return EmitBinary(node);
            case K.Assign:
                return EmitAssign(node, isNeeded: true);
            case K.Conditional:
                var kind = _binder.TypeOf(node);
                var (otherwise, done) = (_il.DefineLabel(), _il.DefineLabel());
                EmitCondition(node.A!, otherwise, false);
                EmitAs(node.B!, kind);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(otherwise);
                EmitAs(node.C!, kind);
                _il.MarkLabel(done);
                return kind;
            case K.Sequence:
                node.Items![..^1].ForEach(EmitEffect);
                return Emit(node.Items[^1]);
            case K.Call when IsValue(node) && Binder.IsPlainSum(node.Items![0]):
                EmitCharCode(node, Kind.Value);
                return Kind.Value;
            case K.Call when IsValue(node):
                EmitCall(node, () =>
                {
                    EmitAs(node.Items![0], Kind.Value);
                    Do(nameof(Runtime.CallCharCodeAt));
                });
                return Kind.Value;
            case K.Dot or K.Index or K.Call:
                return EmitChain(node);
            case K.Await or K.Yield when !_function.IsWaiting:
                throw new SyntaxException("This can only be in an async function or a generator.", _source, node.Start);
            case K.Await:
                EmitAny(node.A!);
                EmitAwait();
                return Kind.Any;
            case K.Yield:
                EmitYield(node);
                return Kind.Any;
            case K.ImportCall:
                EmitAny(node.A!);
                if (node.B is null)
                {
                    LoadUndefined();
                }
                else
                {
                    EmitAny(node.B);
                }

                Do(nameof(Runtime.Import));
                return Kind.Any;
            case K.New:
                EmitAny(node.A!);
                if (node.Items is { } items && items.Exists(i => i.Kind == K.Spread))
                {
                    EmitArray(items);
                    _il.Position = node.Start;
                    Do(nameof(Runtime.NewList));
                    return Kind.Any;
                }

                EmitArguments(node.Items ?? []);
                _il.Position = node.Start;
                Do(nameof(Runtime.New));
                return Kind.Any;
            default:
                throw new SyntaxException($"The engine doesn't support this yet: {node.Kind}.", _source, node.Start);
        }
    }

    /// <summary>Loads a variable, where a text in it can grow as long as the value isn't given to anyone.</summary>
    private Variable LoadUnshared(Node node)
    {
        var variable = _binder.VariableOf[node];
        Load(variable);
        if (_binder.Unsafe.Contains(node))
        {
            LoadText(node.Text!);
            Do(nameof(Runtime.CheckReady));
        }

        return variable;
    }

    private Kind EmitIdent(Node node)
    {
        if (FindOwner(node) is not { } owner)
        {
            return EmitVariable(node);
        }

        EmitIdent(node, owner);
        Give(owner);
        return Kind.Any;
    }

    /// <summary>Gives the value of a name from the object that has it, or from a variable if there is no such object.</summary>
    private void EmitIdent(Node node, LocalBuilder owner, bool isMissingOk = false)
    {
        var (isVariable, end) = (_il.DefineLabel(), _il.DefineLabel());
        Load(owner);
        _il.Emit(OpCodes.Brfalse, isVariable);
        Load(owner);
        LoadText(node.Text!);
        LoadStrict();
        Do(nameof(Runtime.GetName));
        _il.Emit(OpCodes.Br, end);
        _il.MarkLabel(isVariable);
        Convert(EmitVariable(node, isMissingOk), Kind.Any);
        _il.MarkLabel(end);
    }

    /// <param name="node">The name.</param>
    /// <param name="isMissingOk">Whether it is undefined when there is no such thing. Otherwise that is an error.</param>
    private Kind EmitVariable(Node node, bool isMissingOk = false)
    {
        if (_binder.VariableOf.ContainsKey(node))
        {
            var variable = LoadUnshared(node);
            if (variable.IsGrowing)
            {
                Do(nameof(Runtime.Shared));
            }

            return variable.Kind;
        }

        switch (node.Text)
        {
            case "undefined":
                LoadUndefined();
                return Kind.Any;
            case "NaN" or "Infinity":
                _il.Emit(OpCodes.Ldc_R8, node.Text == "NaN" ? double.NaN : double.PositiveInfinity);
                return Kind.Number;
        }

        LoadRealm();
        LoadText(node.Text!);
        if (isMissingOk)
        {
            Do(nameof(Runtime.GetGlobalOrNothing));
            return Kind.Any;
        }

        _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
        Do(nameof(Runtime.GetGlobal));
        return Kind.Any;
    }

    private Kind EmitTemplate(Node node)
    {
        EmitText(PartsOf(node));
        return _binder.TypeOf(node);
    }

    private void EmitArray(List<Node> items)
    {
        if (items.Count == 0)
        {
            LoadRealm();
            Do(nameof(Runtime.NewArray), typeof(Realm));
            return;
        }

        if (!items.Exists(i => i.Kind == K.Spread))
        {
            LoadRealm();
            LoadInt(items.Count);
            _il.Emit(OpCodes.Newarr, O);
            EmitItems(items, 0);
            Do(items.Exists(i => i.Kind == K.Hole) ? nameof(Runtime.NewArrayWithHoles) : nameof(Runtime.NewArray), typeof(Realm), typeof(object[]));
            return;
        }

        LoadRealm();
        Do(nameof(Runtime.NewArray), typeof(Realm));
        foreach (var item in items)
        {
            _il.Emit(OpCodes.Dup);
            if (item.Kind == K.Spread)
            {
                EmitAny(item.A!);
                Do(nameof(Runtime.AppendAll));
            }
            else if (item.Kind == K.Hole)
            {
                Do(nameof(Runtime.AppendHole));
            }
            else
            {
                EmitAny(item);
                Do(nameof(Runtime.Append));
            }
        }
    }

    // Fills the array on the stack.
    private void EmitItems(List<Node> items, int from)
    {
        for (var i = from; i < items.Count; i++)
        {
            _il.Emit(OpCodes.Dup);
            LoadInt(i - from);
            if (items[i].Kind == K.Hole)
            {
                _il.Emit(OpCodes.Ldsfld, s_hole);
            }
            else
            {
                EmitAny(items[i]);
            }

            _il.Emit(OpCodes.Stelem_Ref);
        }
    }

    private void EmitObject(Node node)
    {
        var items = node.Items!;
        if (items.Count == 0)
        {
            LoadRealm();
            Do(nameof(Runtime.NewObject), typeof(Realm));
            return;
        }

        LoadRealm();
        // Up to the first property that is special, all that is needed is the values.
        var simple = items.TakeWhile(IsSimple).ToList();
        var keys = simple.ConvertAll(i => KeyOf(i.A!));
        if (simple.Count > 0 && simple.Count <= 64 && keys.Distinct().Count() == keys.Count)
        {
            LoadInt(simple.Count);
            _il.Emit(OpCodes.Newarr, O);
            EmitItems(simple.ConvertAll(i => i.B!), 0);
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Shape)));
            LoadText(string.Join('\0', keys));
            Do(nameof(Runtime.NewObject), typeof(Realm), typeof(object[]), typeof(Shape).MakeByRefType(), S);
        }
        else
        {
            simple = [];
            Do(nameof(Runtime.NewObject), typeof(Realm));
        }

        for (var i = simple.Count; i < items.Count; i++)
        {
            var item = items[i];
            _il.Emit(OpCodes.Dup);
            if (item.Kind == K.Spread)
            {
                EmitAny(item.A!);
                LoadInt(items.Skip(i + 1).TakeWhile(next => next.Kind != K.Spread).Count());
                _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Copies)));
                Do(nameof(Runtime.Spread));
                continue;
            }

            if (!item.Is(F.Computed | F.Method | F.Get | F.Set | F.Shorthand) && KeyOf(item.A!) == "__proto__")
            {
                EmitAny(item.B!);
                Do(nameof(Runtime.SetPrototypeInLiteral));
                continue;
            }

            LocalBuilder? key = null;
            if (item.Is(F.Computed))
            {
                EmitAny(item.A!);
                Do(nameof(Runtime.ToKey));
                key = Take();
                _il.Emit(OpCodes.Dup);
                Store(key);
            }
            else
            {
                LoadText(KeyOf(item.A!));
            }

            if (item.Is(F.Method | F.Get | F.Set))
            {
                var kind = item.Is(F.Get) ? 1 : item.Is(F.Set) ? 2 : 0;
                EmitClosure(_binder.FunctionOf[item.B!], FunctionFlags.Method, key, kind);
                LoadInt(kind);
                LoadInt(1);
                Do(nameof(Runtime.DefineMethod));
            }
            else
            {
                if (key is null)
                {
                    EmitAny(item.B!);
                }
                else
                {
                    EmitNamed(item.B!, key);
                }

                Do(nameof(Runtime.DefineValue));
            }

            if (key is not null)
            {
                Give(key);
            }
        }

        bool IsSimple(Node item) => item.Kind == K.Property && !item.Is(F.Computed | F.Get | F.Set) && !(item.Is(F.Method) && _binder.FunctionOf[item.B!].UsesSuper)
            && KeyOf(item.A!) is var key && key != "__proto__" && !JsObject.IsIndex(key, out _) && !key.Contains('\0') && key.Length > 0;
    }

    // Operators

    private Kind EmitUnary(Node node)
    {
        switch (node.Text)
        {
            case "!":
                EmitAs(node.A!, Kind.Bool);
                LoadInt(0);
                _il.Emit(OpCodes.Ceq);
                return Kind.Bool;
            case "-" when node.A!.Kind == K.Number:
                _il.Emit(OpCodes.Ldc_R8, -NumberOf(node.A.Text!));
                return Kind.Number;
            case "-" or "~" when _binder.MayBeBigInt(node.A!):
                EmitAny(node.A!);
                Do(node.Text == "-" ? nameof(Runtime.Negate) : nameof(Runtime.Invert));
                return Kind.Any;
            case "-":
                EmitAs(node.A!, Kind.Number);
                _il.Emit(OpCodes.Neg);
                return Kind.Number;
            case "+":
                EmitAs(node.A!, Kind.Number);
                return Kind.Number;
            case "~":
                EmitAs(node.A!, Kind.Int);
                _il.Emit(OpCodes.Not);
                return Kind.Int;
            case "void":
                EmitEffect(node.A!);
                LoadUndefined();
                return Kind.Any;
            case "typeof":
                EmitTypeOfOperand(node.A!);
                Do(nameof(Runtime.TypeOf));
                return Kind.Text;
            default:
                var target = node.A!;
                while (target.Kind == K.Paren)
                {
                    target = target.A!;
                }

                if (target.Kind == K.Ident)
                {
                    if (FindOwner(target) is { } owner)
                    {
                        Load(owner);
                        LoadRealm();
                        LoadText(target.Text!);
                        LoadInt(_binder.VariableOf.ContainsKey(target) ? 1 : 0);
                        Do(nameof(Runtime.DeleteName));
                        Give(owner);
                    }
                    else if (_binder.VariableOf.ContainsKey(target))
                    {
                        LoadInt(0);
                    }
                    else
                    {
                        LoadRealm();
                        LoadText(target.Text!);
                        Do(nameof(Runtime.DeleteGlobal));
                    }

                    return Kind.Bool;
                }

                if (target.Kind is not (K.Dot or K.Index))
                {
                    EmitEffect(target);
                    LoadInt(1);
                    return Kind.Bool;
                }

                EmitDelete(target);
                return Kind.Bool;
        }
    }

    private void EmitDelete(Node target)
    {
        if (target.A!.Kind == K.Super)
        {
            EmitThis();
            _il.Emit(OpCodes.Pop);
            if (target.B is not null)
            {
                EmitEffect(target.B);
            }

            Do(nameof(Runtime.DeleteSuper));
            return;
        }

        // delete a?.b does nothing when a is missing.
        var (outer, isOptional) = (_missing, HasOptional(target));
        var (missing, end) = (_il.DefineLabel(), _il.DefineLabel());
        _missing = isOptional ? missing : null;
        EmitBefore(target.A);
        CheckMissing(target);
        _missing = null;
        if (target.Kind == K.Dot)
        {
            LoadText(target.Text!);
        }
        else
        {
            EmitAny(target.B!);
        }

        LoadStrict();
        Do(nameof(Runtime.Delete));
        _missing = outer;
        if (isOptional)
        {
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(missing);
            _il.Emit(OpCodes.Pop);
            LoadInt(1);
            _il.MarkLabel(end);
        }
    }

    // A name that doesn't exist is no error here.
    private void EmitTypeOfOperand(Node node)
    {
        node = Binder.Unwrap(node);
        if (node.Kind != K.Ident)
        {
            EmitAny(node);
        }
        else if (FindOwner(node) is { } owner)
        {
            EmitIdent(node, owner, isMissingOk: true);
            Give(owner);
        }
        else
        {
            Convert(EmitVariable(node, isMissingOk: true), Kind.Any);
        }
    }

    private Kind EmitBinary(Node node)
    {
        var (a, b) = (node.A!, node.B!);
        switch (node.Text)
        {
            case "&&" or "||":
                var kind = _binder.TypeOf(node);
                var end = _il.DefineLabel();
                EmitAs(a, kind);
                _il.Emit(OpCodes.Dup);
                Convert(kind, Kind.Bool);
                _il.Emit(node.Text == "&&" ? OpCodes.Brfalse : OpCodes.Brtrue, end);
                _il.Emit(OpCodes.Pop);
                EmitAs(b, kind);
                _il.MarkLabel(end);
                return kind;
            case "??":
                var done = _il.DefineLabel();
                EmitAny(a);
                _il.Emit(OpCodes.Dup);
                Do(nameof(Runtime.IsNullish));
                _il.Emit(OpCodes.Brfalse, done);
                _il.Emit(OpCodes.Pop);
                EmitAny(b);
                _il.MarkLabel(done);
                return Kind.Any;
            case "===" or "!==":
                EmitEquals(() => Emit(a), b, a);
                Negate(node.Text == "!==");
                return Kind.Bool;
            case "==" or "!=":
                if (IsNothing(a) || IsNothing(b))
                {
                    EmitAny(IsNothing(a) ? b : a);
                    Do(nameof(Runtime.IsNullish));
                }
                else if (_binder.TypeOf(a) is not Kind.Any && _binder.TypeOf(a) == _binder.TypeOf(b))
                {
                    EmitEquals(() => Emit(a), b, a);
                }
                else
                {
                    EmitAny(a);
                    EmitAny(b);
                    Do(nameof(Runtime.LooseEquals));
                }

                Negate(node.Text == "!=");
                return Kind.Bool;
            case "in":
                if (a.Kind == K.PrivateName)
                {
                    Load(_binder.VariableOf[a]);
                    EmitAny(b);
                    Do(nameof(Runtime.HasPrivate));
                    return Kind.Bool;
                }

                EmitAny(a);
                EmitAny(b);
                Do(nameof(Runtime.In));
                return Kind.Bool;
            case "instanceof":
                EmitAny(a);
                EmitAny(b);
                Do(nameof(Runtime.InstanceOf));
                return Kind.Bool;
            case "+" when IsText(node) && PartsOf(node) is var parts && (parts.Count != 1 || parts[0].Node != node):
                EmitText(parts);
                return Kind.Any;
            default:
                return EmitOperator(node.Text!, kind => EmitAs(a, kind), _binder.TypeOf(a), b, a);
        }
    }

    private void Negate(bool isNeeded)
    {
        if (isNeeded)
        {
            LoadInt(0);
            _il.Emit(OpCodes.Ceq);
        }
    }

    private bool IsNothing(Node node) => node.Kind == K.Null || node.Kind == K.Unary && node.Text == "void" && node.A!.Kind == K.Number
        || node.Kind == K.Ident && node.Text == "undefined" && !_binder.VariableOf.ContainsKey(node) && !_binder.NamesOf.ContainsKey(node);

    private bool IsKnown(Node node) => node.Kind is K.String or K.Null or K.True or K.False || IsNothing(node);

    /// <summary>Whether something is the same as an expression.</summary>
    private void EmitEquals(Func<Kind> emitLeft, Node right, Node? left = null)
    {
        while (right.Kind == K.Paren)
        {
            right = right.A!;
        }

        // typeof a === 'b'
        if (left is { Kind: K.Unary, Text: "typeof" } && right.Kind == K.String)
        {
            EmitTypeOfOperand(left.A!);
            LoadText(right.Text!);
            Do(nameof(Runtime.TypeIs));
            return;
        }

        // It is easier when what is known comes last.
        if (left is not null && IsKnown(left) && !IsKnown(right))
        {
            EmitEquals(() => Emit(right), left, right);
            return;
        }

        if (right.Kind is K.Null or K.True or K.False || IsNothing(right))
        {
            Convert(emitLeft(), Kind.Any);
            switch (right.Kind)
            {
                case K.Null: _il.Emit(OpCodes.Ldsfld, s_null); break;
                case K.True: _il.Emit(OpCodes.Ldsfld, typeof(Runtime).GetField(nameof(Runtime.True))!); break;
                case K.False: _il.Emit(OpCodes.Ldsfld, typeof(Runtime).GetField(nameof(Runtime.False))!); break;
                default: LoadUndefined(); break;
            }

            _il.Emit(OpCodes.Ceq);
            return;
        }

        var kind = emitLeft();
        var other = _binder.TypeOf(right);
        if (other != Kind.Text && (kind == Kind.Value || GivesValue(right)))
        {
            Convert(kind, Kind.Value);
            EmitAs(right, Kind.Value);
            Do(nameof(Runtime.StrictEquals), V, V);
            return;
        }

        if (Binder.IsNumeric(kind) && Binder.IsNumeric(other))
        {
            var both = kind is Kind.Int or Kind.Long && _binder.RangeOf(right) is not null ? Kind.Long : Kind.Number;
            Convert(kind, both);
            EmitAs(right, both);
            _il.Emit(OpCodes.Ceq);
        }
        else if (kind == Kind.Bool && other == Kind.Bool)
        {
            EmitAs(right, Kind.Bool);
            _il.Emit(OpCodes.Ceq);
        }
        else
        {
            Convert(kind, Kind.Any);
            other = other == Kind.Text ? Kind.Text : Binder.IsNumeric(other) ? Kind.Number : Kind.Any;
            EmitAs(right, other);
            Do(nameof(Runtime.StrictEquals), O, other switch { Kind.Text => S, Kind.Number => D, _ => O });
        }
    }

    /// <summary>An operator that works out something from two values.</summary>
    private Kind EmitOperator(string name, Action<Kind> emitLeft, Kind left, Node b, Node? a = null)
    {
        var right = _binder.TypeOf(b);
        var areNumbers = Binder.IsNumeric(left) && Binder.IsNumeric(right);
        var isValue = left == Kind.Value || a is not null && IsValue(a);
        if (_binder.UsesBigInt && left is Kind.Any or Kind.Value && right == Kind.Any && OperatorOf(name) is { } inBoth)
        {
            var open = isValue || IsValue(b) ? Kind.Value : Kind.Any;
            emitLeft(open);
            EmitAs(b, open);
            LoadInt((int)inBoth);
            Do(nameof(Runtime.Calculate), TypeFor(open), TypeFor(open), typeof(Operator));
            return open;
        }

        switch (name)
        {
            case "+":
                if (areNumbers)
                {
                    emitLeft(Kind.Number);
                    EmitAs(b, Kind.Number);
                    _il.Emit(OpCodes.Add);
                    return Kind.Number;
                }

                if (left == Kind.Text)
                {
                    emitLeft(Kind.Text);
                    EmitAny(b);
                    Do(nameof(Runtime.Add), S, O);
                    return Kind.Any;
                }

                if (right != Kind.Text && (isValue || IsValue(b)))
                {
                    emitLeft(Kind.Value);
                    EmitAs(b, Kind.Value);
                    Do(nameof(Runtime.Add), V, V);
                    return Kind.Value;
                }

                if (Binder.IsNumeric(left))
                {
                    emitLeft(Kind.Number);
                    EmitAs(b, right == Kind.Text ? Kind.Text : Kind.Any);
                    Do(nameof(Runtime.Add), D, right == Kind.Text ? S : O);
                    return Kind.Any;
                }

                emitLeft(Kind.Any);
                right = right == Kind.Text ? Kind.Text : Binder.IsNumeric(right) ? Kind.Number : Kind.Any;
                EmitAs(b, right);
                Do(nameof(Runtime.Add), O, right switch { Kind.Text => S, Kind.Number => D, _ => O });
                return Kind.Any;
            case "-" or "*" or "/" or "%" or "**":
                EmitBoth(emitLeft, left, isValue || a is not null && GivesValue(a), b, Kind.Number);
                switch (name)
                {
                    case "-": _il.Emit(OpCodes.Sub); break;
                    case "*": _il.Emit(OpCodes.Mul); break;
                    case "/": _il.Emit(OpCodes.Div); break;
                    case "%": _il.Emit(OpCodes.Rem); break;
                    default: Do(nameof(Runtime.Power)); break;
                }

                return Kind.Number;
            case ">>>" when _binder.UsesBigInt && left is Kind.Any or Kind.Value && right == Kind.Any:
                emitLeft(Kind.Any);
                EmitAny(b);
                Do(nameof(Runtime.ShiftUnsigned));
                return Kind.Number;
            case "|" or "&" or "^" or "<<" or ">>" or ">>>":
                EmitBoth(emitLeft, left, isValue || a is not null && GivesValue(a), b, Kind.Int);
                if (name is "<<" or ">>" or ">>>")
                {
                    LoadInt(31);
                    _il.Emit(OpCodes.And);
                }

                _il.Emit(name switch
                {
                    "|" => OpCodes.Or, "&" => OpCodes.And, "^" => OpCodes.Xor, "<<" => OpCodes.Shl, ">>" => OpCodes.Shr, _ => OpCodes.Shr_Un,
                });
                if (name == ">>>")
                {
                    _il.Emit(OpCodes.Conv_R_Un);
                    _il.Emit(OpCodes.Conv_R8);
                    return Kind.Number;
                }

                return Kind.Int;
            case "<" or ">" or "<=" or ">=":
                // The other way is for texts, and nothing is a text when it is compared with a number.
                if (areNumbers && a is not null && _binder.RangeOf(a) is not null && _binder.RangeOf(b) is not null)
                {
                    EmitAs(a, Kind.Long);
                    EmitAs(b, Kind.Long);
                    _il.Emit(name is "<" or ">=" ? OpCodes.Clt : OpCodes.Cgt);
                    Negate(name is "<=" or ">=");
                    return Kind.Bool;
                }

                if (areNumbers || Binder.IsNumeric(left) && IsLength(b) || Binder.IsNumeric(right) && a is not null && IsLength(a))
                {
                    emitLeft(Kind.Number);
                    EmitAs(b, Kind.Number);
                    // With something that isn't a number, all of them are false.
                    _il.Emit(name switch { "<" => OpCodes.Clt, ">" => OpCodes.Cgt, "<=" => OpCodes.Cgt_Un, _ => OpCodes.Clt_Un });
                    Negate(name is "<=" or ">=");
                    return Kind.Bool;
                }

                var method = name switch { "<" => nameof(Runtime.Less), ">" => nameof(Runtime.Greater), "<=" => nameof(Runtime.LessOrEqual), _ => nameof(Runtime.GreaterOrEqual) };
                if (isValue || a is not null && GivesValue(a) || GivesValue(b))
                {
                    emitLeft(Kind.Value);
                    EmitAs(b, Kind.Value);
                    Do(method, V, V);
                    return Kind.Bool;
                }

                var (first, second) = (Binder.IsNumeric(left) ? Kind.Number : Kind.Any, Binder.IsNumeric(right) ? Kind.Number : Kind.Any);
                emitLeft(first);
                EmitAs(b, second);
                Do(method, TypeFor(first), TypeFor(second));
                return Kind.Bool;
            default:
                throw new SyntaxException($"The engine doesn't support {name} yet.", _source, b.Start);
        }
    }

    /// <summary>What an operator is called when it may be given a BigInt. For + there is another way, because it also joins texts.</summary>
    private static Operator? OperatorOf(string name) => name switch
    {
        "-" => Operator.Subtract, "*" => Operator.Multiply, "/" => Operator.Divide, "%" => Operator.Remainder, "**" => Operator.Power,
        "|" => Operator.Or, "&" => Operator.And, "^" => Operator.Xor, "<<" => Operator.ShiftLeft, ">>" => Operator.ShiftRight, _ => null,
    };

    /// <summary>Puts two values on the stack as numbers. Both are found before any of them is converted, since that can run code in an object.</summary>
    private void EmitBoth(Action<Kind> emitLeft, Kind left, bool isValue, Node b, Kind kind)
    {
        if (left is not (Kind.Any or Kind.Value) || b.Kind is K.Number or K.String || b.Kind == K.Ident && _binder.VariableOf.TryGetValue(b, out var variable) && !variable.IsShared && !variable.NeedsCheck)
        {
            emitLeft(kind);
            EmitAs(b, kind);
            return;
        }

        var open = isValue ? Kind.Value : Kind.Any;
        emitLeft(open);
        var right = GivesValue(b) ? Kind.Value : _binder.TypeOf(b);
        EmitAs(b, right);
        var kept = Take(TypeFor(right));
        Store(kept);
        Convert(open, kind);
        Load(kept);
        Convert(right, kind);
        Give(kept);
    }

    // Assignments

    private void EmitAssignment(Node target, Node value, bool isNeeded)
    {
        var kind = KindOf(target);
        var kept = isNeeded ? Take(TypeFor(kind)) : null;
        StoreName(target, () =>
        {
            EmitAs(value, kind);
            if (kept is not null)
            {
                _il.Emit(OpCodes.Dup);
                Store(kept);
            }
        });
        if (kept is not null)
        {
            Load(kept);
            Give(kept);
        }
    }

    private Kind EmitAssign(Node node, bool isNeeded)
    {
        var (target, value) = (node.A!, node.B!);
        while (target.Kind is K.Paren or K.As)
        {
            target = target.A!;
        }

        if (node.Text != "=")
        {
            return EmitCompound(node.Text![..^1], target, value, isNeeded);
        }

        LocalBuilder? kept = null;
        switch (target.Kind)
        {
            case K.Ident:
                EmitAssignment(target, value, isNeeded);
                return KindOf(target);
            case K.Dot when target.A!.Kind != K.Super && !target.Text!.StartsWith('#'):
                EmitAny(target.A);
                EmitValue();
                EmitSet(target.Text);
                break;
            case K.Index when target.A!.Kind != K.Super:
                EmitAny(target.A);
                var key = KindOfKey(target.B!);
                EmitAs(target.B!, key);
                EmitValue();
                LoadStrict();
                Do(nameof(Runtime.SetIndex), O, TypeFor(key), O, B);
                break;
            case K.Object or K.Array or K.ObjectPattern or K.ArrayPattern:
                var whole = Take();
                EmitAny(value);
                Store(whole);
                EmitPattern(target, whole);
                if (isNeeded)
                {
                    Load(whole);
                }

                Give(whole);
                return Kind.Any;
            default:
                var place = Prepare(target, isRead: false);
                StorePlace(place, EmitValue);
                Give(place);
                break;
        }

        if (kept is not null)
        {
            Load(kept);
            Give(kept);
        }

        return Kind.Any;

        void EmitValue()
        {
            EmitAny(value);
            if (isNeeded)
            {
                kept = Take();
                _il.Emit(OpCodes.Dup);
                Store(kept);
            }
        }
    }

    private Kind EmitCompound(string name, Node target, Node value, bool isNeeded)
    {
        var place = Prepare(target);
        var kind = target.Kind == K.Ident ? KindOf(target) : Kind.Any;
        var result = Take(TypeFor(kind));
        if (name is "&&" or "||" or "??")
        {
            var end = _il.DefineLabel();
            Convert(LoadPlace(place), kind);
            _il.Emit(OpCodes.Dup);
            Store(result);
            if (name == "??")
            {
                Convert(kind, Kind.Any);
                Do(nameof(Runtime.IsNullish));
                _il.Emit(OpCodes.Brfalse, end);
            }
            else
            {
                Convert(kind, Kind.Bool);
                _il.Emit(name == "&&" ? OpCodes.Brfalse : OpCodes.Brtrue, end);
            }

            EmitAs(value, kind);
            Store(result);
            StorePlace(place, () => Load(result));
            _il.MarkLabel(end);
        }
        else
        {
            if (kind == Kind.Long && name is "+" or "-" or "*")
            {
                LoadPlace(place);
                EmitAs(value, Kind.Long);
                _il.Emit(name switch { "+" => OpCodes.Add, "-" => OpCodes.Sub, _ => OpCodes.Mul });
            }
            else if (name == "+" && kind == Kind.Any && (IsText(value) || IsGrowing(target)))
            {
                EmitAdded(place, value);
            }
            else
            {
                Convert(EmitOperator(name, to => Convert(LoadPlace(place), to), kind, value), kind);
            }

            Store(result);
            StorePlace(place, () => Load(result));
            if (isNeeded && IsGrowing(target))
            {
                Load(result);
                Do(nameof(Runtime.Shared));
                _il.Emit(OpCodes.Pop);
            }
        }

        Give(place);
        if (isNeeded)
        {
            Load(result);
        }

        Give(result);
        return kind;
    }

    private bool IsGrowing(Node target) => target.Kind == K.Ident && _binder.VariableOf.TryGetValue(target, out var variable) && variable.IsGrowing && !_binder.Constants.Contains(target) && !_binder.NamesOf.ContainsKey(target);

    // a += b when b is a text, or when a often is.
    private void EmitAdded(Place place, Node value)
    {
        const int Most = 4;
        var isGrowing = IsGrowing(place.Node);
        if (isGrowing)
        {
            // What is added is worked out first, and more can be added to the variable there. That is why its length is kept.
            LoadUnshared(place.Node);
            _il.Emit(OpCodes.Dup);
            Do(nameof(Runtime.LengthBefore));
        }
        else
        {
            LoadPlace(place);
        }

        if (!IsText(value))
        {
            EmitAny(value);
            Do(nameof(Runtime.Grow));
            return;
        }

        var parts = PartsOf(value);
        if (parts.Count == 0)
        {
            parts.Add(("", null, false));
        }

        var count = EmitParts(parts, Most);
        Do(isGrowing ? nameof(Runtime.GrowBy) : nameof(Runtime.AddTexts), [O, .. isGrowing ? [I] : Type.EmptyTypes, .. Enumerable.Repeat(O, count)]);
    }

    private Kind EmitUpdate(Node node, bool isNeeded)
    {
        var target = node.A!;
        while (target.Kind is K.Paren or K.As)
        {
            target = target.A!;
        }

        var isBefore = node.Start < node.A!.Start;
        var place = Prepare(target);
        if (_binder.MayBeBigInt(target))
        {
            var kind = target.Kind == K.Ident ? KindOf(target) : Kind.Any;
            var changed = Take(TypeFor(kind));
            Convert(LoadPlace(place), kind);
            Do(nameof(Runtime.ToNumeric), TypeFor(kind));
            if (isNeeded && !isBefore)
            {
                _il.Emit(OpCodes.Dup);
            }

            LoadInt(node.Text == "++" ? 1 : -1);
            Do(nameof(Runtime.Step), TypeFor(kind), I);
            if (isNeeded && isBefore)
            {
                _il.Emit(OpCodes.Dup);
            }

            Store(changed);
            StorePlace(place, () => Load(changed));
            Give(place);
            Give(changed);
            return kind;
        }

        var counted = target.Kind == K.Ident && KindOf(target) == Kind.Long ? Kind.Long : Kind.Number;
        var number = Take(TypeFor(counted));
        Convert(LoadPlace(place), counted);
        if (isNeeded && !isBefore)
        {
            _il.Emit(OpCodes.Dup);
        }

        if (counted == Kind.Long)
        {
            _il.Emit(OpCodes.Ldc_I8, 1L);
        }
        else
        {
            _il.Emit(OpCodes.Ldc_R8, 1.0);
        }

        _il.Emit(node.Text == "++" ? OpCodes.Add : OpCodes.Sub);
        if (isNeeded && isBefore)
        {
            _il.Emit(OpCodes.Dup);
        }

        Store(number);
        StorePlace(place, () =>
        {
            Load(number);
            Convert(counted, target.Kind == K.Ident ? KindOf(target) : Kind.Any);
        });
        Give(place);
        Give(number);
        return counted;
    }

    /// <summary>Finds what a place takes, but doesn't read it yet.</summary>
    /// <param name="node">What is on the left of the operator.</param>
    /// <param name="isRead">Whether it is read before it is set. Then the key is only converted once.</param>
    private Place Prepare(Node node, bool isRead = true)
    {
        switch (node.Kind)
        {
            case K.Paren or K.As:
                return Prepare(node.A!, isRead);
            case K.Ident:
                return new(node, FindOwner(node), null);
            case K.Dot or K.Index:
                var target = Take();
                if (node.A!.Kind == K.Super)
                {
                    EmitThis();
                }
                else
                {
                    EmitAny(node.A);
                }

                Store(target);
                if (node.Kind == K.Dot)
                {
                    return new(node, target, null);
                }

                var key = Take();
                EmitAny(node.B!);
                if (isRead)
                {
                    Load(target);
                    Do(nameof(Runtime.KeepKey));
                }

                Store(key);
                return new(node, target, key);
            case K.Call:
                EmitEffect(node);
                Do(nameof(Runtime.ThrowNotPlace));
                // Nothing after this runs, but it has to be something.
                return new(new(K.Dot, node.Start) { A = node, Text = "" }, Take(), null);
            default:
                throw new SyntaxException("This can't be changed.", _source, node.Start);
        }
    }

    private void Give(Place place)
    {
        if (place.Target is not null)
        {
            Give(place.Target);
        }

        if (place.Key is not null)
        {
            Give(place.Key);
        }
    }

    private Kind LoadPlace(Place place)
    {
        var node = place.Node;
        if (node.Kind == K.Ident)
        {
            if (place.Target is null)
            {
                return EmitVariable(node);
            }

            EmitIdent(node, place.Target);
            return Kind.Any;
        }

        Load(place.Target!);
        if (node.A!.Kind == K.Super)
        {
            LoadHome(node);
            LoadSuperKey(node, place.Key);
            Do(nameof(Runtime.GetSuper));
        }
        else if (place.Key is not null)
        {
            Load(place.Key);
            Do(nameof(Runtime.GetIndex), O, O);
        }
        else if (node.Text!.StartsWith('#'))
        {
            Load(_binder.VariableOf[node]);
            Do(nameof(Runtime.GetPrivate));
        }
        else
        {
            EmitGet(node.Text);
        }

        return Kind.Any;
    }

    /// <summary>Sets it to an object, or to a number if it is a variable for numbers.</summary>
    private void StorePlace(Place place, Action emitValue)
    {
        var node = place.Node;
        if (node.Kind == K.Ident)
        {
            StoreName(node, place.Target, emitValue);
            return;
        }

        Load(place.Target!);
        if (node.A!.Kind == K.Super)
        {
            // super.a = b sets it on this.
            LoadHome(node);
            LoadSuperKey(node, place.Key);
            emitValue();
            LoadStrict();
            Do(nameof(Runtime.SetSuper));
        }
        else if (place.Key is not null)
        {
            Load(place.Key);
            emitValue();
            LoadStrict();
            Do(nameof(Runtime.SetIndex), O, O, O, B);
        }
        else if (node.Text!.StartsWith('#'))
        {
            Load(_binder.VariableOf[node]);
            emitValue();
            Do(nameof(Runtime.SetPrivate));
        }
        else
        {
            emitValue();
            EmitSet(node.Text);
        }
    }

    // Properties and calls

    /// <summary>Puts the object that the method belongs to on the stack. Its prototype is super.</summary>
    private void LoadHome(Node node)
    {
        if (_binder.VariableOf.TryGetValue(node.A!, out var home))
        {
            Load(home);
        }
        else
        {
            LoadSelf();
            _il.Emit(OpCodes.Call, s_home);
        }
    }

    private void LoadSuperKey(Node node, LocalBuilder? key)
    {
        if (key is not null)
        {
            Load(key);
        }
        else if (node.Kind == K.Dot)
        {
            LoadText(node.Text!);
        }
        else
        {
            EmitAny(node.B!);
        }
    }

    private void EmitSuperGet(Node node)
    {
        EmitThis();
        LoadHome(node);
        LoadSuperKey(node, null);
        Do(nameof(Runtime.GetSuper));
    }

    private void EmitThis()
    {
        var owner = _function.Owner;
        if (owner == _function && !owner.IsDerived)
        {
            _il.Emit(OpCodes.Ldarg_1);
            return;
        }

        Load(owner.Block.Variables["this"]);
        if (owner.IsDerived)
        {
            Do(nameof(Runtime.CheckThis));
        }
    }

    /// <summary>Whether it is a.length, which nearly always is a number.</summary>
    private static bool IsLength(Node node) => Binder.Unwrap(node) is { Kind: K.Dot, Text: "length", A.Kind: not K.Super } length && !HasOptional(length);

    private static bool HasOptional(Node node)
    {
        for (var at = node; at.Kind is K.Dot or K.Index or K.Call or K.Tagged; at = at.A!)
        {
            if (at.Is(F.Optional))
            {
                return true;
            }
        }

        return false;
    }

    private Kind EmitChain(Node node)
    {
        if (!HasOptional(node))
        {
            EmitLink(node);
            return Kind.Any;
        }

        var outer = _missing;
        var (missing, end) = (_il.DefineLabel(), _il.DefineLabel());
        _missing = missing;
        EmitLink(node);
        _missing = outer;
        _il.Emit(OpCodes.Br, end);
        _il.MarkLabel(missing);
        _il.Emit(OpCodes.Pop);
        LoadUndefined();
        _il.MarkLabel(end);
        return Kind.Any;
    }

    // The part of a chain before the last one. What is in other expressions has its own chains.
    private void EmitBefore(Node node)
    {
        if (node.Kind is K.Dot or K.Index or K.Call && HasOptional(node))
        {
            EmitLink(node);
        }
        else
        {
            EmitAny(node);
        }
    }

    private void CheckMissing(Node node)
    {
        if (node.Is(F.Optional))
        {
            _il.Emit(OpCodes.Dup);
            Do(nameof(Runtime.IsNullish));
            _il.Emit(OpCodes.Brtrue, _missing!.Value);
        }
    }

    private void EmitLink(Node node)
    {
        if (node.Kind == K.Call)
        {
            EmitCall(node);
            return;
        }

        if (node.A!.Kind == K.Super)
        {
            EmitSuperGet(node);
            return;
        }

        if (node is { Kind: K.Dot, Text: "length" } && IsGrowing(node.A))
        {
            LoadUnshared(node.A);
        }
        else
        {
            EmitBefore(node.A);
        }

        CheckMissing(node);
        EmitMember(node);
    }

    // Where a function begins is a place in the function, and not in the one that makes it.
    private void SetPosition(Node node) => _il.Position = node.Kind is K.Function or K.Class ? _il.Position : node.Start;

    /// <summary>Where errors say that something is. For a property that is its name, and not what has it.</summary>
    private static int PositionOf(Node node) => node.Kind switch { K.Dot => node.End - node.Text!.Length, K.Index => node.B!.Start, _ => node.Start };

    /// <summary>For a call it is the name of what is called, or where the arguments begin if that has no name.</summary>
    private static int PositionOfCall(Node node) => node.A!.Kind is K.Dot or K.Ident ? PositionOf(node.A) : node.A.End;

    // Loads what has the length that is wanted.
    private void EmitWithLength(Node node)
    {
        var target = Binder.Unwrap(Binder.Unwrap(node).A!);
        if (IsGrowing(target))
        {
            LoadUnshared(target);
            return;
        }

        EmitAny(target);
    }

    // Reads the property of what is on the stack.
    private void EmitMember(Node node)
    {
        _il.Position = PositionOf(node);
        if (node is { Kind: K.Dot, Text: "length" })
        {
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
            Do(nameof(Runtime.GetLength));
        }
        else if (node.Kind == K.Index)
        {
            // What is in the brackets isn't a part of the chain.
            var outer = _missing;
            _missing = null;
            var key = KindOfKey(node.B!);
            EmitAs(node.B!, key);
            _il.Position = PositionOf(node);
            _missing = outer;
            Do(nameof(Runtime.GetIndex), O, TypeFor(key));
        }
        else if (node.Text!.StartsWith('#'))
        {
            Load(_binder.VariableOf[node]);
            Do(nameof(Runtime.GetPrivate));
        }
        else
        {
            EmitGet(node.Text);
        }
    }

    private Kind KindOfKey(Node key) => _binder.RangeOf(key) is not null ? Kind.Long : Binder.IsNumeric(_binder.TypeOf(key)) ? Kind.Number : IsValue(key) ? Kind.Value : Kind.Any;

    /// <summary>Whether it calls a method with this name and gives it one argument.</summary>
    private static bool IsMethod(Node node, string name) =>
        node is { Kind: K.Call, Items: [{ Kind: not K.Spread }], A: { Kind: K.Dot, A.Kind: not K.Super } method } && method.Text == name && !HasOptional(node);

    private static bool IsCharCodeAt(Node node) => IsMethod(node, "charCodeAt");

    /// <summary>
    /// a.charCodeAt(b) where the number is needed without an object. If a is a text and the method is the one that it always is, it isn't even looked up.
    /// What b is can't change that, so it is the same as looking first.
    /// </summary>
    private void EmitCharCode(Node node, Kind kind)
    {
        var (method, index) = (node.A!, node.Items![0]);
        var (target, text) = (Take(), Take(S));
        var (otherwise, end) = (_il.DefineLabel(), _il.DefineLabel());
        EmitAny(method.A!);
        _il.Emit(OpCodes.Dup);
        Store(target);
        LoadSelf();
        Do(nameof(Runtime.TextWithCodes));
        _il.Emit(OpCodes.Dup);
        Store(text);
        _il.Emit(OpCodes.Brfalse, otherwise);
        Load(text);
        var place = _binder.RangeOf(index) is not null ? Kind.Long : Kind.Number;
        EmitAs(index, place);
        Do(kind == Kind.Int ? nameof(Runtime.CodeAt) : nameof(Runtime.CodeOrNaN), S, TypeFor(place));
        Convert(kind == Kind.Int ? Kind.Int : Kind.Number, kind);
        _il.Emit(OpCodes.Br, end);

        _il.MarkLabel(otherwise);
        Load(target);
        _il.Position = PositionOf(method);
        EmitGetMethod(method.Text!);
        Load(target);
        EmitAs(index, Kind.Value);
        _il.Position = PositionOfCall(node);
        Do(nameof(Runtime.CallCharCodeAt));
        Convert(Kind.Value, kind);
        _il.MarkLabel(end);
        Give(target);
        Give(text);
    }

    /// <summary>Gets a method of what is on the stack.</summary>
    private void EmitGetMethod(string name)
    {
        LoadText(name);
        _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
        LoadSelf();
        Do(nameof(Runtime.GetMethod), O, S, typeof(Runtime.Site).MakeByRefType(), typeof(JsFunction));
    }

    /// <summary>Calls something. With emitCall, that takes care of the arguments and the call, when the function and what it is called on are on the stack.</summary>
    private void EmitCall(Node node, Action? emitCall = null)
    {
        var callee = node.A!;
        if (callee.Kind == K.Super)
        {
            EmitSuperCall(node);
            return;
        }

        if (_binder.DirectCalls.TryGetValue(node, out var function))
        {
            EmitAny(callee);
            LoadUndefined();
            EmitDirectArguments(node.Items!, function);
            _il.Position = PositionOfCall(node);
            _il.EmitCall(function.Direct!, function.Node.Items!.Count + 2);
            return;
        }

        var inner = Binder.Unwrap(callee);
        if (inner.Kind is K.Dot or K.Index)
        {
            var self = Take();
            if (inner.A!.Kind == K.Super)
            {
                EmitThis();
                Store(self);
                EmitSuperGet(inner);
            }
            else if (inner != callee && HasOptional(inner))
            {
                // (a?.b)() is a chain of its own, but b is still called on a.
                var (around, missing, end) = (_missing, _il.DefineLabel(), _il.DefineLabel());
                LoadUndefined();
                Store(self);
                _missing = missing;
                EmitMethod();
                _missing = around;
                _il.Emit(OpCodes.Br, end);
                _il.MarkLabel(missing);
                _il.Emit(OpCodes.Pop);
                LoadUndefined();
                _il.MarkLabel(end);
            }
            else
            {
                EmitMethod();
            }

            void EmitMethod()
            {
                EmitBefore(inner.A);
                CheckMissing(inner);
                _il.Emit(OpCodes.Dup);
                Store(self);
                if (inner.Kind == K.Dot && !inner.Text!.StartsWith('#') && inner.Text != "length")
                {
                    _il.Position = PositionOf(inner);
                    EmitGetMethod(inner.Text);
                    return;
                }

                EmitMember(inner);
            }

            CheckMissing(node);
            Load(self);
            Give(self);
        }
        else if (inner.Kind == K.Ident && FindOwner(inner) is { } owner)
        {
            // What is found in with is called as a method of that object.
            EmitIdent(inner, owner);
            CheckMissing(node);
            Load(owner);
            Do(nameof(Runtime.ThisOf));
            Give(owner);
        }
        else
        {
            EmitBefore(callee);
            CheckMissing(node);
            LoadUndefined();
        }

        var outer = _missing;
        _missing = null;
        if (emitCall is not null)
        {
            emitCall();
        }
        else if (node.Kind == K.Tagged)
        {
            EmitTagged(node);
        }
        else if (node.Items!.Exists(i => i.Kind == K.Spread))
        {
            EmitArray(node.Items);
            _il.Position = PositionOfCall(node);
            if (_binder.Evals.ContainsKey(node))
            {
                LoadSurroundings();
                Do(nameof(Runtime.EvalList));
            }
            else
            {
                Do(nameof(Runtime.CallList));
            }
        }
        else
        {
            EmitArguments(node.Items);
            _il.Position = PositionOfCall(node);
            if (_binder.Evals.ContainsKey(node))
            {
                LoadSurroundings();
                Do(nameof(Runtime.Eval));
            }
            else
            {
                Do(nameof(Runtime.Call), O, O, I, O, O, O, typeof(object[]));
            }
        }

        void LoadSurroundings()
        {
            LoadSelf();
            LoadEnv(_block);
            LoadText(Surroundings.Write(_block, _binder.Evals[node]));
        }

        _missing = outer;
    }

    private void EmitTagged(Node node)
    {
        var items = node.B!.Items!;
        LoadInt(items.Count + 1);
        EmitStrings();
        for (var i = 0; i < 2; i++)
        {
            if (i < items.Count)
            {
                EmitAny(items[i]);
            }
            else
            {
                LoadUndefined();
            }
        }

        EmitMore(items, 2);
        Do(nameof(Runtime.Call), O, O, I, O, O, O, typeof(object[]));

        void EmitStrings()
        {
            var raw = node.B!.TextsOf(_source);
            var cooked = raw.ConvertAll(Node.TryTextOf);
            LoadRealm();
            LoadText($"{_module.ScopeName}:{node.B.Start}");
            foreach (var texts in (ReadOnlySpan<List<string?>>)[cooked, raw!])
            {
                LoadInt(texts.Count);
                _il.Emit(OpCodes.Newarr, S);
                for (var i = 0; i < texts.Count; i++)
                {
                    _il.Emit(OpCodes.Dup);
                    LoadInt(i);
                    if (texts[i] is { } text)
                    {
                        LoadText(text);
                    }
                    else
                    {
                        LoadUndefined();
                    }

                    _il.Emit(OpCodes.Stelem_Ref);
                }
            }

            Do(nameof(Runtime.TemplateStrings));
        }
    }

    /// <summary>The number of arguments, the first three, and the rest.</summary>
    private void EmitArguments(List<Node> items)
    {
        LoadInt(items.Count);
        for (var i = 0; i < 3; i++)
        {
            if (i < items.Count)
            {
                EmitAny(items[i]);
            }
            else
            {
                LoadUndefined();
            }
        }

        EmitMore(items, 3);
    }

    /// <summary>One value for each parameter. If there are more, they are only found for what it does.</summary>
    private void EmitDirectArguments(List<Node> items, FunctionScope function)
    {
        var count = function.Node.Items!.Count;
        items.Take(count).ToList().ForEach(EmitAny);
        items.Skip(count).ToList().ForEach(EmitEffect);
        for (var i = items.Count; i < count; i++)
        {
            LoadUndefined();
        }
    }

    private void EmitMore(List<Node> items, int from)
    {
        if (items.Count <= from)
        {
            LoadUndefined();
            return;
        }

        LoadInt(items.Count - from);
        _il.Emit(OpCodes.Newarr, O);
        EmitItems(items, from);
    }

    private void EmitSuperCall(Node node)
    {
        var variables = _function.Owner.Block.Variables;
        LoadConstructor();
        Do(nameof(Runtime.ParentOf));
        Load(variables["new.target"]);
        EmitArray(node.Items!);
        Do(nameof(Runtime.CallSuper));
        Load(variables["this"]);
        Do(nameof(Runtime.CheckOnce));
        var made = Take();
        Store(made);
        StoreInto(variables["this"], () => Load(made));
        LoadConstructor();
        Load(made);
        Do(nameof(Runtime.InitializeFields));
        Load(made);
        Give(made);

        void LoadConstructor()
        {
            if (_function.Owner == _function)
            {
                LoadSelf();
            }
            else
            {
                Load(variables[Binder.Constructor]);
            }
        }
    }
}
