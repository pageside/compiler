using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

/// <summary>A variable. It is in a local variable or an argument in .NET, or in an array if functions inside use it too.</summary>
internal sealed class Variable(string name, Block block)
{
    public readonly string Name = name;
    public readonly Block Block = block;

    /// <summary>Its place in the array with the variables of the block, when other functions use it.</summary>
    public int Slot;

    /// <summary>The number of the argument, or -1.</summary>
    public int Argument = -1;

    public LocalBuilder? Local;

    /// <summary>What it is given. Nothing is something unknown.</summary>
    public readonly List<Node?> Values = [];

    /// <summary>Where in the code it certainly has got a value.</summary>
    public readonly List<(int Start, int End)> Known = [];

    public readonly List<int> Uses = [];
    public bool IsVar, IsNumber;

    /// <summary>A name of a function expression, which is the function itself.</summary>
    public bool IsSelf;

    public bool IsShared => Slot > 0;
}

/// <summary>A place where names live.</summary>
internal sealed class Block(Block? parent, FunctionScope function)
{
    public readonly Block? Parent = parent;
    public readonly FunctionScope Function = function;
    public readonly Dictionary<string, Variable> Variables = [];
    public readonly List<Node> Functions = [];
    public int Shared;
    public LocalBuilder? Env;

    public Variable Declare(string name)
    {
        if (!Variables.TryGetValue(name, out var variable))
        {
            Variables[name] = variable = new(name, this);
        }

        return variable;
    }

    /// <summary>The closest block, from this one, that has shared variables.</summary>
    public Block? Closest()
    {
        var block = this;
        while (block is { Shared: 0 })
        {
            block = block.Parent;
        }

        return block;
    }
}

internal enum FunctionKind { Script, Function, Arrow, Fields }

internal sealed class FunctionScope
{
    public required FunctionScope? Parent { get; init; }
    public required FunctionKind Kind { get; init; }
    public required Node Node { get; init; }
    public Block Block = null!;
    public string Name = "";
    public bool IsStrict, IsClassConstructor, IsDerived, UsesNewTarget, UsesThis, UsesSuper, HasCalls;
    public readonly HashSet<Block> Outer = [];
    public MethodBuilder Method = null!;

    /// <summary>The fields that it gives values, when it is for the fields of a class.</summary>
    public List<Node> Members = [];

    /// <summary>Whether it is async or a generator, which can stop in the middle and go on later.</summary>
    public bool IsWaiting => Kind is FunctionKind.Function or FunctionKind.Arrow && Node.Is(F.Async | F.Generator);

    /// <summary>The function that this and arguments belong to.</summary>
    public FunctionScope Owner => Kind == FunctionKind.Arrow ? Parent!.Owner : this;
}

internal sealed class ClassScope
{
    public required Block Block { get; init; }
    public FunctionScope? Fields;
    public readonly Dictionary<Node, FunctionScope> StaticMembers = [];
}

/// <summary>Finds out which variable each name is, and which functions use it.</summary>
internal sealed class Binder
{
    public readonly List<FunctionScope> Functions = [];
    public readonly Dictionary<Node, FunctionScope> FunctionOf = [];
    public readonly Dictionary<Node, Block> BlockOf = [];
    public readonly Dictionary<Node, ClassScope> ClassOf = [];

    /// <summary>The variable for a name, or for this, super and new.target. What isn't here is global.</summary>
    public readonly Dictionary<Node, Variable> VariableOf = [];

    private readonly List<(Node Node, string Name, Block Block)> _uses = [];
    private FunctionScope _function = null!;
    private Block _block = null!;

    public static Binder Bind(Tree tree)
    {
        var binder = new Binder();
        var script = binder.Enter(tree.Program, FunctionKind.Script);
        script.IsStrict = IsStrict(tree.Program);
        binder.VisitStatements(tree.Program.Items!);
        binder.Resolve();
        return binder;
    }

    private FunctionScope Enter(Node node, FunctionKind kind)
    {
        var function = new FunctionScope { Parent = _function, Kind = kind, Node = node, IsStrict = _function?.IsStrict ?? false };
        function.Block = new(_block, function);
        Functions.Add(function);
        (_function, _block) = (function, function.Block);
        return function;
    }

    private void Leave(FunctionScope function, Block block) => (_function, _block) = (function, block);

    private static bool IsStrict(Node body)
    {
        foreach (var statement in body.Items!)
        {
            if (statement is not { Kind: K.ExprStmt, A: { Kind: K.String } text })
            {
                return false;
            }

            if (text.Text == "use strict")
            {
                return true;
            }
        }

        return false;
    }

    private void Resolve()
    {
        foreach (var (node, name, block) in _uses)
        {
            if (Find(name, block) is not { } variable)
            {
                continue;
            }

            VariableOf[node] = variable;
            variable.Uses.Add(node.Start);
            if (variable.Block.Function != block.Function)
            {
                Share(variable);
            }
        }

        // Every function between the variable and its use knows where the next one is, so only the use has to look for it.
        foreach (var (node, _, block) in _uses)
        {
            if (VariableOf.TryGetValue(node, out var variable) && variable.Block.Function != block.Function)
            {
                block.Function.Outer.Add(variable.Block);
            }
        }

        AddWrites();
        FindNumbers();
    }

    private static void Share(Variable variable)
    {
        if (!variable.IsShared)
        {
            variable.Slot = ++variable.Block.Shared;
        }
    }

    private static Variable? Find(string name, Block block)
    {
        for (var at = block; at is not null; at = at.Parent!)
        {
            if (at.Variables.TryGetValue(name, out var variable))
            {
                return variable;
            }

            if (name == "arguments" && at == at.Function.Block && at.Function.Kind is FunctionKind.Function)
            {
                return at.Declare(name);
            }
        }

        return null;
    }

    // Variables that always are numbers don't need a box.
    private void FindNumbers()
    {
        var candidates = VariableOf.Values.Distinct().Where(v => !v.IsShared && !v.IsSelf && v.Argument < 0 && v.Values.Count > 0 && !v.Values.Contains(null)
            && (!v.IsVar || v.Uses.TrueForAll(use => v.Known.Exists(k => k.Start <= use && use < k.End)))).ToHashSet();
        foreach (var variable in candidates)
        {
            variable.IsNumber = true;
        }

        for (var hasChanged = true; hasChanged;)
        {
            hasChanged = false;
            foreach (var variable in candidates)
            {
                if (variable.IsNumber && !variable.Values.TrueForAll(v => TypeOf(v!) is Kind.Number or Kind.Int))
                {
                    variable.IsNumber = false;
                    hasChanged = true;
                }
            }
        }
    }

    /// <summary>What kind of value an expression always gives.</summary>
    public Kind TypeOf(Node node)
    {
        switch (node.Kind)
        {
            case K.Paren or K.As:
                return TypeOf(node.A!);
            case K.Number:
                return Kind.Number;
            case K.String or K.Template:
                return Kind.Text;
            case K.True or K.False:
                return Kind.Bool;
            case K.Ident:
                return VariableOf.TryGetValue(node, out var variable) && variable.IsNumber ? Kind.Number : Kind.Any;
            case K.Unary:
                return node.Text switch { "!" or "delete" => Kind.Bool, "~" => Kind.Int, "+" or "-" => Kind.Number, "typeof" => Kind.Text, _ => Kind.Any };
            case K.Update:
                return Kind.Number;
            case K.Binary:
                switch (node.Text)
                {
                    case "-" or "*" or "/" or "%" or "**" or ">>>":
                        return Kind.Number;
                    case "|" or "&" or "^" or "<<" or ">>":
                        return Kind.Int;
                    case "==" or "!=" or "===" or "!==" or "<" or ">" or "<=" or ">=" or "in" or "instanceof":
                        return Kind.Bool;
                    case "+":
                        return IsNumeric(TypeOf(node.A!)) && IsNumeric(TypeOf(node.B!)) ? Kind.Number : Kind.Any;
                    case "&&" or "||":
                        return TypeOf(node.A!) == Kind.Bool && TypeOf(node.B!) == Kind.Bool ? Kind.Bool : Kind.Any;
                    default:
                        return Kind.Any;
                }

            case K.Assign:
                return node.Text switch
                {
                    "=" => node.A!.Kind is K.Ident && TypeOf(node.A!) == Kind.Number ? Kind.Number : Kind.Any,
                    "+=" => TypeOf(node.A!) == Kind.Number && IsNumeric(TypeOf(node.B!)) ? Kind.Number : Kind.Any,
                    "&&=" or "||=" or "??=" => Kind.Any,
                    _ => Kind.Number,
                };
            case K.Conditional:
                var (yes, no) = (TypeOf(node.B!), TypeOf(node.C!));
                return yes == no ? yes : IsNumeric(yes) && IsNumeric(no) ? Kind.Number : Kind.Any;
            case K.Sequence:
                return TypeOf(node.Items![^1]);
            default:
                return Kind.Any;
        }
    }

    private static bool IsNumeric(Kind kind) => kind is Kind.Number or Kind.Int;

    // Declarations

    private void VisitStatements(List<Node> statements)
    {
        foreach (var statement in statements)
        {
            Visit(statement);
        }
    }

    private Block Open(Node node)
    {
        var outer = _block;
        BlockOf[node] = _block = new(outer, _function);
        return outer;
    }

    private void Use(Node node, string name) => _uses.Add((node, name, _block));

    private Variable Declare(Node name, bool isVar)
    {
        var block = isVar ? _function.Block : _block;
        var variable = block.Declare(name.Text!);
        variable.IsVar |= isVar;
        _uses.Add((name, name.Text!, _block));
        return variable;
    }

    /// <summary>The names in a pattern, which can be variables that are declared or anything that = can change.</summary>
    private void VisitTarget(Node target, bool isDeclaration, bool isVar, Node? value)
    {
        switch (target.Kind)
        {
            case K.Ident:
                if (isDeclaration)
                {
                    Declare(target, isVar).Values.Add(value);
                }
                else
                {
                    Use(target, target.Text!);
                    _writes.Add((target, value));
                }

                break;
            case K.ObjectPattern or K.Object:
                foreach (var item in target.Items!)
                {
                    if (item.Kind is K.Rest or K.Spread)
                    {
                        VisitTarget(item.A!, isDeclaration, isVar, null);
                        continue;
                    }

                    if (item.Is(F.Computed))
                    {
                        Visit(item.A!);
                    }

                    VisitTarget(item.B!, isDeclaration, isVar, null);
                }

                break;
            case K.ArrayPattern or K.Array:
                foreach (var item in target.Items!)
                {
                    VisitTarget(item, isDeclaration, isVar, null);
                }

                break;
            case K.AssignPattern:
                VisitTarget(target.A!, isDeclaration, isVar, null);
                Visit(target.B!);
                break;
            case K.Assign when !isDeclaration:
                // [a = 1] = values, where the parser saw an array.
                VisitTarget(target.A!, isDeclaration, isVar, null);
                Visit(target.B!);
                break;
            case K.Rest or K.Spread:
                VisitTarget(target.A!, isDeclaration, isVar, null);
                break;
            case K.Paren:
                VisitTarget(target.A!, isDeclaration, isVar, value);
                break;
            case K.Hole:
                break;
            default:
                Visit(target);
                break;
        }
    }

    private readonly List<(Node Name, Node? Value)> _writes = [];

    private void VisitVar(Node node, int end)
    {
        var isVar = node.Text == "var";
        foreach (var declarator in node.Items!)
        {
            if (declarator.B is { } value)
            {
                Visit(value);
                Name(value, declarator.A!);
            }

            if (declarator.B is null && isVar)
            {
                // Without a value, var changes nothing.
                Declare(declarator.A!, isVar: true);
                continue;
            }

            VisitTarget(declarator.A!, isDeclaration: true, isVar, declarator.B);
            if (declarator is { A.Kind: K.Ident } && isVar)
            {
                _function.Block.Declare(declarator.A.Text!).Known.Add((declarator.Start, end));
            }
        }
    }

    /// <summary>Functions and classes without a name are called as what they are put in.</summary>
    public static void Name(Node value, Node target)
    {
        if (target.Kind is K.Ident && value is { Kind: K.Function or K.Class, A: null, Text: null })
        {
            value.Text = target.Text;
        }
    }

    private int _end = int.MaxValue;

    private void Visit(Node node)
    {
        Block outer;
        int end;
        switch (node.Kind)
        {
            case K.Block:
                outer = Open(node);
                end = _end;
                _end = node.End;
                VisitStatements(node.Items!);
                (_block, _end) = (outer, end);
                break;
            case K.Var:
                VisitVar(node, _end);
                break;
            case K.If or K.While or K.DoWhile or K.Labeled:
                // What is in there may never run.
                end = _end;
                _end = 0;
                VisitParts(node);
                _end = end;
                break;
            case K.For:
                outer = Open(node);
                if (node.A is { Kind: K.Var } declaration)
                {
                    VisitVar(declaration, node.End);
                }
                else if (node.A is not null)
                {
                    Visit(node.A);
                }

                foreach (var part in (ReadOnlySpan<Node?>)[node.B, node.C, node.D])
                {
                    if (part is not null)
                    {
                        Visit(part);
                    }
                }

                _block = outer;
                break;
            case K.ForIn or K.ForOf:
                Visit(node.B!);
                outer = Open(node);
                if (node.A is { Kind: K.Var } each)
                {
                    VisitTarget(each.Items![0].A!, isDeclaration: true, each.Text == "var", null);
                }
                else
                {
                    VisitTarget(node.A!, isDeclaration: false, isVar: false, null);
                }

                Visit(node.D!);
                _block = outer;
                break;
            case K.Try:
                Visit(node.A!);
                if (node.C is { } handler)
                {
                    outer = Open(handler);
                    if (node.B is { } parameter)
                    {
                        VisitTarget(parameter, isDeclaration: true, isVar: false, null);
                    }

                    end = _end;
                    _end = handler.End;
                    VisitStatements(handler.Items!);
                    (_block, _end) = (outer, end);
                }

                if (node.D is not null)
                {
                    Visit(node.D);
                }

                break;
            case K.Switch:
                Visit(node.A!);
                outer = Open(node);
                end = _end;
                // A case can be jumped over.
                _end = 0;
                foreach (var item in node.Items!)
                {
                    if (item.A is not null)
                    {
                        Visit(item.A);
                    }

                    VisitStatements(item.Items!);
                }

                (_block, _end) = (outer, end);
                break;
            case K.Function:
                if (node.Is(F.Declaration))
                {
                    if (node.A is not null)
                    {
                        Declare(node.A, isVar: false).Values.Add(null);
                    }

                    _block.Functions.Add(node);
                }

                VisitFunction(node, isClassConstructor: false, isDerived: false);
                break;
            case K.Class:
                VisitClass(node);
                break;
            case K.Ident:
                Use(node, node.Text!);
                break;
            case K.This:
                _function.UsesThis = true;
                _function.Owner.UsesThis = true;
                UseOfOwner(node, "this", _function.Owner.IsDerived);
                break;
            case K.Super:
                UseOfOwner(node, "super", false);
                _function.Owner.UsesSuper = true;
                _function.UsesThis = true;
                _function.Owner.UsesThis = true;
                break;
            case K.NewTarget:
                _function.Owner.UsesNewTarget = true;
                UseOfOwner(node, "new.target", true);
                break;
            case K.PrivateName:
                Use(node, "#" + node.Text!.TrimStart('#'));
                break;
            case K.Dot when node.Text!.StartsWith('#'):
                Visit(node.A!);
                Use(node, node.Text);
                break;
            case K.Dot when node.A!.Kind == K.Super:
                Visit(node.A);
                break;
            case K.Assign:
                if (node.Text == "=")
                {
                    VisitTarget(node.A!, isDeclaration: false, isVar: false, node.B);
                    Name(node.B!, node.A!);
                }
                else
                {
                    Visit(node.A!);
                    if (node.A!.Kind == K.Ident)
                    {
                        _writes.Add((node.A, node));
                    }
                }

                Visit(node.B!);
                break;
            case K.Update:
                Visit(node.A!);
                _writes.Add((node.A!, node));
                break;
            case K.Call or K.New or K.Tagged:
                _function.HasCalls = true;
                VisitParts(node);
                break;
            case K.Property:
                if (node.Is(F.Computed))
                {
                    Visit(node.A!);
                }

                if (node.B is { Kind: K.Function or K.Class } && !node.Is(F.Computed) && node.B.A is null)
                {
                    node.B.Text ??= node.A!.Text;
                }

                Visit(node.B!);
                break;
            default:
                VisitParts(node);
                break;
        }
    }

    private void VisitParts(Node node)
    {
        foreach (var part in (ReadOnlySpan<Node?>)[node.A, node.B, node.C, node.D])
        {
            if (part is not null)
            {
                Visit(part);
            }
        }

        if (node.Items is { } items)
        {
            VisitStatements(items);
        }
    }

    // Arrow functions use this, super and new.target of the function around them, as if they were variables.
    private void UseOfOwner(Node node, string name, bool isAlways)
    {
        var owner = _function.Owner;
        if (owner != _function || isAlways)
        {
            owner.Block.Declare(name);
            Use(node, name);
        }
    }

    private FunctionScope VisitFunction(Node node, bool isClassConstructor, bool isDerived)
    {
        var (function, block, end) = (_function, _block, _end);
        _end = node.End;
        var scope = Enter(node, node.Is(F.Arrow) ? FunctionKind.Arrow : FunctionKind.Function);
        FunctionOf[node] = scope;
        (scope.IsClassConstructor, scope.IsDerived, scope.UsesNewTarget) = (isClassConstructor, isDerived, isClassConstructor);
        scope.IsStrict |= node.B!.Kind == K.Block && IsStrict(node.B);
        scope.Name = node.A?.Text ?? node.Text ?? "";
        if (isClassConstructor)
        {
            scope.Block.Declare("new.target");
            _uses.Add((node, "new.target", scope.Block));
        }

        if (isDerived)
        {
            scope.Block.Declare("this");
        }

        if (node.A is not null && !node.Is(F.Declaration))
        {
            var self = scope.Block.Declare(node.A.Text!);
            self.IsSelf = true;
        }

        for (var i = 0; i < node.Items!.Count; i++)
        {
            var parameter = node.Items[i];
            VisitTarget(parameter, isDeclaration: true, isVar: true, null);
            var name = parameter.Kind == K.AssignPattern ? parameter.A! : parameter;
            if (name.Kind == K.Ident)
            {
                var variable = scope.Block.Variables[name.Text!];
                variable.IsSelf = false;
                // Arguments are gone when a function goes on after it has waited.
                variable.Argument = scope.IsWaiting ? -1 : i;
            }
        }

        if (node.B.Kind == K.Block)
        {
            VisitStatements(node.B.Items!);
        }
        else
        {
            Visit(node.B);
        }

        foreach (var variable in scope.Block.Variables.Values)
        {
            variable.IsSelf &= variable.Values.Count == 0;
        }

        Leave(function, block);
        _end = end;
        return scope;
    }

    private void VisitClass(Node node)
    {
        if (node.A is not null && node.Is(F.Declaration))
        {
            Declare(node.A, isVar: false).Values.Add(null);
        }

        var outer = Open(node);
        var scope = ClassOf[node] = new() { Block = _block };
        var isStrict = _function.IsStrict;
        _function.IsStrict = true;
        if (node.A is not null)
        {
            _block.Declare(node.A.Text!);
        }

        foreach (var member in node.Items!)
        {
            if (member.A is { Kind: K.PrivateName })
            {
                _block.Declare("#" + member.A.Text!.TrimStart('#'));
            }
        }

        if (node.B is not null)
        {
            Visit(node.B);
        }

        var fields = node.Items.Where(m => !m.Is(F.Method | F.Static)).ToList();
        foreach (var member in node.Items)
        {
            if (member.Is(F.Computed))
            {
                Visit(member.A!);
                if (!member.Is(F.Method))
                {
                    // The name of a field is worked out once, but used each time.
                    _block.Declare($"[{member.Start}]");
                }
            }
            else if (member.A is { Kind: K.PrivateName })
            {
                Use(member.A, "#" + member.A.Text!.TrimStart('#'));
            }

            if (member.Is(F.Method))
            {
                var isConstructor = IsConstructor(member);
                member.B!.Text ??= isConstructor ? node.A?.Text ?? node.Text ?? "" : member.Is(F.Computed) ? null : member.A!.Text;
                VisitFunction(member.B, isConstructor, isConstructor && node.B is not null);
            }
            else if (member.Is(F.Static))
            {
                scope.StaticMembers[member] = VisitFields([member], member);
            }
        }

        if (fields.Count > 0)
        {
            scope.Fields = VisitFields(fields, node);
        }

        _function.IsStrict = isStrict;
        _block = outer;
    }

    public static bool IsConstructor(Node member) => member.Is(F.Method) && !member.Is(F.Static | F.Computed) && member.A is { Kind: not K.PrivateName, Text: "constructor" };

    private FunctionScope VisitFields(List<Node> members, Node node)
    {
        var (function, block, end) = (_function, _block, _end);
        var scope = Enter(node, FunctionKind.Fields);
        scope.IsStrict = true;
        scope.Members = members;
        foreach (var member in members)
        {
            if (member.A is null)
            {
                // static { }
                VisitStatements(member.B!.Items!);
                continue;
            }

            if (member.Is(F.Computed) || member.A.Kind == K.PrivateName)
            {
                _uses.Add((member, member.Is(F.Computed) ? $"[{member.Start}]" : "#" + member.A.Text!.TrimStart('#'), _block));
            }

            if (member.B is not null)
            {
                Name(member.B, new(K.Ident, 0) { Text = member.Is(F.Computed) ? "" : member.A.Text });
                Visit(member.B);
            }
        }

        Leave(function, block);
        _end = end;
        return scope;
    }

    // What the variables are given after they are declared.
    private void AddWrites()
    {
        foreach (var (name, value) in _writes)
        {
            if (VariableOf.TryGetValue(name, out var variable))
            {
                variable.Values.Add(value);
                variable.IsSelf = false;
            }
        }
    }
}

/// <summary>What is on the stack in .NET.</summary>
internal enum Kind { Any, Number, Int, Bool, Text }
