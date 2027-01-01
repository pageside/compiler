using System.Runtime.InteropServices;

namespace Pageside.Compiler;

/// <summary>What the code is, which decides some of what it can have in it.</summary>
public enum Goal : byte
{
    /// <summary>An ES module, which always is strict.</summary>
    Module,

    /// <summary>What a script element or eval runs.</summary>
    Script,

    /// <summary>A file that isn't a module. It can be CommonJS, which is inside of a function.</summary>
    File,
}

/// <summary>
/// Finds the errors that JavaScript has to find before any of the code runs, such as a name that is declared twice. The parser finds the
/// rest, while it reads. It needs a tree where types are left out already, which they are in one from the parser.
/// </summary>
public sealed class Checker
{
    private enum Declared : byte { Var, Parameter, Function, Catch, Enum, FunctionInBlock, Lexical }

    /// <summary>A name in a scope. Those with the same name in the scopes outside of it come after.</summary>
    private sealed class Name(string text, Declared kind, int depth)
    {
        public readonly string Text = text;
        public readonly Declared Kind = kind;
        public readonly int Depth = depth;
        public Name? Outer, NextInScope;
    }

    [Flags]
    private enum Private : byte { Get = 1, Set = 2, Other = 4, Static = 8 }

    /// <summary>The names with # that a class has.</summary>
    private sealed record Privates(Dictionary<string, Private> Names, Privates? Outer);

    [Flags]
    private enum Allows
    {
        None = 0,
        Return = 1,
        Await = 2,
        /// <summary>await is never a name, but isn't allowed as an operator either.</summary>
        AwaitIsReserved = 4,
        Yield = 8,
        /// <summary>yield is never a name, but isn't allowed as an operator either.</summary>
        YieldIsReserved = 16,
        NewTarget = 32,
        Super = 64,
        SuperCall = 128,
        /// <summary>In the value of a field, arguments isn't allowed.</summary>
        NoArguments = 256,
        Strict = 512,
    }

    private readonly Tree _tree;
    private readonly string _source;
    private readonly Goal _goal;

    // The names that are declared now, and those of each scope.
    private readonly Dictionary<string, Name?> _names = [];
    private readonly List<Name?> _scopes = [null];
    private int _depth, _functionDepth;

    private Allows _allows;
    private Privates? _privates;

    // What break and continue can go to in this function.
    private readonly List<(string Text, bool IsLoop)> _labels = [];
    private int _firstLabel, _loops, _switches;

    private Checker(Tree tree, Goal goal) => (_tree, _source, _goal) = (tree, tree.Source, goal);

    /// <exception cref="SyntaxException">Something is wrong.</exception>
    public static void Check(Tree tree, Goal goal) => new Checker(tree, goal).CheckProgram(Allows.None);

    /// <summary>Checks a script that eval is given in some other code, which decides what it can have in it.</summary>
    /// <exception cref="SyntaxException">Something is wrong.</exception>
    internal static void CheckEval(Tree tree, bool isStrict, bool hasNewTarget, bool hasSuper, bool hasSuperCall, bool hasArguments, IEnumerable<string> privateNames) =>
        new Checker(tree, Goal.Script) { _privates = new(privateNames.Distinct().ToDictionary(name => name, _ => Private.Other), null) }.CheckProgram(
            (isStrict ? Allows.Strict : Allows.None) | (hasNewTarget ? Allows.NewTarget : Allows.None) | (hasSuper ? Allows.Super : Allows.None)
            | (hasSuperCall ? Allows.SuperCall : Allows.None) | (hasArguments ? Allows.None : Allows.NoArguments));

    private bool Has(Allows flag) => (_allows & flag) != 0;

    private bool IsStrict => Has(Allows.Strict);

    /// <summary>Whether await can't be a name. Outermost in a file that may be a module, nobody knows.</summary>
    private bool IsAwaitTaken => Has(Allows.AwaitIsReserved) || Has(Allows.Await) && (_goal != Goal.File || _functionDepth > 0);

    private SyntaxException Error(string message, Node node) => new(message, _source, node.Start);

    private void CheckProgram(Allows around)
    {
        var program = _tree.Program;
        _allows = _goal switch
        {
            Goal.Module => Allows.Strict | Allows.Await,
            Goal.Script => Allows.None,
            _ => Allows.Await | Allows.Return | Allows.NewTarget,
        } | around;
        if (HasUseStrict(program))
        {
            _allows |= Allows.Strict;
        }

        CheckStatements(program.Items!, isFunction: _goal != Goal.Module);
        if (_goal == Goal.Module)
        {
            CheckExports(program.Items!);
        }
    }

    private bool HasUseStrict(Node body)
    {
        foreach (var statement in body.Items!)
        {
            if (statement is not { Kind: K.ExprStmt, A: { Kind: K.String } text })
            {
                return false;
            }

            if (_source.AsSpan(text.Start + 1, text.End - text.Start - 2).SequenceEqual("use strict"))
            {
                return true;
            }
        }

        return false;
    }

    // Names

    private void Enter()
    {
        if (++_depth == _scopes.Count)
        {
            _scopes.Add(null);
        }
    }

    private void Leave()
    {
        for (var name = _scopes[_depth]; name is not null; name = name.NextInScope)
        {
            _names[name.Text] = name.Outer;
        }

        _scopes[_depth--] = null;
    }

    private Name Add(string text, Declared kind, int depth, Name? outer) =>
        _scopes[depth] = new(text, kind, depth) { Outer = outer, NextInScope = _scopes[depth] };

    private void Declare(Node ident, Declared kind)
    {
        CheckBinding(ident);
        ref var first = ref CollectionsMarshal.GetValueRefOrAddDefault(_names, ident.Text!, out _);
        if (kind == Declared.Var)
        {
            // It is in all scopes from here to the function's, so none of them can have the name for something else.
            if (first is { Kind: Declared.Var } && first.Depth == _depth)
            {
                return;
            }

            var (name, inner) = (first, (Name?)null);
            for (var depth = _depth; depth >= _functionDepth; depth--)
            {
                if (name?.Depth == depth)
                {
                    if (name.Kind >= Declared.Enum)
                    {
                        throw IsTwice(ident);
                    }

                    (inner, name) = (name, name.Outer);
                    continue;
                }

                var added = Add(ident.Text!, Declared.Var, depth, name);
                if (inner is null)
                {
                    first = added;
                }
                else
                {
                    inner.Outer = added;
                }

                inner = added;
            }

            return;
        }

        if (first is null || first.Depth != _depth)
        {
            first = Add(ident.Text!, kind, _depth, first);
            return;
        }

        var canShare = kind switch
        {
            Declared.Function => first.Kind <= Declared.Function,
            Declared.Enum => first.Kind == Declared.Enum,
            Declared.FunctionInBlock => first.Kind == Declared.FunctionInBlock && !IsStrict,
            _ => false,
        };
        if (!canShare)
        {
            throw IsTwice(ident);
        }
    }

    private SyntaxException IsTwice(Node ident) => Error($"'{ident.Text}' is declared already.", ident);

    /// <summary>Whether a name means what it is, or something else in this place.</summary>
    private void CheckName(Node ident)
    {
        var isWrong = ident.Text switch
        {
            "await" => IsAwaitTaken,
            "yield" => Has(Allows.Yield | Allows.YieldIsReserved | Allows.Strict),
            "arguments" => Has(Allows.NoArguments),
            "implements" or "interface" or "let" or "package" or "private" or "protected" or "public" or "static" => IsStrict,
            _ => false,
        };
        // A word that means something can't be a name when it is written with an escape either.
        if (isWrong || ident.End - ident.Start != ident.Text!.Length && Names.IsReserved(ident.Text))
        {
            throw Error($"'{ident.Text}' can't be a name here.", ident);
        }
    }

    private void CheckBinding(Node ident)
    {
        CheckName(ident);
        if (ident.Text is "eval" or "arguments" && IsStrict)
        {
            throw Error($"'{ident.Text}' can't be changed in strict code.", ident);
        }
    }

    /// <summary>Declares the names in a pattern, and checks the rest of it.</summary>
    private void Bind(Node target, Declared kind)
    {
        switch (target.Kind)
        {
            case K.Ident:
                if (kind == Declared.Lexical && target.Text == "let")
                {
                    throw Error("'let' can't be a name here.", target);
                }

                Declare(target, kind);
                break;
            case K.AssignPattern:
                Bind(target.A!, kind);
                CheckExpression(target.B!);
                break;
            case K.Rest:
                Bind(target.A!, kind);
                break;
            case K.ArrayPattern:
            case K.ObjectPattern:
                foreach (var item in target.Items!)
                {
                    switch (item.Kind)
                    {
                        case K.Hole:
                            break;
                        case K.Rest when item != target.Items[^1]:
                            throw Error("'...' has to be last.", item);
                        case K.Rest when target.Kind == K.ObjectPattern && item.A!.Kind != K.Ident:
                            throw Error("There can only be a name after '...' here.", item);
                        case K.Property when item.A!.Kind == K.PrivateName:
                            throw Error("This can't be in a pattern.", item);
                        case K.Property:
                            CheckKey(item);
                            Bind(item.B!, kind);
                            break;
                        default:
                            Bind(item, kind);
                            break;
                    }
                }

                break;
            default:
                throw Error("This can't be a name.", target);
        }
    }

    // Statements

    /// <param name="isFunction">Whether they are the body of a function or a script. There functions are declared in the same way as var.</param>
    private void CheckStatements(List<Node> statements, bool isFunction)
    {
        foreach (var statement in statements)
        {
            CheckStatement(statement, isFunction);
        }
    }

    private void CheckBlock(Node block)
    {
        Enter();
        CheckStatements(block.Items!, isFunction: false);
        Leave();
    }

    private void CheckStatement(Node node, bool isFunction = false)
    {
        switch (node.Kind)
        {
            case K.Block:
                CheckBlock(node);
                break;
            case K.Var when node.Text == "using" && _goal == Goal.Script && _depth == 0:
                throw Error("'using' has to be in a block or a function.", node);
            case K.Var:
                CheckVariables(node);
                break;
            case K.ExprStmt:
                CheckExpression(node.A!);
                break;
            case K.If:
                CheckExpression(node.A!);
                CheckInner(node.B!, isIf: true);
                if (node.C is not null)
                {
                    CheckInner(node.C, isIf: true);
                }

                break;
            case K.For:
            case K.ForIn:
            case K.ForOf:
                CheckFor(node);
                break;
            case K.While:
            case K.DoWhile:
                CheckExpression(node.A!);
                CheckLoop(node.D!);
                break;
            case K.With:
                if (IsStrict)
                {
                    throw Error("'with' can't be in strict code.", node);
                }

                CheckExpression(node.A!);
                CheckInner(node.D!);
                break;
            case K.Return:
                if (!Has(Allows.Return))
                {
                    throw Error("There is no function to return from.", node);
                }

                CheckIfAny(node.A);
                break;
            case K.Throw:
                CheckExpression(node.A!);
                break;
            case K.Break:
            case K.Continue:
                CheckJump(node);
                break;
            case K.Try:
                CheckTry(node);
                break;
            case K.Switch:
                CheckSwitch(node);
                break;
            case K.Labeled:
                CheckLabeled(node, isFunction);
                break;
            case K.Function:
                CheckFunctionStatement(node, isFunction);
                break;
            case K.Class:
                CheckClass(node);
                break;
            case K.Enum:
                Declare(node.A!, Declared.Enum);
                foreach (var member in node.Items!)
                {
                    CheckIfAny(member.A);
                }

                break;
            case K.ImportEquals:
                Declare(node.A!, Declared.Lexical);
                break;
            case K.Import:
            case K.ExportNamed:
            case K.ExportDefault:
            case K.ExportAll:
                CheckModuleStatement(node);
                break;
        }
    }

    private void CheckVariables(Node node, bool hasValue = true)
    {
        var kind = node.Text == "var" ? Declared.Var : Declared.Lexical;
        if (node.Is(F.Async) && !Has(Allows.Await))
        {
            throw Error("'await' can only be in an async function.", node);
        }

        foreach (var item in node.Items!)
        {
            Bind(item.A!, kind);
            if (item.B is not null)
            {
                CheckExpression(item.B);
            }
            else if (hasValue && (item.A!.Kind != K.Ident || node.Text is "const" or "using"))
            {
                throw Error("This needs a value.", item);
            }

            if (node.Text == "using" && item.A!.Kind != K.Ident)
            {
                throw Error("'using' needs a name.", item);
            }
        }
    }

    /// <summary>A statement that isn't in a block, where nothing can be declared.</summary>
    private void CheckInner(Node node, bool isIf = false)
    {
        var inner = node;
        while (inner.Kind == K.Labeled)
        {
            inner = inner.A!;
        }

        var isRight = inner.Kind switch
        {
            K.Function => isIf && inner == node && !IsStrict && !node.Is(F.Async | F.Generator),
            K.Class or K.Import or K.ExportNamed or K.ExportDefault or K.ExportAll => false,
            K.Var => inner.Text == "var",
            _ => true,
        };
        if (!isRight)
        {
            throw Error("A declaration has to be in a block here.", inner);
        }

        if (inner.Kind == K.Function)
        {
            Enter();
            CheckStatement(node);
            Leave();
            return;
        }

        CheckStatement(node);
    }

    private void CheckLoop(Node body)
    {
        _loops++;
        CheckInner(body);
        _loops--;
    }

    private void CheckFor(Node node)
    {
        Enter();
        if (node.Kind == K.For)
        {
            if (node.A?.Kind == K.Var)
            {
                CheckVariables(node.A);
            }
            else
            {
                CheckIfAny(node.A);
            }

            CheckIfAny(node.B);
            CheckIfAny(node.C);
        }
        else
        {
            CheckForTarget(node);
        }

        CheckLoop(node.D!);
        Leave();
    }

    private void CheckForTarget(Node node)
    {
        var target = node.A!;
        if (node.Is(F.Async) && (node.Kind == K.ForIn || !Has(Allows.Await)))
        {
            throw Error("'await' can't be here.", node);
        }

        if (target.Kind != K.Var)
        {
            if (node.Kind == K.ForOf && FirstOf(target) is { Kind: K.Ident } first && first.End - first.Start == first.Text!.Length
                && (first.Text == "let" || first == target && first.Text == "async" && !node.Is(F.Async)))
            {
                throw Error($"'{first.Text}' can't be here.", first);
            }

            CheckTarget(target, canBePattern: true);
            CheckExpression(node.B!);
            return;
        }

        if (target.Items is not [var variable])
        {
            throw Error("Only one variable can be here.", target);
        }

        // Old scripts can have a value, which nobody sees.
        if (variable.B is not null && (node.Kind == K.ForOf || IsStrict || target.Text != "var" || variable.A!.Kind != K.Ident) || target.Text == "using" && node.Kind == K.ForIn)
        {
            throw Error("The variable can't have a value here.", variable);
        }

        CheckVariables(target, hasValue: false);
        CheckExpression(node.B!);
    }

    /// <summary>What an expression begins with.</summary>
    private static Node FirstOf(Node node)
    {
        while (node.Kind is K.Dot or K.Index or K.Call or K.Tagged or K.Binary or K.Conditional or K.Assign || node.Kind == K.Update && node.Is(F.Postfix))
        {
            node = node.A!;
        }

        return node;
    }

    private void CheckJump(Node node)
    {
        var isContinue = node.Kind == K.Continue;
        var isRight = node.Text is null ? _loops > 0 || !isContinue && _switches > 0 : false;
        for (var i = _labels.Count - 1; node.Text is not null && !isRight && i >= _firstLabel; i--)
        {
            isRight = _labels[i].Text == node.Text && (_labels[i].IsLoop || !isContinue);
        }

        if (!isRight)
        {
            throw Error(node.Text is null ? "There is nothing to jump to." : $"There is no '{node.Text}' to jump to.", node);
        }
    }

    private void CheckLabeled(Node node, bool isFunction)
    {
        var inner = node.A!;
        while (inner.Kind == K.Labeled)
        {
            inner = inner.A!;
        }

        if (node.Text != "arguments")
        {
            var isWritten = _source.AsSpan(node.Start).StartsWith(node.Text!);
            CheckName(new(K.Ident, node.Start) { Text = node.Text, End = isWritten ? node.Start + node.Text!.Length : node.A!.Start });
        }

        if (_labels.FindIndex(_firstLabel, l => l.Text == node.Text) >= 0)
        {
            throw Error($"There is a '{node.Text}' around this already.", node);
        }

        if (node.A!.Kind switch
            {
                K.Function => IsStrict || node.A.Is(F.Async | F.Generator),
                K.Var => node.A.Text != "var",
                K.Class or K.Import or K.ExportNamed or K.ExportDefault or K.ExportAll => true,
                _ => false,
            })
        {
            throw Error("A declaration can't have a label.", node.A);
        }

        _labels.Add((node.Text!, inner.Kind is K.For or K.ForIn or K.ForOf or K.While or K.DoWhile));
        CheckStatement(node.A, isFunction);
        _labels.RemoveAt(_labels.Count - 1);
    }

    private void CheckTry(Node node)
    {
        CheckBlock(node.A!);
        if (node.C is not null)
        {
            // The names in the block can't be the same as those that are caught.
            Enter();
            if (node.B is not null)
            {
                Bind(node.B, node.B.Kind == K.Ident ? Declared.Catch : Declared.Lexical);
            }

            CheckStatements(node.C.Items!, isFunction: false);
            Leave();
        }
        else if (node.D is null)
        {
            throw Error("'try' needs 'catch' or 'finally'.", node);
        }

        if (node.D is not null)
        {
            CheckBlock(node.D);
        }
    }

    private void CheckSwitch(Node node)
    {
        CheckExpression(node.A!);
        Enter();
        _switches++;
        var hasDefault = false;
        foreach (var item in node.Items!)
        {
            if (item.A is null && hasDefault)
            {
                throw Error("There is a 'default' already.", item);
            }

            hasDefault |= item.A is null;
            CheckIfAny(item.A);
            if (item.Items!.Find(s => s is { Kind: K.Var, Text: "using" }) is { } statement)
            {
                throw Error("'using' has to be in a block or a function.", statement);
            }

            CheckStatements(item.Items!, isFunction: false);
        }

        _switches--;
        Leave();
    }

    // Modules

    private void CheckModuleStatement(Node node)
    {
        if (_goal != Goal.Module || _depth > 0)
        {
            throw Error("'import' and 'export' can only be outermost in a module.", node);
        }

        for (var i = 0; node.D is not null && i < node.D.Items!.Count; i++)
        {
            if (node.D.Items.FindIndex(a => a.A?.Text == node.D.Items[i].A?.Text) < i)
            {
                throw Error("There is one with this name already.", node.D.Items[i]);
            }
        }

        switch (node.Kind)
        {
            case K.Import:
                foreach (var item in node.Items ?? [])
                {
                    if (!item.Is(F.TypeOnly))
                    {
                        Declare(item.A!, Declared.Lexical);
                    }
                }

                break;
            case K.ExportDefault when node.A!.Kind == K.Function && node.A.Is(F.Declaration):
                if (node.A.A is not null)
                {
                    Declare(node.A.A, Declared.Lexical);
                }

                CheckFunction(node.A);
                break;
            case K.ExportDefault when node.A!.Kind == K.Class && node.A.Is(F.Declaration):
                CheckClass(node.A, isDefault: true);
                break;
            case K.ExportDefault:
                CheckExpression(node.A!);
                break;
            case K.ExportNamed when node.A is not null:
                CheckStatement(node.A);
                break;
        }
    }

    /// <summary>The names that a module exports. All that is declared outermost is still known.</summary>
    private void CheckExports(List<Node> statements)
    {
        HashSet<string>? names = null;
        foreach (var node in statements)
        {
            switch (node.Kind)
            {
                case K.ExportDefault:
                    Export("default", node);
                    break;
                case K.ExportAll when node.A is not null:
                    Export(node.A.Text!, node);
                    break;
                case K.ExportNamed when node.A is { Kind: K.Var } variables:
                    foreach (var item in variables.Items!)
                    {
                        ExportNames(item.A!);
                    }

                    break;
                case K.ExportNamed when node.A?.A is { Kind: K.Ident } name && node.A.Kind != K.Enum:
                    Export(name.Text!, name);
                    break;
                case K.ExportNamed when node.Items is not null:
                    foreach (var item in node.Items)
                    {
                        if (item.Is(F.TypeOnly))
                        {
                            continue;
                        }

                        if (node.Text is null)
                        {
                            if (_source[item.A!.Start] is '"' or '\'' || Names.IsReserved(item.A.Text!))
                            {
                                throw Error($"'{item.A.Text}' can't be a name here.", item);
                            }

                            // In TypeScript it can be a type.
                            if (!_tree.Language.IsTypeScript && _names.GetValueOrDefault(item.A.Text!) is null)
                            {
                                throw Error($"'{item.A.Text}' isn't declared.", item);
                            }
                        }

                        Export(item.Text!, item);
                    }

                    break;
            }
        }

        void Export(string name, Node node)
        {
            if (!(names ??= []).Add(name))
            {
                throw Error($"'{name}' is exported already.", node);
            }
        }

        void ExportNames(Node target)
        {
            switch (target.Kind)
            {
                case K.Ident: Export(target.Text!, target); break;
                case K.AssignPattern or K.Rest: ExportNames(target.A!); break;
                case K.Property: ExportNames(target.B!); break;
                case K.ArrayPattern or K.ObjectPattern: target.Items!.ForEach(ExportNames); break;
            }
        }
    }

    // Functions and classes

    private void CheckFunctionStatement(Node node, bool isFunction)
    {
        if (node.A is null)
        {
            throw Error("The function needs a name.", node);
        }

        Declare(node.A, isFunction ? Declared.Function : _depth > 0 && !node.Is(F.Async | F.Generator) ? Declared.FunctionInBlock : Declared.Lexical);
        CheckFunction(node);
    }

    /// <param name="node">The function.</param>
    /// <param name="allows">What is allowed in it because of what it is, such as super in a method.</param>
    private void CheckFunction(Node node, Allows allows = Allows.None)
    {
        var (before, functionDepth, firstLabel, loops, switches) = (_allows, _functionDepth, _firstLabel, _loops, _switches);
        var (isArrow, isAwaitTaken) = (node.Is(F.Arrow), IsAwaitTaken);
        var hasBody = node.B!.Kind == K.Block;
        var isSimple = node.Items!.TrueForAll(p => p.Kind == K.Ident);
        var hasUseStrict = hasBody && HasUseStrict(node.B);
        if (hasUseStrict && !isSimple)
        {
            throw Error("A function with 'use strict' can only have simple parameters.", node);
        }

        var strict = hasUseStrict ? Allows.Strict : before & Allows.Strict;
        var inside = strict | (_goal == Goal.Module ? Allows.AwaitIsReserved : Allows.None) | (node.Is(F.Async) ? Allows.Await : Allows.None) | (node.Is(F.Generator) ? Allows.Yield : Allows.None);
        if (node.A is not null)
        {
            // Its own name.
            _allows = node.Is(F.Declaration) ? before | strict : inside;
            CheckBinding(node.A);
        }

        // An arrow function is a part of what is around it, except for await and yield. They can't be in the parameters of any function.
        inside |= isArrow ? before & (Allows.NewTarget | Allows.Super | Allows.SuperCall | Allows.NoArguments) : Allows.NewTarget | allows;
        var inParameters = inside & ~(Allows.Await | Allows.Yield)
            | (node.Is(F.Async) || isArrow && isAwaitTaken ? Allows.AwaitIsReserved : Allows.None)
            | (node.Is(F.Generator) || isArrow && (before & (Allows.Yield | Allows.YieldIsReserved)) != 0 ? Allows.YieldIsReserved : Allows.None);
        Enter();
        (_functionDepth, _firstLabel, _loops, _switches) = (_depth, _labels.Count, 0, 0);
        _allows = inParameters;
        var canRepeat = isSimple && !isArrow && !node.Is(F.Method) && strict == Allows.None;
        foreach (var parameter in node.Items)
        {
            if (parameter.Kind == K.Rest && parameter != node.Items[^1])
            {
                throw Error("'...' has to be last.", parameter);
            }

            if (canRepeat && _names.GetValueOrDefault(parameter.Text!)?.Depth == _depth)
            {
                continue;
            }

            Bind(parameter, Declared.Parameter);
        }

        _allows = inside | Allows.Return;
        if (hasBody)
        {
            CheckStatements(node.B.Items!, isFunction: true);
        }
        else
        {
            CheckExpression(node.B);
        }

        Leave();
        (_allows, _functionDepth, _firstLabel, _loops, _switches) = (before, functionDepth, firstLabel, loops, switches);
    }

    private void CheckClass(Node node, bool isDefault = false)
    {
        var (before, outer) = (_allows, _privates);
        _allows |= Allows.Strict;
        if (node.A is null)
        {
            if (node.Is(F.Declaration) && !isDefault)
            {
                throw Error("The class needs a name.", node);
            }
        }
        else if (node.Is(F.Declaration))
        {
            Declare(node.A, Declared.Lexical);
        }
        else
        {
            CheckBinding(node.A);
        }

        CheckIfAny(node.B);
        DeclarePrivates(node);
        var hasConstructor = false;
        foreach (var member in node.Items!)
        {
            CheckMember(member, node.B is not null, ref hasConstructor);
        }

        (_allows, _privates) = (before, outer);
    }

    private void DeclarePrivates(Node type)
    {
        Dictionary<string, Private>? names = null;
        foreach (var member in type.Items!)
        {
            if (member.A?.Kind != K.PrivateName)
            {
                continue;
            }

            var kind = (member.Is(F.Get) ? Private.Get : member.Is(F.Set) ? Private.Set : Private.Other) | (member.Is(F.Static) ? Private.Static : 0);
            ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(names ??= [], member.A.Text!, out var isKnown);
            // A getter and a setter can have the same name.
            if (isKnown && ((known | kind) & Private.Other | known & kind & (Private.Get | Private.Set) | (known ^ kind) & Private.Static) != 0 || member.A.Text == "#constructor")
            {
                throw member.A.Text == "#constructor" ? Error("A member can't be called #constructor.", member) : IsTwice(member.A);
            }

            known |= kind;
        }

        _privates = names is null ? _privates : new(names, _privates);
    }

    private void CheckPrivate(string name, Node node)
    {
        for (var privates = _privates; privates is not null; privates = privates.Outer)
        {
            if (privates.Names.ContainsKey(name))
            {
                return;
            }
        }

        throw Error($"No class around this has '{name}'.", node);
    }

    private void CheckMember(Node member, bool isDerived, ref bool hasConstructor)
    {
        var (before, functionDepth, firstLabel, loops, switches) = (_allows, _functionDepth, _firstLabel, _loops, _switches);
        if (member.A is null)
        {
            // static { }
            Enter();
            (_functionDepth, _firstLabel, _loops, _switches) = (_depth, _labels.Count, 0, 0);
            _allows = Allows.Strict | Allows.NewTarget | Allows.Super | Allows.NoArguments | Allows.AwaitIsReserved;
            CheckStatements(member.B!.Items!, isFunction: true);
            Leave();
            (_allows, _functionDepth, _firstLabel, _loops, _switches) = (before, functionDepth, firstLabel, loops, switches);
            return;
        }

        CheckKey(member);
        var name = member.Is(F.Computed) || member.A.Kind is not (K.Ident or K.String) ? null : member.A.Text;
        var isField = member.B?.Kind != K.Function || !member.Is(F.Method);
        var isConstructor = name == "constructor" && !member.Is(F.Static);
        if (name == "prototype" && member.Is(F.Static) || name == "constructor" && isField || isConstructor && (member.Is(F.Get | F.Set) || member.B!.Is(F.Async | F.Generator)))
        {
            throw Error($"This member can't be called {name}.", member);
        }

        if (!isField)
        {
            if (isConstructor && hasConstructor)
            {
                throw Error("The class has a constructor already.", member);
            }

            hasConstructor |= isConstructor;
            CheckMethod(member, Allows.Super | (isConstructor && isDerived ? Allows.SuperCall : Allows.None));
        }
        else if (member.B is not null)
        {
            _allows = Allows.Strict | Allows.NewTarget | Allows.Super | Allows.NoArguments | (IsAwaitTaken ? Allows.AwaitIsReserved : Allows.None);
            CheckExpression(member.B);
            _allows = before;
        }
    }

    /// <summary>A method of a class or an object.</summary>
    private void CheckMethod(Node member, Allows allows)
    {
        var parameters = member.B!.Items!;
        if (member.Is(F.Get) && parameters.Count > 0)
        {
            throw Error("A getter can't have parameters.", parameters[0]);
        }

        if (member.Is(F.Set) && (parameters is not [var parameter] || parameter.Kind == K.Rest))
        {
            throw Error("A setter has one parameter.", member);
        }

        CheckFunction(member.B, allows);
    }

    /// <summary>What a property or a member is called.</summary>
    private void CheckKey(Node member)
    {
        if (member.Is(F.Computed) || member.A!.Kind is K.String or K.Number)
        {
            CheckExpression(member.A!);
        }
    }

    // Expressions

    private void CheckIfAny(Node? node)
    {
        if (node is not null)
        {
            CheckExpression(node);
        }
    }

    private void CheckAll(List<Node> nodes)
    {
        foreach (var node in nodes)
        {
            CheckExpression(node);
        }
    }

    private void CheckExpression(Node node)
    {
        switch (node.Kind)
        {
            case K.Ident:
                CheckName(node);
                break;
            case K.String:
                if (IsStrict && _source.AsSpan(node.Start, node.End - node.Start).Contains('\\'))
                {
                    CheckEscapes(node);
                }

                break;
            case K.Number:
                if (IsStrict && node.Text is ['0', >= '0' and <= '9', ..])
                {
                    throw Error("A number can't begin with 0 in strict code. In octal it begins with 0o.", node);
                }

                break;
            case K.Regex:
                CheckFlags(node);
                break;
            case K.Template:
                if (_source.AsSpan(node.Start, node.End - node.Start).Contains('\\') && node.TextsOf(_source).Exists(t => Node.TryTextOf(t) is null))
                {
                    throw Error("There is an escape in the template that means nothing.", node);
                }

                CheckAll(node.Items!);
                break;
            case K.Tagged:
                CheckExpression(node.A!);
                CheckAll(node.B!.Items!);
                break;
            case K.Super:
                throw Error("'super' can only be before a member, or be called.", node);
            case K.PrivateName:
                throw Error($"'{node.Text}' can only be after a dot, or before 'in'.", node);
            case K.Object:
                CheckObject(node);
                break;
            case K.Unary:
                CheckExpression(node.A!);
                if (node.Text == "delete")
                {
                    CheckDelete(node.A!);
                }

                break;
            case K.Update:
                CheckTarget(node.A!, canBePattern: false);
                break;
            case K.Binary:
                CheckBinary(node);
                break;
            case K.Assign:
                if (node.Text is "&&=" or "||=" or "??=" && Inside(node.A!).Kind == K.Call)
                {
                    throw Error("This can't be changed.", node.A!);
                }

                CheckTarget(node.A!, canBePattern: node.Text == "=");
                CheckExpression(node.B!);
                break;
            case K.Call:
            case K.New:
                CheckCall(node);
                break;
            case K.Dot:
            case K.Index:
                CheckMemberOf(node);
                break;
            case K.Function:
                CheckFunction(node);
                break;
            case K.Class:
                CheckClass(node);
                break;
            case K.ImportMeta when _goal != Goal.Module:
                throw Error("'import.meta' can only be in a module.", node);
            case K.NewTarget when !Has(Allows.NewTarget):
                throw Error("'new.target' can only be in a function.", node);
            case K.Await:
                if (!Has(Allows.Await))
                {
                    throw Error("'await' can only be in an async function.", node);
                }

                CheckExpression(node.A!);
                break;
            case K.Yield:
                if (!Has(Allows.Yield))
                {
                    throw Error("'yield' can't be here.", node);
                }

                CheckIfAny(node.A);
                break;
            case K.Jsx:
                CheckIfAny(node.A?.Kind == K.JsxName ? null : node.A);
                CheckAll(node.B!.Items!);
                CheckAll(node.Items!);
                break;
            case K.Conditional:
                CheckExpression(node.A!);
                CheckExpression(node.B!);
                CheckExpression(node.C!);
                break;
            case K.Array:
            case K.Sequence:
                CheckAll(node.Items!);
                break;
            default:
                // Paren, Spread, As, ImportCall, and what is in JSX.
                CheckIfAny(node.A);
                CheckIfAny(node.B);
                break;
        }
    }

    private void CheckEscapes(Node node)
    {
        for (var i = node.Start; i < node.End - 1; i++)
        {
            if (_source[i] == '\\' && _source[++i] is >= '0' and <= '9' && (_source[i] != '0' || char.IsAsciiDigit(_source[i + 1])))
            {
                throw new SyntaxException("A number can't be after \\ in strict code. In hexadecimal it is after \\x.", _source, i - 1);
            }
        }
    }

    private void CheckFlags(Node node)
    {
        var flags = _source.AsSpan((_source.LastIndexOf('/', node.End - 1) + 1)..node.End);
        for (var i = 0; i < flags.Length; i++)
        {
            if (!"dgimsuvy".Contains(flags[i]) || flags[(i + 1)..].Contains(flags[i]) || flags[i] == 'v' && flags.Contains('u'))
            {
                throw Error($"The regular expression can't have the flags '{flags}'.", node);
            }
        }
    }

    private void CheckObject(Node node)
    {
        var hasPrototype = false;
        foreach (var item in node.Items!)
        {
            if (item.Kind != K.Property)
            {
                CheckExpression(item);
                continue;
            }

            CheckKey(item);
            if (item.A!.Kind == K.PrivateName)
            {
                throw Error($"'{item.A.Text}' can only be in a class.", item);
            }

            if (item.Is(F.Method))
            {
                CheckMethod(item, Allows.Super);
                continue;
            }

            if (item.Is(F.Shorthand))
            {
                if (item.B!.Kind == K.AssignPattern)
                {
                    throw Error("A property has ':' before its value.", item);
                }
            }
            else if (!item.Is(F.Computed) && item.A.Text == "__proto__")
            {
                if (hasPrototype)
                {
                    throw Error("The object has a '__proto__' already.", item);
                }

                hasPrototype = true;
            }

            CheckExpression(item.B!);
        }
    }

    private static Node Inside(Node node)
    {
        while (node.Kind is K.Paren or K.As)
        {
            node = node.A!;
        }

        return node;
    }

    private void CheckDelete(Node node)
    {
        node = Inside(node);
        if (node.Kind == K.Ident && IsStrict || node.Kind == K.Dot && node.Text![0] == '#')
        {
            throw Error($"'{node.Text}' can't be deleted.", node);
        }
    }

    private void CheckBinary(Node node)
    {
        var (left, right) = (node.A!, node.B!);
        switch (node.Text)
        {
            case "in" when left.Kind == K.PrivateName:
                CheckPrivate(left.Text!, left);
                CheckExpression(right);
                return;
            case "**" when left.Kind is K.Unary or K.Await:
                throw Error("This needs parentheses, since it isn't clear if '**' comes first or last.", left);
            case "??" when left is { Kind: K.Binary, Text: "||" or "&&" } || right is { Kind: K.Binary, Text: "||" or "&&" }:
            case "||" or "&&" when left is { Kind: K.Binary, Text: "??" } || right is { Kind: K.Binary, Text: "??" }:
                throw Error("'??' needs parentheses when it is together with '||' or '&&'.", node);
        }

        CheckExpression(left);
        CheckExpression(right);
    }

    private void CheckCall(Node node)
    {
        if (node.A!.Kind == K.Super && node.Kind == K.Call && !node.Is(F.Optional))
        {
            if (!Has(Allows.SuperCall))
            {
                throw Error("'super' can only be called in the constructor of a class that extends another.", node);
            }
        }
        else
        {
            CheckOptional(node);
            CheckExpression(node.A);
        }

        if (node.Kind == K.New && FirstOf(node.A) is { Kind: K.ImportCall } import)
        {
            throw Error("'import' can't be after 'new'.", import);
        }

        if (node.Items is not null)
        {
            CheckAll(node.Items);
        }
    }

    private void CheckMemberOf(Node node)
    {
        var isPrivate = node.Kind == K.Dot && node.Text![0] == '#';
        if (node.A!.Kind == K.Super)
        {
            if (!Has(Allows.Super) || isPrivate || node.Is(F.Optional))
            {
                throw Error("'super' can't be here.", node);
            }
        }
        else
        {
            CheckOptional(node);
            CheckExpression(node.A);
        }

        if (isPrivate)
        {
            CheckPrivate(node.Text!, node);
        }

        CheckIfAny(node.B);
    }

    private void CheckOptional(Node node)
    {
        if (node.Is(F.Optional) && node.A is { Kind: K.New, Items: null })
        {
            throw Error("'?.' can't be after 'new' without parentheses.", node);
        }
    }

    /// <summary>What is before =, or changes in another way.</summary>
    private void CheckTarget(Node node, bool canBePattern)
    {
        switch (node.Kind)
        {
            case K.Ident:
                CheckBinding(node);
                break;
            case K.Paren or K.As:
                CheckTarget(node.A!, canBePattern: false);
                break;
            case K.Dot or K.Index when !Parser.IsOptionalChain(node):
                CheckMemberOf(node);
                break;
            case K.Call when !IsStrict && !Parser.IsOptionalChain(node):
                // Old scripts have this in code that never runs. It is an error when it does.
                CheckExpression(node);
                break;
            case K.Array when canBePattern:
                foreach (var item in node.Items!)
                {
                    if (item.Kind == K.Spread)
                    {
                        if (item != node.Items[^1] || _source.AsSpan(item.End, node.End - item.End).TrimStart() is [',', ..])
                        {
                            throw Error("'...' has to be last.", item);
                        }

                        CheckTarget(item.A!, canBePattern: true);
                    }
                    else if (item.Kind != K.Hole)
                    {
                        CheckElement(item);
                    }
                }

                break;
            case K.Object when canBePattern:
                foreach (var item in node.Items!)
                {
                    if (item.Kind == K.Spread)
                    {
                        if (item != node.Items[^1] || _source.AsSpan(item.End, node.End - item.End).TrimStart() is [',', ..])
                        {
                            throw Error("'...' has to be last.", item);
                        }

                        CheckTarget(item.A!, canBePattern: false);
                        continue;
                    }

                    CheckKey(item);
                    if (item.A!.Kind == K.PrivateName || item.Is(F.Method))
                    {
                        throw Error("This can't be in a pattern.", item);
                    }

                    CheckElement(item.B!);
                }

                break;
            default:
                throw Error("This can't be changed.", node);
        }
    }

    /// <summary>A part of a pattern, which can have a value for when there is none.</summary>
    private void CheckElement(Node node)
    {
        if (node.Kind == K.AssignPattern || node is { Kind: K.Assign, Text: "=" })
        {
            CheckTarget(node.A!, canBePattern: node.Kind == K.Assign);
            CheckExpression(node.B!);
        }
        else
        {
            CheckTarget(node, canBePattern: true);
        }
    }
}
