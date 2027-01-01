using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

internal sealed partial class Emitter
{
    private void EmitStatements(List<Node> statements) => EmitScope(statements.Exists(IsUsing), statements.Exists(s => IsUsing(s) && s.Is(F.Async)), () =>
    {
        var completion = _completion;
        for (var i = 0; i < statements.Count; i++)
        {
            // What an expression gives is only needed when nothing after it gives something else.
            _completion = statements[i].Kind == K.ExprStmt && i + 1 < statements.Count && IsDeciding(statements[i + 1]) ? null : completion;
            EmitStatement(statements[i]);
        }

        _completion = completion;
    });

    /// <summary>Writes a script. What it gives is the last value in it, which can be inside something else, such as an if.</summary>
    private void EmitScript(List<Node> statements)
    {
        var last = statements.FindLastIndex(s => s.Kind is not (K.Function or K.Empty));
        var deciding = statements.FindLastIndex(IsDeciding);
        for (var i = 0; i < statements.Count; i++)
        {
            if (i == last && statements[i].Kind == K.ExprStmt)
            {
                EmitReturn(statements[i].A, isWritten: false);
                continue;
            }

            if (i >= deciding && _completion is null)
            {
                _completion = _il.DeclareLocal(O);
                ForgetCompletion();
            }

            EmitStatement(statements[i]);
        }
    }

    /// <summary>Whether a statement always decides what the script gives, whatever came before it.</summary>
    private static bool IsDeciding(Node node) =>
        node.Kind is K.ExprStmt or K.If or K.For or K.ForIn or K.ForOf or K.While or K.DoWhile or K.With or K.Try or K.Switch;

    private void ForgetCompletion()
    {
        if (_completion is not null)
        {
            LoadUndefined();
            Store(_completion);
        }
    }

    private static bool IsUsing(Node? node) => node is { Kind: K.Var, Text: "using" };

    /// <summary>Where using puts what is to be disposed of when what is around it ends.</summary>
    private LocalBuilder? _disposer;

    /// <summary>Writes something, and disposes of what using in it is about, however the code leaves it.</summary>
    private void EmitScope(bool hasUsing, bool isAsync, Action emit)
    {
        if (!hasUsing)
        {
            emit();
            return;
        }

        var (outer, disposer) = (_disposer, Take(typeof(Disposer)));
        Do(nameof(Runtime.NewDisposer));
        Store(disposer);
        _disposer = disposer;
        EmitFinally(emit, after =>
        {
            _disposer = outer;
            var isRight = _il.DefineLabel();
            Load(after.Reason);
            LoadInt(1);
            _il.Emit(OpCodes.Bne_Un, isRight);
            Load(disposer);
            Load(after.Value);
            _il.Emit(OpCodes.Callvirt, s_fail);
            _il.MarkLabel(isRight);
            if (isAsync)
            {
                EmitDisposeAsync(disposer);
            }

            Load(disposer);
            _il.Emit(OpCodes.Callvirt, isAsync ? s_endDisposal : s_dispose);
        });
        Give(disposer);
    }

    // Waits for one at a time. What goes wrong in one doesn't stop the others.
    private void EmitDisposeAsync(LocalBuilder disposer)
    {
        var (next, end, waiting, error) = (_il.DefineLabel(), _il.DefineLabel(), Take(), Take());
        _il.MarkLabel(next);
        Load(disposer);
        _il.Emit(OpCodes.Callvirt, s_nextDisposal);
        Store(waiting);
        Load(waiting);
        _il.Emit(OpCodes.Brfalse, end);
        EmitGuarded(
            () =>
            {
                Load(waiting);
                EmitAwait();
                _il.Emit(OpCodes.Pop);
            },
            next,
            () => Store(error));
        Load(disposer);
        Load(error);
        _il.Emit(OpCodes.Callvirt, s_fail);
        _il.Emit(OpCodes.Br, next);
        _il.MarkLabel(end);
        Give(waiting);
        Give(error);
    }

    /// <summary>Gives the value of using to what disposes of it later.</summary>
    private void EmitUsing(Node name, bool isAsync)
    {
        Load(_disposer!);
        EmitAny(name);
        LoadInt(isAsync ? 1 : 0);
        _il.Emit(OpCodes.Callvirt, s_addToDisposer);
    }

    private void EmitStatement(Node node)
    {
        SetPosition(node);
        if (node.Kind != K.ExprStmt && IsDeciding(node))
        {
            ForgetCompletion();
        }

        switch (node.Kind)
        {
            case K.Block:
                var outer = OpenBlock(_binder.BlockOf[node]);
                EmitFunctions(_block);
                EmitStatements(node.Items!);
                _block = outer;
                break;
            case K.Var:
                foreach (var declarator in node.Items!)
                {
                    EmitDeclarator(declarator, node.Text == "var");
                    if (IsUsing(node))
                    {
                        EmitUsing(declarator.A!, node.Is(F.Async));
                    }
                }

                break;
            case K.ExprStmt when _completion is not null:
                EmitAny(node.A!);
                Store(_completion);
                break;
            case K.ExprStmt:
                EmitEffect(node.A!);
                break;
            case K.If:
                var (otherwise, end) = (_il.DefineLabel(), _il.DefineLabel());
                EmitCondition(node.A!, otherwise, false);
                EmitStatement(node.B!);
                if (node.C is not null)
                {
                    _il.Emit(OpCodes.Br, end);
                }

                _il.MarkLabel(otherwise);
                if (node.C is not null)
                {
                    EmitStatement(node.C);
                }

                _il.MarkLabel(end);
                break;
            case K.For or K.ForIn or K.ForOf or K.While or K.DoWhile:
                EmitLoop(node, []);
                break;
            case K.With:
                var names = Take();
                EmitAny(node.A!);
                Do(nameof(Runtime.ObjectOfWith));
                Store(names);
                outer = OpenBlock(_binder.BlockOf[node]);
                StoreInto(_block.Names!, () => Load(names));
                Give(names);
                EmitStatement(node.D!);
                _block = outer;
                break;
            case K.Labeled:
                EmitLabeled(node);
                break;
            case K.Return:
                EmitReturn(node.A);
                break;
            case K.Throw:
                EmitAny(node.A!);
                _il.Position = node.Start;
                Do(nameof(Runtime.Throw));
                break;
            case K.Break or K.Continue:
                EmitJump(node);
                break;
            case K.Try:
                EmitTry(node);
                break;
            case K.Switch:
                EmitSwitch(node);
                break;
            case K.Function when _binder.BlockOf.TryGetValue(node, out var around) && _block != around:
                outer = OpenBlock(around);
                EmitFunctions(_block);
                EmitStatement(node);
                _block = outer;
                break;
            case K.Function:
                // It was made when the block began. In old scripts, others can see it from now on.
                if (_binder.VarOf.TryGetValue(node, out var outside))
                {
                    var made = _binder.VariableOf[node.A!];
                    if (_function.IsOpen)
                    {
                        StoreHoisted(outside, () =>
                        {
                            Load(made);
                            Convert(made.Kind, Kind.Any);
                        });
                    }
                    else if (_binder.Globals.ContainsKey(outside.Name) && _function.Kind == FunctionKind.Script)
                    {
                        Load(made);
                        LoadRealm();
                        LoadText(outside.Name);
                        Do(nameof(Runtime.SetOldGlobal));
                    }
                    else
                    {
                        StoreInto(outside, () =>
                        {
                            Load(made);
                            Convert(made.Kind, outside.Kind);
                        });
                    }
                }

                break;
            case K.Class:
                EmitClass(node);
                if (node.A is null)
                {
                    _il.Emit(OpCodes.Pop);
                    break;
                }

                var type = Take(typeof(object));
                Store(type);
                var name = _binder.VariableOf[node.A];
                StoreInto(name, () =>
                {
                    Load(type);
                    Convert(Kind.Any, name.Kind);
                });
                Give(type);
                break;
            case K.Empty or K.Debugger or K.Erased:
                break;
            default:
                throw new SyntaxException($"The engine doesn't support this yet: {node.Kind}.", _source, node.Start);
        }
    }

    private void EmitDeclarator(Node declarator, bool isVar)
    {
        if (declarator.B is null)
        {
            if (!isVar && _binder.VariableOf[declarator.A!] is var variable)
            {
                // In a loop, it is a new variable each time.
                StoreInto(variable, () =>
                {
                    switch (variable.Kind)
                    {
                        // Nobody reads it before it has got a number, or nobody can tell.
                        case Kind.Number: _il.Emit(OpCodes.Ldc_R8, 0.0); break;
                        case Kind.Long: _il.Emit(OpCodes.Ldc_I8, 0L); break;
                        case Kind.Int: LoadInt(0); break;
                        default:
                            LoadUndefined();
                            Convert(Kind.Any, variable.Kind);
                            break;
                    }
                });
            }

            return;
        }

        if (declarator.A!.Kind == K.Ident)
        {
            EmitAssignment(declarator.A, declarator.B, isNeeded: false);
            return;
        }

        var value = Take();
        EmitAny(declarator.B);
        Store(value);
        EmitPattern(declarator.A, value);
        Give(value);
    }

    private void EmitReturn(Node? value, bool isWritten = true)
    {
        if (isWritten && _function.Kind is FunctionKind.Script or FunctionKind.Fields or FunctionKind.Eval)
        {
            throw new SyntaxException("There is no function to return from.", _source, value?.Start ?? 0);
        }

        if (value is null)
        {
            LoadUndefined();
        }
        else
        {
            EmitAny(value);
        }

        if (value is not null && IsAsyncGenerator)
        {
            EmitAwait();
        }

        if (_tries == 0 && !_jumps.Exists(j => j.Steps is not null))
        {
            EmitResult();
            EmitRet();
            return;
        }

        _result ??= _il.DeclareLocal(O);
        Store(_result);
        EmitExit(null, false);
    }

    /// <summary>Goes to the end of the function, or out of a loop or something else, by way of all finally in between.</summary>
    private void EmitExit(Jump? jump, bool isContinue)
    {
        var last = jump is null ? 0 : _jumps.IndexOf(jump) + (isContinue ? 1 : 0);
        for (var i = _jumps.Count - 1; i >= last; i--)
        {
            if (_jumps[i].Steps is { } steps)
            {
                EmitClose(steps, _jumps[i].IsAwaiting);
            }

            if (_jumps[i].Finally is { } after)
            {
                var place = after.Exits.IndexOf((jump, isContinue));
                if (place < 0)
                {
                    place = after.Exits.Count;
                    after.Exits.Add((jump, isContinue));
                }

                if (jump is null)
                {
                    Load(_result!);
                    Store(after.Value);
                }

                LoadInt(place + 2);
                Store(after.Reason);
                _il.Emit(OpCodes.Leave, after.Start);
                return;
            }
        }

        // A loop over an iterator is in a try of its own, which break goes out of.
        var tries = jump is null ? 0 : jump.Steps is null || isContinue ? jump.Tries : jump.Tries - 1;
        _il.Emit(_tries == tries ? OpCodes.Br : OpCodes.Leave, jump is null ? _end : isContinue ? jump.Continue!.Value : jump.Break);
    }

    private void EmitJump(Node node)
    {
        var isContinue = node.Kind == K.Continue;
        var jump = _jumps.FindLast(j => j.Finally is null && (node.Text is { } name ? j.Names.Contains(name) : !j.IsOnlyNamed && (!isContinue || j.Continue is not null)));
        if (jump is null || isContinue && jump.Continue is null)
        {
            throw new SyntaxException("There is nothing to jump to.", _source, node.Start);
        }

        EmitExit(jump, isContinue);
    }

    private void EmitLabeled(Node node)
    {
        var names = new List<string>();
        while (node.Kind == K.Labeled)
        {
            names.Add(node.Text!);
            node = node.A!;
        }

        if (node.Kind is K.For or K.ForIn or K.ForOf or K.While or K.DoWhile)
        {
            ForgetCompletion();
            EmitLoop(node, names);
            return;
        }

        var end = _il.DefineLabel();
        _jumps.Add(new() { Names = names, Break = end, Tries = _tries, IsOnlyNamed = true });
        EmitStatement(node);
        _jumps.RemoveAt(_jumps.Count - 1);
        _il.MarkLabel(end);
    }

    private void EmitLoop(Node node, List<string> names, bool isScoped = false)
    {
        var (start, next, end) = (_il.DefineLabel(), _il.DefineLabel(), _il.DefineLabel());
        var outer = _block;
        _hasLoop = true;
        switch (node.Kind)
        {
            case K.While:
                _il.MarkLabel(next);
                EmitCheck();
                EmitCondition(node.A!, end, false);
                EmitBody();
                _il.Emit(OpCodes.Br, next);
                break;
            case K.DoWhile:
                _il.MarkLabel(start);
                EmitCheck();
                EmitBody();
                _il.MarkLabel(next);
                EmitCondition(node.A!, start, true);
                break;
            case K.For when IsUsing(node.A) && !isScoped:
                EmitScope(true, node.A!.Is(F.Async), () => EmitLoop(node, names, isScoped: true));
                return;
            case K.For:
                OpenBlock(_binder.BlockOf[node]);
                if (node.A is { Kind: K.Var })
                {
                    EmitStatement(node.A);
                }
                else if (node.A is not null)
                {
                    EmitEffect(node.A);
                }

                if (_block.Shared > 0 && _binder.Functions.Exists(f => f.Node.Start >= node.A!.Start && f.Node.End <= node.A.End))
                {
                    CopyBlock();
                }

                var test = _il.DefineLabel();
                _il.Emit(OpCodes.Br, test);
                _il.MarkLabel(start);
                EmitBody();
                _il.MarkLabel(next);
                if (_block.Shared > 0)
                {
                    CopyBlock();
                }

                if (node.C is not null)
                {
                    EmitEffect(node.C);
                }

                _il.MarkLabel(test);
                EmitCheck();
                if (node.B is null)
                {
                    _il.Emit(OpCodes.Br, start);
                }
                else
                {
                    EmitCondition(node.B, start, true);
                }

                break;
            case K.ForIn:
                var (target, keys, index, key) = (Take(), Take(typeof(object[])), Take(I), Take());
                if (node.A is { Kind: K.Var, Items: [{ B: { } before } old] })
                {
                    EmitAny(before);
                    Store(key);
                    EmitPattern(old.A!, key);
                }

                EmitHead(node);
                _il.Emit(OpCodes.Dup);
                Store(target);
                Do(nameof(Runtime.KeysForIn));
                Store(keys);
                LoadInt(-1);
                Store(index);
                _il.MarkLabel(next);
                EmitCheck();
                Load(index);
                LoadInt(1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Dup);
                Store(index);
                Load(keys);
                _il.Emit(OpCodes.Ldlen);
                _il.Emit(OpCodes.Conv_I4);
                _il.Emit(OpCodes.Bge, end);
                Load(target);
                Load(keys);
                Load(index);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Dup);
                Store(key);
                Do(nameof(Runtime.IsStillIn));
                _il.Emit(OpCodes.Brfalse, next);
                OpenBlock(_binder.BlockOf[node]);
                EmitPattern(node.A is { Kind: K.Var } each ? each.Items![0].A! : node.A!, key);
                EmitBody();
                _il.Emit(OpCodes.Br, next);
                Give(target);
                Give(keys);
                Give(index);
                Give(key);
                break;
            default:
                EmitForOf(node, names, next, end);
                break;
        }

        _block = outer;
        _il.MarkLabel(end);

        // Functions that were made in the loop keep the variables as they were.
        void CopyBlock()
        {
            Load(_block.Env!);
            Do(nameof(Runtime.CopyScope));
            Store(_block.Env!);
        }

        void EmitBody()
        {
            _jumps.Add(new() { Names = names, Break = end, Continue = next, Tries = _tries });
            EmitStatement(node.D!);
            _jumps.RemoveAt(_jumps.Count - 1);
        }
    }

    // A page that never gets ready can be stopped.
    private void EmitCheck()
    {
        var goOn = _il.DefineLabel();
        LoadRealm();
        // Without this, .NET may read it once before the loop.
        _il.Emit(OpCodes.Volatile);
        _il.Emit(OpCodes.Ldfld, s_isStopping);
        _il.Emit(OpCodes.Brfalse, goOn);
        Do(nameof(Runtime.Interrupt));
        _il.MarkLabel(goOn);
    }

    /// <summary>Runs something, and stores what goes wrong in it. After that the code goes on at one of the labels.</summary>
    private void EmitGuarded(Action emit, Label end, Action emitCatch)
    {
        BeginTry();
        emit();
        _il.Emit(OpCodes.Leave, end);
        EndTry();
        _il.BeginCatchBlock(typeof(Exception));
        emitCatch();
        if (_il.Spot is not null)
        {
            LoadSelf();
            Load(_il.Spot);
            Do(nameof(Runtime.Return));
        }

        _il.EndExceptionBlock();
    }

    // What is in catch and finally comes after the try in .NET, so that it can jump and wait as other code.
    private void EmitTry(Node node)
    {
        if (node.D is null)
        {
            EmitCatch(node);
            return;
        }

        EmitFinally(() => EmitCatch(node), _ =>
        {
            // What finally gives is only used when it leaves with a jump.
            var kept = _completion is null ? null : Take();
            if (kept is not null)
            {
                Load(_completion!);
                Store(kept);
                ForgetCompletion();
            }

            EmitStatement(node.D);
            if (kept is not null)
            {
                Load(kept);
                Store(_completion!);
                Give(kept);
            }
        });
    }

    /// <summary>Writes something, and after it what is to run however the code leaves it.</summary>
    private void EmitFinally(Action emit, Action<Finally> emitAfter)
    {
        var after = new Finally { Start = _il.DefineLabel(), Reason = Take(I), Value = Take() };
        _jumps.Add(new() { Finally = after });
        EmitGuarded(
            () =>
            {
                emit();
                LoadInt(0);
                Store(after.Reason);
            },
            after.Start,
            () =>
            {
                Do(nameof(Runtime.Kept));
                Store(after.Value);
                LoadInt(1);
                Store(after.Reason);
            });
        _jumps.RemoveAt(_jumps.Count - 1);
        _il.MarkLabel(after.Start);
        emitAfter(after);
        var end = _il.DefineLabel();
        Load(after.Reason);
        _il.Emit(OpCodes.Brfalse, end);
        for (var i = 0; i < after.Exits.Count; i++)
        {
            var other = _il.DefineLabel();
            Load(after.Reason);
            LoadInt(i + 2);
            _il.Emit(OpCodes.Bne_Un, other);
            if (after.Exits[i].Jump is null)
            {
                Load(after.Value);
                Store(_result!);
            }

            EmitExit(after.Exits[i].Jump, after.Exits[i].IsContinue);
            _il.MarkLabel(other);
        }

        Load(after.Value);
        Do(nameof(Runtime.Rethrow));
        _il.MarkLabel(end);
        Give(after.Reason);
        Give(after.Value);
    }

    private void EmitCatch(Node node)
    {
        if (node.C is not { } handler)
        {
            EmitStatement(node.A!);
            return;
        }

        var end = _il.DefineLabel();
        var error = Take();
        EmitGuarded(() => EmitStatement(node.A!), end, () =>
        {
            Do(nameof(Runtime.Caught));
            Store(error);
        });
        var outer = _block;
        if (node.B is { Kind: not K.Ident } pattern)
        {
            OpenBlock(_binder.BlockOf[pattern]);
            EmitPattern(pattern, error);
        }

        OpenBlock(_binder.BlockOf[handler]);
        if (node.B is { Kind: K.Ident } parameter)
        {
            EmitPattern(parameter, error);
        }

        ForgetCompletion();
        EmitFunctions(_block);
        EmitStatements(handler.Items!);
        _block = outer;
        Give(error);
        _il.MarkLabel(end);
    }

    // for (const a of b), where what is gone through is told if the loop stops early or something goes wrong in it.
    private void EmitForOf(Node node, List<string> names, Label next, Label end)
    {
        var isAwaiting = node.Is(F.Async);
        var (steps, value, error) = (Take(isAwaiting ? typeof(AsyncSteps) : typeof(Steps)), Take(), Take());
        EmitHead(node);
        Do(isAwaiting ? nameof(Runtime.IterateAsync) : nameof(Runtime.Iterate));
        Store(steps);
        EmitGuarded(EmitItems, end, () =>
        {
            Do(nameof(Runtime.Kept));
            Store(error);
        });
        EmitCloseAfterError(steps, isAwaiting);
        Load(error);
        Do(nameof(Runtime.Rethrow));
        Give(steps);
        Give(value);
        Give(error);

        void EmitItems()
        {
            var stop = _il.DefineLabel();
            _il.MarkLabel(next);
            EmitCheck();
            Load(steps);
            if (isAwaiting)
            {
                _il.Emit(OpCodes.Callvirt, s_ask);
                EmitAwait();
                var result = Take();
                Store(result);
                Load(steps);
                Load(result);
                _il.Emit(OpCodes.Callvirt, s_receive);
                Give(result);
            }
            else
            {
                _il.Emit(OpCodes.Callvirt, s_moveNext);
            }

            _il.Emit(OpCodes.Brfalse, stop);
            Load(steps);
            _il.Emit(OpCodes.Callvirt, s_current);
            Store(value);
            _jumps.Add(new() { Names = names, Break = end, Continue = next, Tries = _tries, Steps = steps, IsAwaiting = isAwaiting });
            OpenBlock(_binder.BlockOf[node]);
            EmitScope(IsUsing(node.A), node.A!.Is(F.Async), () =>
            {
                EmitPattern(node.A is { Kind: K.Var } item ? item.Items![0].A! : node.A!, value);
                if (IsUsing(node.A))
                {
                    EmitUsing(node.A.Items![0].A!, node.A.Is(F.Async));
                }

                EmitStatement(node.D!);
            });
            _jumps.RemoveAt(_jumps.Count - 1);
            _il.Emit(OpCodes.Br, next);
            _il.MarkLabel(stop);
        }
    }

    // What for in and for of go through.
    private void EmitHead(Node node)
    {
        var outer = _block;
        if (_binder.BlockOf.TryGetValue(node.B!, out var head))
        {
            OpenBlock(head);
        }

        EmitAny(node.B!);
        _block = outer;
    }

    // When all cases are whole numbers, what the value is only has to be looked at once.
    private bool EmitWholeCases(List<(Node Case, Label Label)> cases, LocalBuilder value, Kind kind)
    {
        var whole = cases.FindAll(c => c.Case.A is not null);
        if (whole.Count < 2 || !whole.TrueForAll(c => c.Case.A!.Kind == K.Number && NumberOf(c.Case.A.Text!) is >= 0 and < 1 << 30 and var number && number == (int)number))
        {
            return false;
        }

        Load(value);
        Do(nameof(Runtime.CaseOf), TypeFor(kind));
        var numbers = whole.ConvertAll(c => (Number: (int)NumberOf(c.Case.A!.Text!), c.Label));
        var (least, most) = (numbers.Min(c => c.Number), numbers.Max(c => c.Number));
        if (whole.Count > 3 && most - least < whole.Count * 8)
        {
            var other = _il.DefineLabel();
            var labels = new Label[most - least + 1];
            Array.Fill(labels, other);
            foreach (var (wanted, label) in Enumerable.Reverse(numbers))
            {
                labels[wanted - least] = label;
            }

            LoadInt(least);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Switch, labels);
            _il.MarkLabel(other);
            return true;
        }

        var number = Take(I);
        Store(number);
        foreach (var (wanted, label) in numbers)
        {
            Load(number);
            LoadInt(wanted);
            _il.Emit(OpCodes.Beq, label);
        }

        Give(number);
        return true;
    }

    private void EmitSwitch(Node node)
    {
        var end = _il.DefineLabel();
        var kind = Binder.IsNumeric(_binder.TypeOf(node.A!)) ? Kind.Number : IsValue(node.A!) ? Kind.Value : Kind.Any;
        var value = Take(TypeFor(kind));
        EmitAs(node.A!, kind);
        Store(value);
        var outer = OpenBlock(_binder.BlockOf[node]);
        EmitFunctions(_block);
        var cases = node.Items!.ConvertAll(c => (Case: c, Label: _il.DefineLabel()));
        var isText = cases.Count > 6 && cases.TrueForAll(c => c.Case.A is null or { Kind: K.String } && c.Case.A?.Text!.Contains('\0') != true) && kind == Kind.Any;
        if (isText)
        {
            // Many texts are found at once, and not one after another.
            var texts = cases.FindAll(c => c.Case.A is not null);
            Load(value);
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Cases)));
            LoadText(string.Join('\0', texts.Select(c => c.Case.A!.Text)));
            Do(nameof(Runtime.CaseOf), O, typeof(Runtime.Cases).MakeByRefType(), S);
            _il.Emit(OpCodes.Switch, [.. texts.Select(c => c.Label)]);
        }

        var isWhole = !isText && EmitWholeCases(cases, value, kind);
        foreach (var (item, label) in isText || isWhole ? [] : cases)
        {
            if (item.A is not null)
            {
                EmitEquals(() =>
                {
                    Load(value);
                    return kind;
                }, item.A);
                _il.Emit(OpCodes.Brtrue, label);
            }
        }

        Give(value);
        _il.Emit(OpCodes.Br, cases.Find(c => c.Case.A is null) is { Case: not null } other ? other.Label : end);
        _jumps.Add(new() { Names = [], Break = end, Tries = _tries });
        foreach (var (item, label) in cases)
        {
            _il.MarkLabel(label);
            EmitStatements(item.Items!);
        }

        _jumps.RemoveAt(_jumps.Count - 1);
        _block = outer;
        _il.MarkLabel(end);
    }
}
