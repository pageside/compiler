using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

internal sealed partial class Emitter
{
    private void EmitStatements(List<Node> statements) => statements.ForEach(EmitStatement);

    private void EmitStatement(Node node)
    {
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
                }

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
            case K.Labeled:
                EmitLabeled(node);
                break;
            case K.Return:
                EmitReturn(node.A);
                break;
            case K.Throw:
                EmitAny(node.A!);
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
            case K.Function:
                // It was made when the block began.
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
                StoreInto(_binder.VariableOf[node.A], () => Load(type));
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
                StoreInto(variable, LoadUndefined);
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

    private void EmitReturn(Node? value)
    {
        if (value is null)
        {
            LoadUndefined();
        }
        else
        {
            EmitAny(value);
        }

        EmitResult();
        if (_tries == 0 && !_jumps.Exists(j => j.Steps is not null))
        {
            _il.Emit(OpCodes.Ret);
            return;
        }

        if (_finallies > 0)
        {
            throw new SyntaxException("The engine doesn't support return in finally yet.", _source, value?.Start ?? 0);
        }

        _result ??= _il.DeclareLocal(O);
        Store(_result);
        CloseSteps(0);
        _il.Emit(_tries == 0 ? OpCodes.Br : OpCodes.Leave, _end);
    }

    // Loops over iterators tell them when they stop early.
    private void CloseSteps(int from)
    {
        for (var i = _jumps.Count - 1; i >= from; i--)
        {
            if (_jumps[i].Steps is { } steps)
            {
                Load(steps);
                _il.Emit(OpCodes.Callvirt, s_close);
            }
        }
    }

    private void EmitJump(Node node)
    {
        var isBreak = node.Kind == K.Break;
        var index = _jumps.FindLastIndex(j => node.Text is { } name ? j.Names.Contains(name) : !j.IsOnlyNamed && (isBreak || j.Continue is not null));
        if (index < 0)
        {
            throw new SyntaxException("There is nothing to jump to.", _source, node.Start);
        }

        var jump = _jumps[index];
        if (_finallies > 0 && jump.Tries < _tries)
        {
            throw new SyntaxException("The engine doesn't support jumps out of finally yet.", _source, node.Start);
        }

        CloseSteps(isBreak ? index : index + 1);
        _il.Emit(jump.Tries == _tries ? OpCodes.Br : OpCodes.Leave, isBreak ? jump.Break : jump.Continue!.Value);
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
            EmitLoop(node, names);
            return;
        }

        var end = _il.DefineLabel();
        _jumps.Add(new() { Names = names, Break = end, Tries = _tries, IsOnlyNamed = true });
        EmitStatement(node);
        _jumps.RemoveAt(_jumps.Count - 1);
        _il.MarkLabel(end);
    }

    private void EmitLoop(Node node, List<string> names)
    {
        var (start, next, end) = (_il.DefineLabel(), _il.DefineLabel(), _il.DefineLabel());
        var outer = _block;
        switch (node.Kind)
        {
            case K.While:
                _il.MarkLabel(next);
                EmitCheck();
                EmitCondition(node.A!, end, false);
                EmitBody(null);
                _il.Emit(OpCodes.Br, next);
                break;
            case K.DoWhile:
                _il.MarkLabel(start);
                EmitCheck();
                EmitBody(null);
                _il.MarkLabel(next);
                EmitCondition(node.A!, start, true);
                break;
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

                var test = _il.DefineLabel();
                _il.Emit(OpCodes.Br, test);
                _il.MarkLabel(start);
                EmitBody(null);
                _il.MarkLabel(next);
                if (_block.Shared > 0)
                {
                    // Functions that were made in the loop keep the variables as they were.
                    Load(_block.Env!);
                    Do(nameof(Runtime.CopyScope));
                    Store(_block.Env!);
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
                EmitAny(node.B!);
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
                EmitBody(null);
                _il.Emit(OpCodes.Br, next);
                Give(target);
                Give(keys);
                Give(index);
                Give(key);
                break;
            default:
                var (steps, value) = (Take(typeof(Steps)), Take());
                EmitAny(node.B!);
                Do(nameof(Runtime.Iterate));
                Store(steps);
                _il.MarkLabel(next);
                EmitCheck();
                Load(steps);
                _il.Emit(OpCodes.Callvirt, s_moveNext);
                _il.Emit(OpCodes.Brfalse, end);
                Load(steps);
                _il.Emit(OpCodes.Callvirt, s_current);
                Store(value);
                OpenBlock(_binder.BlockOf[node]);
                EmitPattern(node.A is { Kind: K.Var } item ? item.Items![0].A! : node.A!, value);
                EmitBody(steps);
                _il.Emit(OpCodes.Br, next);
                Give(steps);
                Give(value);
                break;
        }

        _block = outer;
        _il.MarkLabel(end);

        void EmitBody(LocalBuilder? steps)
        {
            _jumps.Add(new() { Names = names, Break = end, Continue = next, Tries = _tries, Steps = steps });
            EmitStatement(node.D!);
            _jumps.RemoveAt(_jumps.Count - 1);
        }
    }

    // A page that never gets ready can be stopped.
    private void EmitCheck()
    {
        var goOn = _il.DefineLabel();
        LoadRealm();
        _il.Emit(OpCodes.Ldfld, s_isStopping);
        _il.Emit(OpCodes.Brfalse, goOn);
        Do(nameof(Runtime.Interrupt));
        _il.MarkLabel(goOn);
    }

    private void EmitTry(Node node)
    {
        if (node.D is not null)
        {
            _il.BeginExceptionBlock();
            _tries++;
        }

        if (node.C is { } handler)
        {
            _il.BeginExceptionBlock();
            _tries++;
            EmitStatement(node.A!);
            _il.BeginCatchBlock(typeof(Exception));
            var error = Take();
            Do(nameof(Runtime.Caught));
            Store(error);
            var outer = OpenBlock(_binder.BlockOf[handler]);
            if (node.B is not null)
            {
                EmitPattern(node.B, error);
            }

            EmitFunctions(_block);
            EmitStatements(handler.Items!);
            _block = outer;
            Give(error);
            _tries--;
            _il.EndExceptionBlock();
        }
        else
        {
            EmitStatement(node.A!);
        }

        if (node.D is not null)
        {
            _il.BeginFinallyBlock();
            _finallies++;
            EmitStatement(node.D);
            _finallies--;
            _tries--;
            _il.EndExceptionBlock();
        }
    }

    private void EmitSwitch(Node node)
    {
        var end = _il.DefineLabel();
        var kind = _binder.TypeOf(node.A!) is Kind.Number or Kind.Int ? Kind.Number : Kind.Any;
        var value = Take(kind == Kind.Number ? D : O);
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
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Dictionary<string, int>)));
            LoadText(string.Join('\0', texts.Select(c => c.Case.A!.Text)));
            Do(nameof(Runtime.CaseOf));
            _il.Emit(OpCodes.Switch, [.. texts.Select(c => c.Label)]);
        }

        foreach (var (item, label) in isText ? [] : cases)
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
