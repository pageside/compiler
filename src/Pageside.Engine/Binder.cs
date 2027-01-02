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

    /// <summary>Where it is read.</summary>
    public readonly List<int> Uses = [];
    public bool IsVar, IsNumber;

    /// <summary>Whether it is a number that only the lowest 32 bits are ever looked at of, so that it can be an int.</summary>
    public bool IsInt;

    /// <summary>Between which numbers it is, if it always is a whole number and never -0. Then it is a long.</summary>
    public (long Min, long Max)? Range;

    /// <summary>Whether it is declared with let, but without a value.</summary>
    public bool IsEmpty;

    /// <summary>Whether it seems to be a number most of the time, but can be something else.</summary>
    public bool IsMostlyNumber;

    /// <summary>Whether it has a text that more is added to, which can grow as long as nobody else has it.</summary>
    public bool IsGrowing;

    /// <summary>What is on the stack in .NET when it is loaded.</summary>
    public Kind Kind => IsInt ? Kind.Int : Range is not null ? Kind.Long : IsNumber ? Kind.Number : IsMostlyNumber ? Kind.Value : Kind.Any;

    /// <summary>Whether it is let, const, a class or a parameter with others beside it, which can't be used before it has got its value.</summary>
    public bool IsLexical;

    public bool IsConst, IsParameter;

    /// <summary>Whether it is what catch (a) gets. Only for that, var can have the same name.</summary>
    public bool IsCaught;

    /// <summary>Whether some code that uses it may run too early, so that it has to be checked.</summary>
    public bool NeedsCheck;

    /// <summary>Where in the code it has got its value. In a switch, that is only so to the end of the case.</summary>
    public int ReadyFrom, ReadyTo = int.MaxValue;

    /// <summary>What it is given. That comes after its name, but runs before it has a value.</summary>
    public (int Start, int End) Given;

    /// <summary>The class, if it is the name of one as it is seen from inside.</summary>
    public Node? Class;

    /// <summary>A name of a function expression, which is the function itself.</summary>
    public bool IsSelf;

    /// <summary>The function that it has whenever it has a value, if it only gets one and that can be called directly.</summary>
    public FunctionScope? Function;

    public bool IsShared => Slot > 0;

    /// <summary>For a parameter that changes, the variable with what follows it, which a script can't change.</summary>
    public Variable? Arguments;

    /// <summary>Which of the parameters it is. If two have the same name, it is the last one.</summary>
    public int Position = -1;
}

/// <summary>A place where names live.</summary>
internal sealed class Block(Block? parent, FunctionScope function, int start)
{
    public readonly Block? Parent = parent;
    public readonly FunctionScope Function = function;
    public readonly int Start = start;
    public readonly Dictionary<string, Variable> Variables = [];
    public readonly List<Node> Functions = [];
    public int Shared;
    public LocalBuilder? Env;

    /// <summary>A variable with an object that is asked for names before the blocks around it are: the one that with has, or the one with what eval has declared.</summary>
    public Variable? Names;

    /// <summary>Where the case ends, while a switch is gone through. The other cases can't know if this one has run.</summary>
    public int CaseEnd = int.MaxValue;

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

/// <summary>Eval is code that is run by eval in a function. It sees what is around that place.</summary>
internal enum FunctionKind { Script, Function, Arrow, Fields, Eval }

internal sealed class FunctionScope
{
    public required FunctionScope? Parent { get; init; }
    public required FunctionKind Kind { get; init; }
    public required Node Node { get; init; }
    public Block Block = null!;

    /// <summary>Where var puts its variables. It is another block than that of the parameters if there are functions among them.</summary>
    public Block VarBlock = null!;

    public string Name = "";
    public bool IsStrict, IsClassConstructor, IsDerived, UsesNewTarget, UsesThis, UsesSuper, HasCalls;

    /// <summary>Whether there is something in it that errors usually come from, so that it has to tell where it is.</summary>
    public bool CanFail;

    /// <summary>Where all of what the script says that it is begins and ends. For a method that is from its name, and for a constructor it is the class.</summary>
    public (int Start, int End) Written { get => field == default ? (Node.Start, Node.End) : field; set; }

    /// <summary>Whether it has arguments that can change the parameters.</summary>
    public bool MapsArguments;

    /// <summary>Whether it goes through an iterator in the middle of an expression, and has to put away what is on the stack.</summary>
    public bool HasLongPatterns;

    /// <summary>Where in the code it is made. Those that are declared are made at the start of the block.</summary>
    public int Created;

    /// <summary>The class that it is a method of, or gives fields to.</summary>
    public Node? Class;
    public readonly HashSet<Block> Outer = [];
    public MethodBuilder Method = null!;

    /// <summary>Which of the functions in the script it is.</summary>
    public int Index;

    /// <summary>
    /// The method with the code, when some of the calls are known to be of this function. It has an argument for each parameter, and Method only calls it.
    /// </summary>
    public MethodBuilder? Direct;

    /// <summary>Whether it is called directly, and if that can happen before the variable has got it.</summary>
    public bool IsDirect, MayBeMissing;

    /// <summary>The fields that it gives values, when it is for the fields of a class.</summary>
    public List<Node> Members = [];

    /// <summary>Whether it is async or a generator, which can stop in the middle and go on later.</summary>
    public bool IsWaiting => Kind is FunctionKind.Function or FunctionKind.Arrow && Node.Is(F.Async | F.Generator);

    /// <summary>The function that this and arguments belong to.</summary>
    public FunctionScope Owner => Kind is FunctionKind.Arrow or FunctionKind.Eval ? Parent!.Owner : this;

    /// <summary>Whether super can be used in it.</summary>
    public bool HasSuper => Kind == FunctionKind.Fields || IsClassConstructor || Kind == FunctionKind.Function && Node.Is(F.Method);

    /// <summary>Whether what it declares with var belongs to the function around it, as in eval in code that isn't strict.</summary>
    public bool IsOpen => VarBlock.Function != this;
}

internal sealed class ClassScope
{
    public required Block Block { get; init; }
    public FunctionScope? Fields;
    public readonly Dictionary<Node, FunctionScope> StaticMembers = [];
}

/// <summary>Finds out which variable each name is, and which functions use it.</summary>
internal sealed partial class Binder
{
    public readonly List<FunctionScope> Functions = [];
    public readonly Dictionary<Node, FunctionScope> FunctionOf = [];
    public readonly Dictionary<Node, Block> BlockOf = [];
    public readonly Dictionary<Node, ClassScope> ClassOf = [];

    /// <summary>The variable for a name, or for this, super and new.target. What isn't here is global.</summary>
    public readonly Dictionary<Node, Variable> VariableOf = [];

    /// <summary>The names that may be used before they have got a value.</summary>
    public readonly HashSet<Node> Unsafe = [];

    /// <summary>The names of constants, where something else is given to them.</summary>
    public readonly HashSet<Node> Constants = [];

    /// <summary>The calls where it is known which function it is.</summary>
    public readonly Dictionary<Node, FunctionScope> DirectCalls = [];

    /// <summary>What a script has outermost that other scripts see. The variables of let, const and classes are in the same order in the array of the block.</summary>
    public readonly Dictionary<string, Outermost> Globals = [];

    /// <summary>In old scripts, a function in a block also is a var. It gets the function where that is declared.</summary>
    public readonly Dictionary<Node, Variable> VarOf = [];

    /// <summary>The objects that may have a name, in the order that they are asked. The variable is used when none of them has it.</summary>
    public readonly Dictionary<Node, List<Variable>> NamesOf = [];

    /// <summary>The calls of eval that see the variables around them, and whether the code there is strict.</summary>
    public readonly Dictionary<Node, bool> Evals = [];

    /// <summary>What eval declares for the function around it. Those without a place are put in an object, or on the global object.</summary>
    public readonly Dictionary<string, Variable> Hoisted = [];

    /// <summary>Whether an operator can be given a BigInt. Then what it gives isn't always a number.</summary>
    public bool UsesBigInt { get; private set; }

    private readonly List<(Node Node, string Name, Block Block)> _uses = [];
    private readonly HashSet<Node> _declared = [];
    private readonly List<Node> _calls = [];

    /// <summary>Functions that are declared without a block after if or else.</summary>
    private readonly HashSet<Node> _alone = [];
    private readonly List<(Node Node, Block Block)> _blockFunctions = [];
    private readonly string _source;
    private readonly Node _program;
    private readonly bool _isGlobal, _isShared;

    /// <summary>Whether there is a with or an eval in the code or around it, which is the only time that names can be in objects.</summary>
    private bool _hasNames;
    private readonly bool _mayHaveEval;
    private readonly List<(Node Node, Block Block)> _evals = [];
    private FunctionScope _function = null!;
    private Block _block = null!;

    private Binder(Tree tree, Globals globals)
    {
        (_source, _program) = (tree.Source, tree.Program);
        _mayHaveEval = _source.Contains("eval", StringComparison.Ordinal);
        _isGlobal = globals == Engine.Globals.All || globals == Engine.Globals.UnlessStrict && !IsStrict(tree.Program);
        _isShared = globals == Engine.Globals.All;
        // Another script can give it one too, unless it is alone.
        UsesBigInt = globals != Engine.Globals.None || _source.Contains("BigInt", StringComparison.Ordinal) || BigIntLiteral().IsMatch(_source);
    }

    // It can be in a text or a comment too. Then the code only gets a little slower.
    [System.Text.RegularExpressions.GeneratedRegex(@"\b\d[\da-fA-FxXoO_]*n\b")]
    private static partial System.Text.RegularExpressions.Regex BigIntLiteral();

    private SyntaxException Error(string message, Node node) => new(message, _source, node.Start);

    /// <param name="tree">The script.</param>
    /// <param name="globals">Whether var and functions at the top are put on the global object, where other scripts find them.</param>
    public static Binder Bind(Tree tree, Globals globals)
    {
        var binder = new Binder(tree, globals);
        var script = binder.Enter(tree.Program, FunctionKind.Script);
        script.IsStrict = binder.IsStrict(tree.Program);
        binder.VisitStatements(tree.Program.Items!);
        binder.Resolve();
        return binder;
    }

    /// <param name="tree">What eval was given.</param>
    /// <param name="around">The blocks around the place where it was.</param>
    public static Binder BindEval(Tree tree, Block around)
    {
        var binder = new Binder(tree, Engine.Globals.All) { _function = around.Function, _block = around, _hasNames = true };
        var function = binder.Enter(tree.Program, FunctionKind.Eval);
        function.IsStrict |= binder.IsStrict(tree.Program);
        if (!function.IsStrict)
        {
            function.VarBlock = VarBlockAround(around);
        }

        binder.VisitStatements(tree.Program.Items!);
        binder.Resolve();
        return binder;
    }

    /// <summary>Where the variables are put that eval in a block declares with var, if the code isn't strict.</summary>
    public static Block VarBlockAround(Block block)
    {
        // In default values, it is the block with the parameters.
        while (block.Function.IsOpen || block != block.Function.VarBlock && block != block.Function.Block)
        {
            block = block.Parent!;
        }

        return block;
    }

    /// <summary>What the objects with names are called as variables.</summary>
    public const string NamesOfWith = "with()", NamesOfEval = "eval()";

    /// <summary>What arguments is called when a parameter needs it. The one that scripts see can be given something else.</summary>
    public const string ArgumentsOfFunction = "arguments()";

    private FunctionScope Enter(Node node, FunctionKind kind)
    {
        var function = new FunctionScope { Parent = _function, Kind = kind, Node = node, IsStrict = _function?.IsStrict ?? false };
        function.Block = function.VarBlock = new(_block, function, node.Start);
        function.Created = node.Is(F.Declaration) && kind == FunctionKind.Function ? _block.Start : node.Start;
        Functions.Add(function);
        (_function, _block) = (function, function.Block);
        return function;
    }

    private void Leave(FunctionScope function, Block block) => (_function, _block) = (function, block);

    private bool IsStrict(Node body)
    {
        foreach (var statement in body.Items!)
        {
            if (statement is not { Kind: K.ExprStmt, A: { Kind: K.String } text })
            {
                return false;
            }

            if (_source.AsSpan(text.Start + 1, text.End - text.Start - 2) is "use strict")
            {
                return true;
            }
        }

        return false;
    }

    private void Resolve()
    {
        if (_isShared && Functions[0].Kind == FunctionKind.Script)
        {
            ShareOutermost(Functions[0].Block);
        }

        foreach (var (node, block) in _blockFunctions)
        {
            AddVarOf(node, block);
        }

        UsesBigInt |= _evals.Count > 0;
        foreach (var (node, block) in _evals)
        {
            OpenToEval(block, Evals[node]);
        }

        foreach (var (node, name, block) in _uses)
        {
            var names = _hasNames && node.Kind == K.Ident ? new List<Variable>() : null;
            var found = Find(name, block, names);
            if (names is { Count: > 0 })
            {
                NamesOf[node] = names;
                block.Function.CanFail = true;
                names.ForEach(variable => UseFrom(variable, block.Function));
                if (found is not null)
                {
                    // Nobody knows if it is this one, so it has to be an object.
                    Share(found);
                }
            }

            if (found is not { } variable)
            {
                if (name[0] == '#')
                {
                    throw Error($"Private field '{name}' must be declared in an enclosing class.", node);
                }

                block.Function.CanFail |= name is not ("undefined" or "NaN" or "Infinity");
                continue;
            }

            VariableOf[node] = variable;
            if ((variable.IsVar || variable.IsEmpty) && !_declared.Contains(node) && !_isOnlyGiven.Contains(node))
            {
                variable.Uses.Add(node.Start);
            }

            if (variable.IsLexical && !_declared.Contains(node) && !IsReady(variable, node, block.Function))
            {
                Unsafe.Add(node);
                variable.NeedsCheck = block.Function.CanFail = true;
                // What tells that it isn't ready has to be stored first.
                variable.Argument = -1;
            }

            UseFrom(variable, block.Function);
            if (name == "arguments" && !_reads.Contains(node))
            {
                _escaping.Add(variable);
            }
        }

        AddWrites();
        FindArguments();
        FindFunctions();
        FindNumbers();
    }

    private void AddGlobal(string name, Outermost kind) => Globals[name] = Globals.TryGetValue(name, out var before) && before > kind ? before : kind;

    // Other scripts can use what the script has outermost with let, const and class, and change what isn't const.
    private void ShareOutermost(Block block)
    {
        foreach (var variable in block.Variables.Values.Where(v => v.IsLexical))
        {
            Share(variable);
            variable.NeedsCheck = true;
            if (!variable.IsConst)
            {
                variable.Values.Add(null);
            }

            Globals.Add(variable.Name, variable.IsConst ? Outermost.Const : Outermost.Let);
        }
    }

    // Every function between the variable and its use knows where the next one is, so only the use has to look for it.
    private static void UseFrom(Variable variable, FunctionScope function)
    {
        if (variable.Block.Function != function)
        {
            Share(variable);
            function.Outer.Add(variable.Block);
        }
    }

    // Eval can use and change everything that can be seen from where it is.
    private void OpenToEval(Block block, bool isStrict)
    {
        if (!isStrict && VarBlockAround(block) is { Function.Kind: not FunctionKind.Script } around)
        {
            Share(around.Names ??= around.Declare(NamesOfEval));
        }

        if (block.Function.Owner is { Kind: FunctionKind.Function } owner)
        {
            var arguments = owner.Block.Declare("arguments");
            Share(arguments);
            _escaping.Add(arguments);
        }

        for (var at = block; at is not null && _opened.Add(at); at = at.Parent)
        {
            foreach (var variable in at.Variables.Values)
            {
                Share(variable);
                variable.Values.Add(null);
                if (variable.IsLexical)
                {
                    (variable.NeedsCheck, variable.Argument) = (true, -1);
                }
            }
        }
    }

    private readonly HashSet<Block> _opened = [];

    // Whether it certainly has a value where it is used.
    private static bool IsReady(Variable variable, Node use, FunctionScope function)
    {
        var (from, inner) = (use.Start, (FunctionScope?)null);
        for (; function != variable.Block.Function; function = function.Parent!)
        {
            // What a function uses is ready if it was that when the function was made.
            (from, inner) = (function.Created, function);
        }

        return variable.Class is { } type ? inner?.Class == type
            : from >= variable.ReadyFrom && from <= variable.ReadyTo && !(from >= variable.Given.Start && from < variable.Given.End);
    }

    private void AddVarOf(Node node, Block block)
    {
        var name = node.A!.Text!;
        var function = block.Function;
        for (var at = block.Parent!; ; at = at.Parent!)
        {
            // What a block inside of the function has can only be of its own, so there it isn't var.
            if (at.Variables.TryGetValue(name, out var other) && (at != function.VarBlock && at != function.Block || other.IsLexical || other.IsParameter && !function.IsOpen) && !other.IsCaught)
            {
                return;
            }

            if (at == function.VarBlock)
            {
                break;
            }
        }

        if (function.IsOpen)
        {
            VarOf[node] = Hoist(name, Outermost.Old);
            return;
        }

        if (function.VarBlock != function.Block && function.Block.Variables.ContainsKey(name))
        {
            return;
        }

        if (_isGlobal && function.Kind == FunctionKind.Script)
        {
            Globals.TryAdd(name, Outermost.Old);
            VarOf[node] = new(name, block);
            return;
        }

        var variable = VarOf[node] = function.VarBlock.Declare(name);
        variable.IsVar = true;
        variable.Values.Add(null);
    }

    // What eval declares for the function around it. If there is no such variable yet, it is put in the object for that.
    private Variable Hoist(string name, Outermost kind)
    {
        var (function, block) = (Functions[0], Functions[0].VarBlock);
        if (!Hoisted.TryGetValue(name, out var variable))
        {
            Hoisted[name] = variable = block.Variables.TryGetValue(name, out var known) && !known.IsSelf ? known : new(name, block);
        }

        if (!variable.IsShared && block.Function.Kind == FunctionKind.Script)
        {
            AddGlobal(name, kind);
        }
        else
        {
            function.Outer.Add(block);
        }

        return variable;
    }

    // Eval can't declare something with var where let has declared it, between there and the function.
    private void CheckHoisted(Node name)
    {
        for (var at = _function.Block.Parent!; ; at = at.Parent!)
        {
            if (at.Variables.TryGetValue(name.Text!, out var other) && !other.IsCaught && !other.IsSelf
                && (at != _function.VarBlock || other.IsLexical || at != at.Function.VarBlock))
            {
                throw Error($"'{name.Text}' is declared already.", name);
            }

            if (at == _function.VarBlock)
            {
                return;
            }
        }
    }

    private static void Share(Variable variable)
    {
        if (!variable.IsShared)
        {
            variable.Slot = ++variable.Block.Shared;
        }
    }

    /// <param name="name">What to look for.</param>
    /// <param name="block">Where it is used.</param>
    /// <param name="names">Gets the objects on the way that may have it instead.</param>
    private static Variable? Find(string name, Block block, List<Variable>? names)
    {
        for (var at = block; at is not null; at = at.Parent!)
        {
            if (at.Variables.TryGetValue(name, out var variable) && !variable.IsSelf)
            {
                return variable;
            }

            if (name == "arguments" && at == at.Function.Block && at.Function.Kind is FunctionKind.Function)
            {
                return at.Declare(name);
            }

            if (at.Names is not null)
            {
                names?.Add(at.Names);
            }

            if (variable is not null)
            {
                return variable;
            }
        }

        return null;
    }

    // In code that isn't strict, arguments[0] is the same as the first parameter. It costs something to make it so, and it is nearly always only read.
    private void FindArguments()
    {
        foreach (var function in Functions)
        {
            if (function is not { Kind: FunctionKind.Function, IsStrict: false, Node.Items: { Count: > 0 } parameters } || !parameters.TrueForAll(p => p.Kind == K.Ident)
                || !function.Block.Variables.TryGetValue("arguments", out var arguments) || arguments.IsParameter)
            {
                continue;
            }

            function.MapsArguments = _escaping.Contains(arguments);
            foreach (var positions in parameters.Select((p, i) => (Variable: VariableOf[p], Position: i)).GroupBy(p => p.Variable, p => p.Position))
            {
                var variable = positions.Key;
                variable.Position = positions.Max();
                if (function.MapsArguments)
                {
                    Share(variable);
                }

                if (variable.Values.Count > positions.Count())
                {
                    variable.Arguments = function.Block.Declare(ArgumentsOfFunction);
                    if (variable.IsShared)
                    {
                        Share(variable.Arguments);
                    }
                }
            }
        }
    }

    /// <summary>Where arguments is only read, and the variables with arguments that something else can happen to.</summary>
    private readonly HashSet<Node> _reads = [];
    private readonly HashSet<Variable> _escaping = [];

    // Called for what has the name, before that is visited itself.
    private void AddRead(Node? node, bool isRead = true)
    {
        if (node is not null && Unwrap(node) is { Kind: K.Ident, Text: "arguments" } name && (!isRead || !_changes.Contains(name)))
        {
            (isRead ? _reads : _changes).Add(name);
        }
    }

    private readonly HashSet<Node> _changes = [];

    // Whether something that is called doesn't change what it is given, as far as anybody can tell from its name.
    private static bool IsReader(Node call, int place) => Unwrap(call.A!) is { Kind: K.Dot } method && (method.Text switch
    {
        "apply" => place == 1,
        "call" => place == 0 && Unwrap(method.A!) is { Kind: K.Dot, Text: "slice" or "concat" or "map" or "filter" or "forEach" or "some" or "every" or "indexOf" or "join" or "reduce" or "toString" or "hasOwnProperty" },
        "from" or "isArray" => place == 0 && Unwrap(method.A!) is { Kind: K.Ident, Text: "Array" },
        "keys" or "values" => place == 0 && Unwrap(method.A!) is { Kind: K.Ident, Text: "Object" },
        _ => false,
    });

    private void FindReads(Node node)
    {
        switch (node.Kind)
        {
            case K.Call or K.Tagged:
                if (Unwrap(node.A!) is { Kind: K.Dot or K.Index } callee)
                {
                    // It gets arguments as this.
                    AddRead(callee.A, isRead: false);
                }

                for (var i = 0; node.Kind == K.Call && i < node.Items!.Count; i++)
                {
                    if (IsReader(node, i))
                    {
                        AddRead(node.Items[i]);
                    }
                }

                break;
            case K.Update or K.Assign or K.Unary when node.Kind != K.Unary || node.Text == "delete":
                AddRead(Unwrap(node.A!) is { Kind: K.Index } target ? target.A : null, isRead: false);
                break;
            case K.Dot or K.Index or K.Spread or K.Unary:
                AddRead(node.A);
                break;
            case K.ForIn or K.ForOf:
                AddRead(node.B);
                break;
        }
    }

    // Most names that are called are of functions that never change.
    private void FindFunctions()
    {
        foreach (var variable in VariableOf.Values.Distinct())
        {
            var node = variable.IsSelf ? variable.Block.Function.Node : variable.Values is [{ } only] ? Unwrap(only) : null;
            if (node is { Kind: K.Function } && FunctionOf.TryGetValue(node, out var function) && CanBeDirect(function))
            {
                variable.Function = function;
            }
        }

        foreach (var call in _calls)
        {
            if (VariableOf.TryGetValue(Unwrap(call.A!), out var variable) && variable.Function is { } function && !NamesOf.ContainsKey(Unwrap(call.A!)))
            {
                DirectCalls[call] = function;
                function.IsDirect = true;
                function.MayBeMissing |= variable.IsVar;
            }
        }
    }

    // One that wants to know how it was called has to be given all of that.
    private static bool CanBeDirect(FunctionScope function) =>
        function is { Kind: FunctionKind.Function or FunctionKind.Arrow, IsWaiting: false, IsClassConstructor: false, UsesNewTarget: false } && !function.Node.Is(F.Method)
        && function.Node.Items!.Count <= 16 && !function.Node.Items.Exists(p => p.Kind == K.Rest) && !function.Block.Variables.ContainsKey("arguments");

    // What sums are, when all numbers have been found. A long one is asked about once for each part of it.
    private Dictionary<Node, Kind>? _sums;

    // Variables that always are numbers don't need a box.
    private void FindNumbers()
    {
        var candidates = VariableOf.Values.Distinct().Where(v => v.Name != "arguments" && !v.IsShared && !v.IsSelf && !v.NeedsCheck && !v.IsParameter && v.Argument < 0 && v.Values.Exists(value => value is not null)
            && v.Values.Count(value => value is null) == (v.IsEmpty ? 1 : 0)).ToHashSet();
        // What has no value yet is 0 when it is made into an int, so those don't have to have got one.
        var ints = FindInts([.. candidates.Where(v => v.Block.Function is { IsWaiting: false, HasLongPatterns: false })]);
        candidates.RemoveWhere(v => !ints.Contains(v) && (v.IsEmpty || v.IsVar) && !v.Uses.TrueForAll(use => v.Known.Exists(k => k.Start <= use && use < k.End)));
        foreach (var variable in candidates)
        {
            variable.IsNumber = true;
        }

        for (var hasChanged = true; hasChanged;)
        {
            hasChanged = false;
            foreach (var variable in candidates)
            {
                if (variable.IsNumber && !variable.Values.TrueForAll(v => v is null || IsNumeric(TypeOf(v))))
                {
                    variable.IsNumber = false;
                    hasChanged = true;
                }
            }
        }

        _sums = [];
        FindTexts();
        foreach (var variable in ints)
        {
            variable.IsInt = variable.IsNumber;
        }

        FindWhole([.. candidates.Where(v => v is { IsNumber: true, IsInt: false, Block.Function: { IsWaiting: false, HasLongPatterns: false } })]);

        // Others get numbers in some places, but also what nobody knows what it is. A function that waits can't put them away.
        foreach (var variable in VariableOf.Values.Distinct().Where(v => v is { IsNumber: false, IsShared: false, IsSelf: false, NeedsCheck: false, IsGrowing: false } && v.Name != "arguments"
            && v.Block.Function is { IsWaiting: false, HasLongPatterns: false }))
        {
            variable.IsMostlyNumber = variable.Values.Exists(v => v is not null && SeemsNumeric(v) && (!variable.IsParameter || Unwrap(v).Kind != K.Number))
                && !variable.Values.Exists(v => v is not null && IsNoNumber(v));
        }

        foreach (var variable in VariableOf.Values.Where(v => v.IsMostlyNumber))
        {
            // It can't stay in an argument, which is an object.
            variable.Argument = -1;
        }
    }

    private void FindTexts()
    {
        foreach (var variable in VariableOf.Values.Distinct().Where(v => v is { IsNumber: false, IsSelf: false } && v.Name != "arguments"))
        {
            variable.IsGrowing |= variable.Values.Exists(v => v is { Kind: K.Assign, Text: "+=" }) && variable.Values.Exists(v => v is not null && HasText(v));
        }

        bool HasText(Node node)
        {
            Runtime.EnsureStack();
            while ((node = Unwrap(node)) is { Kind: K.Binary, Text: "+" } or { Kind: K.Assign, Text: "+=" })
            {
                if (HasText(node.B!))
                {
                    return true;
                }

                node = node.A!;
            }

            return IsText(node);
        }
    }

    /// <summary>Between which numbers a whole number certainly is, when a double has room for all of them. Nothing if that isn't known.</summary>
    public (long Min, long Max)? RangeOf(Node node)
    {
        const long Most = 1L << 53;
        Runtime.EnsureStack();
        switch (node = Unwrap(node))
        {
            case { Kind: K.Ident }:
                return VariableOf.TryGetValue(node, out var variable) ? variable.Range : null;
            case { Kind: K.Number }:
                return Emitter.NumberOf(node.Text!) is >= 0 and <= int.MaxValue and var number && number == Math.Floor(number) ? ((long)number, (long)number) : null;
            case { Kind: K.Unary, Text: "-", A.Kind: K.Number }:
                return RangeOf(node.A) is ( > 0, var size) ? (-size, -size) : null;
            case { Kind: K.Binary or K.Unary or K.Assign or K.Update } when TypeOf(node) == Kind.Any:
                return null;
            case { Kind: K.Binary or K.Assign, Text: "&" or "&=" }:
                // It has no more bits than one of them that isn't negative.
                var masks = new[] { RangeOf(node.A!), RangeOf(node.B!) }.Where(range => range is (>= 0, <= int.MaxValue)).ToList();
                return masks.Count > 0 ? (0, masks.Min(range => range!.Value.Max)) : (int.MinValue, int.MaxValue);
            case { Kind: K.Binary or K.Assign, Text: ">>>" or ">>>=" }:
                return (0, RangeOf(node.B!) is var (from, to) && from == to ? uint.MaxValue >> (int)(from & 31) : uint.MaxValue);
            case { Kind: K.Binary or K.Assign, Text: "|" or "^" or "<<" or ">>" or "|=" or "^=" or "<<=" or ">>=" } or { Kind: K.Unary, Text: "~" }:
                return (int.MinValue, int.MaxValue);
            case { Kind: K.Assign, Text: "=", A.Kind: K.Ident }:
                return RangeOf(node.B!);
            case { Kind: K.Update }:
                return RangeOf(node.A!) is var (least, most) ? (least - 1, most + 1) : null;
            case { Kind: K.Binary or K.Assign, Text: "+" or "-" or "*" or "+=" or "-=" or "*=" }:
                if (RangeOf(node.A!) is not { } a || RangeOf(node.B!) is not { } b)
                {
                    return null;
                }

                Int128[] ends = node.Text[0] switch
                {
                    '+' => [(Int128)a.Min + b.Min, (Int128)a.Max + b.Max],
                    '-' => [(Int128)a.Min - b.Max, (Int128)a.Max - b.Min],
                    _ => [(Int128)a.Min * b.Min, (Int128)a.Min * b.Max, (Int128)a.Max * b.Min, (Int128)a.Max * b.Max],
                };
                var (min, max) = (ends.Min(), ends.Max());
                return min >= -Most && max <= Most ? ((long)min, (long)max) : null;
            default:
                return null;
        }
    }

    /// <summary>Whether it only is names and numbers that are added and the like. Then the code for it can be written in two places.</summary>
    public static bool IsPlainSum(Node node)
    {
        while ((node = Unwrap(node)) is { Kind: K.Binary, Text: "+" or "-" or "*" or "&" or "|" or "^" or "<<" or ">>" or ">>>" } && Unwrap(node.B!).Kind is K.Number or K.Ident)
        {
            node = node.A!;
        }

        return node is { Kind: K.Number or K.Ident } or { Kind: K.Update, A.Kind: K.Ident };
    }

    // In code that makes a hash, only the lowest 32 bits of some numbers are ever looked at. Then nobody can tell if that is all that is kept of them.
    private HashSet<Variable> FindInts(HashSet<Variable> candidates)
    {
        if (candidates.Count > 0)
        {
            Visit(_program, false, false);
        }

        return candidates;

        void Visit(Node? node, bool isInt, bool isEffect)
        {
            switch (node)
            {
                case null:
                    return;
                case { Kind: K.Ident }:
                    if (!isInt && VariableOf.TryGetValue(node, out var variable))
                    {
                        candidates.Remove(variable);
                    }

                    return;
                case { Kind: K.Paren }:
                    Visit(node.A, isInt, isEffect);
                    return;
                case { Kind: K.ExprStmt }:
                    Visit(node.A, false, true);
                    return;
                case { Kind: K.Sequence }:
                    for (var i = 0; i < node.Items!.Count; i++)
                    {
                        var isLast = i == node.Items.Count - 1;
                        Visit(node.Items[i], isLast && isInt, !isLast || isEffect);
                    }

                    return;
                case { Kind: K.For }:
                    Visit(node.A, false, true);
                    Visit(node.B, false, false);
                    Visit(node.C, false, true);
                    Visit(node.D, false, false);
                    return;
                case { Kind: K.Binary, Text: "|" or "&" or "^" or "<<" or ">>" or ">>>" } or { Kind: K.Unary, Text: "~" }:
                    VisitAll(node, true);
                    return;
                case { Kind: K.Assign, A.Kind: K.Ident, Text: "=" or "|=" or "&=" or "^=" or "<<=" or ">>=" or ">>>=" }:
                    Visit(node.A, isInt || isEffect, false);
                    Visit(node.B, node.Text != "=", false);
                    return;
                case { Kind: K.Var }:
                    foreach (var item in node.Items!)
                    {
                        Visit(item.A, item.A!.Kind == K.Ident, false);
                        Visit(item.B, false, false);
                    }

                    return;
                default:
                    VisitAll(node, false);
                    return;
            }
        }

        void VisitAll(Node node, bool isInt)
        {
            Runtime.EnsureStack();
            Visit(node.A, isInt, false);
            Visit(node.B, isInt, false);
            Visit(node.C, isInt, false);
            Visit(node.D, isInt, false);
            node.Items?.ForEach(item => Visit(item, isInt, false));
        }
    }

    // One step at a time, nobody has time to count so far that a long or a double doesn't have room for it.
    private const long MostSteps = 1L << 48, MostInStep = 256;

    // Variables that only have whole numbers don't have to be doubles. Either all that they are given is small, or they are counted up and down.
    private void FindWhole(List<Variable> candidates)
    {
        var (small, counted) = ((int.MinValue, uint.MaxValue), (-MostSteps, MostSteps));
        candidates.ForEach(v => v.Range = small);
        for (var hasChanged = true; hasChanged;)
        {
            hasChanged = false;
            foreach (var variable in candidates)
            {
                if (variable.Range is not { } before)
                {
                    continue;
                }

                foreach (var value in variable.Values.OfType<Node>())
                {
                    var range = MayBeMinusZero(value) ? null : RangeOf(value);
                    if (range is null || range is not (>= int.MinValue, <= uint.MaxValue) && !IsStep(value))
                    {
                        variable.Range = null;
                        break;
                    }

                    if (range is not (>= int.MinValue, <= uint.MaxValue))
                    {
                        variable.Range = counted;
                    }
                }

                hasChanged |= variable.Range != before;
            }
        }
    }

    // Whether it is what a variable has, and a little more or less.
    private bool IsStep(Node node) => Unwrap(node) switch
    {
        { Kind: K.Ident or K.Update } => true,
        { Kind: K.Assign, Text: "=" } given => IsStep(given.B!),
        { Kind: K.Binary or K.Assign, Text: "+" or "-" or "+=" or "-=" } sum => IsSmall(sum.B!) && IsStep(sum.A!) || IsSmall(sum.A!) && IsStep(sum.B!),
        _ => false,
    };

    private bool IsSmall(Node node) => RangeOf(node) is (>= -MostInStep, <= MostInStep);

    // Only some products of whole numbers are -0, when nothing else gives it.
    private bool MayBeMinusZero(Node node)
    {
        Runtime.EnsureStack();
        node = Unwrap(node);
        return node.Kind is K.Binary or K.Assign && node.Text switch
        {
            "*" or "*=" => RangeOf(node.A!) is not (>= 0, _) || RangeOf(node.B!) is not (>= 0, _),
            "+" or "+=" => MayBeMinusZero(node.A!) && MayBeMinusZero(node.B!),
            "-" or "-=" => MayBeMinusZero(node.A!),
            "=" => MayBeMinusZero(node.B!),
            _ => false,
        };
    }

    private bool SeemsNumeric(Node node) => IsNumeric(TypeOf(node))
        || (node = Unwrap(node)) is { Kind: K.Binary, Text: "+" } or { Kind: K.Assign, Text: "+=" } && (IsNumeric(TypeOf(node.A!)) || IsNumeric(TypeOf(node.B!)));

    private bool IsNoNumber(Node node) => IsText(node) || (node = Unwrap(node)).Kind is K.Function or K.Class or K.Object or K.Array or K.Regex
        || node is { Kind: K.Binary, Text: "+" } or { Kind: K.Assign, Text: "+=" } && (IsText(node.A!) || IsText(node.B!));

    /// <summary>What kind of value an expression always gives.</summary>
    public Kind TypeOf(Node node)
    {
        switch (node.Kind)
        {
            case K.Paren or K.As:
                return TypeOf(node.A!);
            case K.Number:
                return Kind.Number;
            case K.String or K.Template when node.Items is not { Count: > 0 }:
                return Kind.Text;
            case K.True or K.False:
                return Kind.Bool;
            case K.Ident:
                return VariableOf.TryGetValue(node, out var variable) && variable.IsNumber ? variable.Kind : Kind.Any;
            case K.Unary:
                return node.Text switch
                {
                    "!" or "delete" => Kind.Bool,
                    "~" => MayBeBigInt(node.A!) ? Kind.Any : Kind.Int,
                    "-" => MayBeBigInt(node.A!) ? Kind.Any : Kind.Number,
                    "+" => Kind.Number,
                    "typeof" => Kind.Text,
                    _ => Kind.Any,
                };
            case K.Update:
                return MayBeBigInt(node.A!) ? Kind.Any : IsWhole(node.A!) ? Kind.Long : Kind.Number;
            case K.Binary:
                switch (node.Text)
                {
                    case ">>>":
                        return Kind.Number;
                    case "-" or "*" or "/" or "%" or "**":
                        return MayBeBigInt(node.A!) && MayBeBigInt(node.B!) ? Kind.Any : Kind.Number;
                    case "|" or "&" or "^" or "<<" or ">>":
                        return MayBeBigInt(node.A!) && MayBeBigInt(node.B!) ? Kind.Any : Kind.Int;
                    case "==" or "!=" or "===" or "!==" or "<" or ">" or "<=" or ">=" or "in" or "instanceof":
                        return Kind.Bool;
                    case "+":
                        if (_sums is null || !_sums.TryGetValue(node, out var sum))
                        {
                            sum = IsNumeric(TypeOf(node.A!)) && IsNumeric(TypeOf(node.B!)) ? Kind.Number : Kind.Any;
                            _sums?.Add(node, sum);
                        }

                        return sum;
                    case "&&" or "||":
                        return TypeOf(node.A!) == Kind.Bool && TypeOf(node.B!) == Kind.Bool ? Kind.Bool : Kind.Any;
                    default:
                        return Kind.Any;
                }

            case K.Assign when IsWhole(node.A!):
                return Kind.Long;
            case K.Assign:
                return node.Text switch
                {
                    "=" => node.A!.Kind is K.Ident && TypeOf(node.A!) == Kind.Number ? Kind.Number : Kind.Any,
                    "+=" => TypeOf(node.A!) == Kind.Number && IsNumeric(TypeOf(node.B!)) ? Kind.Number : Kind.Any,
                    "&&=" or "||=" or "??=" => Kind.Any,
                    ">>>=" => Kind.Number,
                    _ => MayBeBigInt(node.A!) && MayBeBigInt(node.B!) ? Kind.Any : Kind.Number,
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

    private bool IsWhole(Node node) => Unwrap(node).Kind == K.Ident && TypeOf(node) == Kind.Long;

    /// <summary>Whether an operator may get a BigInt. If only one of two values can be that, it is an error when it is.</summary>
    public bool MayBeBigInt(Node node) => UsesBigInt && TypeOf(node) == Kind.Any && Unwrap(node).Kind != K.Template;

    /// <summary>Whether it certainly is a text. One with ${} can be so long that it isn't a string yet.</summary>
    public bool IsText(Node node) => TypeOf(node) == Kind.Text || Unwrap(node).Kind == K.Template;

    public static bool IsNumeric(Kind kind) => kind is Kind.Number or Kind.Int or Kind.Long;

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
        BlockOf[node] = _block = new(outer, _function, node.Start);
        return outer;
    }

    private void Use(Node node, string name) => _uses.Add((node, name, _block));

    private enum Declared { Var, Let, Const, Function, Parameter }

    private Variable Declare(Node name, Declared kind, Node? given = null)
    {
        var block = kind is Declared.Var or Declared.Parameter ? _function.VarBlock : _block;
        if (_function.IsOpen && (kind == Declared.Var || kind == Declared.Function && _block == _function.Block))
        {
            CheckHoisted(name);
            _declared.Add(name);
            Use(name, name.Text!);
            return Hoist(name.Text!, kind == Declared.Function ? Outermost.Function : Outermost.Var);
        }

        if (_isGlobal && kind is Declared.Var or Declared.Function && block.Parent is null)
        {
            // It is a property of the global object, unless catch around it has something with the same name.
            _declared.Add(name);
            Use(name, name.Text!);
            AddGlobal(name.Text!, kind == Declared.Function ? Outermost.Function : Outermost.Var);
            return new(name.Text!, block);
        }

        var variable = block.Declare(name.Text!);
        variable.IsVar |= kind is Declared.Var or Declared.Parameter;
        if (kind is Declared.Let or Declared.Const)
        {
            (variable.IsLexical, variable.IsConst) = (true, kind == Declared.Const);
            (variable.ReadyFrom, variable.ReadyTo) = (name.End, _block.CaseEnd);
            // A function isn't called before it has got its name.
            variable.Given = given is null || Unwrap(given).Kind == K.Function ? default : (given.Start, given.End);
        }
        else if (kind == Declared.Parameter)
        {
            variable.IsParameter = true;
            variable.ReadyFrom = name.End;
        }

        _declared.Add(name);
        Use(name, name.Text!);
        return variable;
    }

    public static Node Unwrap(Node node)
    {
        while (node.Kind is K.Paren or K.As)
        {
            node = node.A!;
        }

        return node;
    }

    /// <summary>The names in a pattern, which can be variables that are declared or anything that = can change.</summary>
    /// <param name="target">The name or the pattern.</param>
    /// <param name="kind">What it declares, or nothing if it is on the left of =.</param>
    /// <param name="value">What it is given, if that is known.</param>
    /// <param name="given">What the whole pattern is given.</param>
    private void VisitTarget(Node target, Declared? kind, Node? value, Node? given)
    {
        _function.CanFail |= target.Kind is not (K.Ident or K.AssignPattern or K.Rest);
        switch (target.Kind)
        {
            case K.Ident:
                if (kind is { } declared)
                {
                    Declare(target, declared, given).Values.Add(value);
                }
                else
                {
                    Use(target, target.Text!);
                    _writes.Add((target, value));
                    _isOnlyGiven.Add(target);
                }

                break;
            case K.ObjectPattern or K.Object:
                foreach (var item in target.Items!)
                {
                    if (item.Kind is K.Rest or K.Spread)
                    {
                        VisitTarget(item.A!, kind, null, given);
                        continue;
                    }

                    if (item.Is(F.Computed))
                    {
                        Visit(item.A!);
                    }

                    VisitTarget(item.B!, kind, null, given);
                }

                break;
            case K.ArrayPattern or K.Array:
                _function.HasLongPatterns |= !IsShort(target);
                foreach (var item in target.Items!)
                {
                    VisitTarget(item, kind, null, given);
                }

                break;
            // [a = 1] = values is an assignment in an array to the parser.
            case K.AssignPattern:
            case K.Assign when kind is null:
                VisitTarget(target.A!, kind, null, given);
                Name(target.B!, target.A!);
                Visit(target.B!);
                if (kind is not null and not Declared.Var && target.A!.Kind == K.Ident && _block.Variables.TryGetValue(target.A.Text!, out var variable) && variable.ReadyFrom == target.A.End)
                {
                    // It isn't ready in its own default value either.
                    variable.ReadyFrom = target.End;
                }

                break;
            case K.Rest or K.Spread:
                VisitTarget(target.A!, kind, null, given);
                break;
            case K.Paren:
                VisitTarget(target.A!, kind, value, given);
                break;
            case K.Hole:
                break;
            default:
                AddRead(target.Kind == K.Index ? target.A : null, isRead: false);
                Visit(target);
                break;
        }
    }

    /// <summary>The names that a pattern declares.</summary>
    private static IEnumerable<string> NamesIn(Node pattern) => pattern.Kind switch
    {
        K.Ident => [pattern.Text!],
        K.AssignPattern or K.Rest => NamesIn(pattern.A!),
        K.Property => NamesIn(pattern.B!),
        _ => pattern.Items?.SelectMany(NamesIn) ?? [],
    };

    /// <summary>Whether all values can be taken before any of them is used, because nobody can tell the difference.</summary>
    public static bool IsShort(Node pattern) => pattern.Items!.TrueForAll(item => item.Kind switch
    {
        K.Hole or K.Ident => true,
        K.Rest or K.Spread => item.A!.Kind == K.Ident,
        K.AssignPattern or K.Assign => item.A!.Kind == K.Ident && Unwrap(item.B!) is { Kind: K.String or K.Number or K.Null or K.True or K.False or K.Function } or { Kind: K.Array or K.Object, Items.Count: 0 },
        _ => false,
    });

    private readonly List<(Node Name, Node? Value)> _writes = [];

    // The names to the left of =, and where the variable certainly has the value.
    private readonly HashSet<Node> _isOnlyGiven = [];
    private readonly List<(Node Name, int Start, int End)> _known = [];

    // In a = 0, b = 0, both are known until the block ends, if the whole of it is run.
    private void KnowFrom(Node node, int end)
    {
        node = Unwrap(node);
        if (node.Kind == K.Sequence)
        {
            node.Items!.ForEach(item => KnowFrom(item, end));
        }
        else if (node is { Kind: K.Assign, Text: "=", A.Kind: K.Ident })
        {
            _known.Add((node.A, node.End, end));
            KnowFrom(node.B!, end);
        }
    }

    private void VisitVar(Node node, int end)
    {
        var kind = node.Text switch { "var" => Declared.Var, "let" => Declared.Let, _ => Declared.Const };
        foreach (var declarator in node.Items!)
        {
            if (declarator.B is { } value)
            {
                Name(value, declarator.A!);
                Visit(value);
            }

            if (declarator.B is null && kind == Declared.Var)
            {
                // Without a value, var changes nothing.
                Declare(declarator.A!, kind);
                continue;
            }

            VisitTarget(declarator.A!, kind, declarator.B, declarator.B);
            if (declarator.B is null && _block.Variables.TryGetValue(declarator.A!.Text!, out var empty))
            {
                empty.IsEmpty = true;
                continue;
            }

            if (declarator is { A.Kind: K.Ident } && kind == Declared.Var && _function.VarBlock.Variables.TryGetValue(declarator.A.Text!, out var variable))
            {
                variable.Known.Add((declarator.End, end));
                KnowFrom(declarator.B!, end);
            }
        }
    }

    /// <summary>The function or class that a value is, if it hasn't got a name.</summary>
    public static Node? Nameless(Node value) => Unwrap(value) is { Kind: K.Function or K.Class, A: null } inner && !inner.Is(F.Method) ? inner : null;

    /// <summary>Functions and classes without a name are called as what they are put in.</summary>
    private static void Name(Node value, Node target)
    {
        if (target.Kind is K.Ident && Nameless(value) is { Text: null } inner)
        {
            inner.Text = target.Text;
        }
    }

    private static string Prefix(Node member) => member.Is(F.Get) ? "get " : member.Is(F.Set) ? "set " : "";

    private int _end = int.MaxValue;

    private void Visit(Node node)
    {
        Block outer;
        int end;
        _function.CanFail |= node.Kind is K.Call or K.New or K.Tagged or K.Dot or K.Index or K.Throw or K.Try or K.ForIn or K.ForOf or K.Class or K.Spread or K.ImportCall or K.Super ||
            node is { Kind: K.Binary, Text: "in" or "instanceof" } or { Kind: K.Unary, Text: "delete" } or { Kind: K.Template, Items.Count: > 0 };
        FindReads(node);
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
            case K.Function when node.Is(F.Declaration) && !BlockOf.ContainsKey(node) && _alone.Remove(node):
                // if (a) function b() {} is the same as if it had a block of its own.
                outer = Open(node);
                Visit(node);
                _block = outer;
                break;
            case K.ExprStmt:
                Visit(node.A!);
                KnowFrom(node.A!, _end);
                break;
            case K.If or K.While or K.DoWhile or K.Labeled:
                if (node.Kind == K.If)
                {
                    _alone.Add(node.B!);
                    _alone.Add(node.C ?? node.B!);
                }

                // What is in there may never run.
                end = _end;
                _end = 0;
                VisitParts(node);
                _end = end;
                break;
            case K.With:
                Visit(node.A!);
                outer = Open(node);
                _block.Names = _block.Declare(NamesOfWith);
                _hasNames = true;
                end = _end;
                _end = 0;
                Visit(node.D!);
                (_block, _end) = (outer, end);
                break;
            case K.For:
                outer = Open(node);
                if (node.A is { Kind: K.Var } declaration)
                {
                    VisitVar(declaration, Math.Max(_end, node.End));
                }
                else if (node.A is not null)
                {
                    Visit(node.A);
                    KnowFrom(node.A, Math.Max(_end, node.End));
                }

                end = _end;
                _end = 0;
                foreach (var part in (ReadOnlySpan<Node?>)[node.B, node.C, node.D])
                {
                    if (part is not null)
                    {
                        Visit(part);
                    }
                }

                (_block, _end) = (outer, end);
                break;
            case K.ForIn or K.ForOf:
                outer = _block;
                if (node.A is { Kind: K.Var, Text: not "var" } head)
                {
                    // for (let a of a) can't see any other a.
                    Open(node.B!);
                    foreach (var name in NamesIn(head.Items![0].A!))
                    {
                        var hidden = _block.Declare(name);
                        (hidden.IsLexical, hidden.ReadyFrom) = (true, int.MaxValue);
                        hidden.Values.Add(null);
                    }
                }

                if (node.A is { Kind: K.Var, Items: [{ B: { } before }] })
                {
                    Visit(before);
                }

                Visit(node.B!);
                _block = outer;
                Open(node);
                if (node.A is { Kind: K.Var } each)
                {
                    VisitTarget(each.Items![0].A!, each.Text switch { "var" => Declared.Var, "let" => Declared.Let, _ => Declared.Const }, null, null);
                }
                else
                {
                    VisitTarget(node.A!, null, null, null);
                }

                end = _end;
                _end = 0;
                Visit(node.D!);
                (_block, _end) = (outer, end);
                break;
            case K.Try:
                Visit(node.A!);
                if (node.C is { } handler)
                {
                    outer = _block;
                    if (node.B is { Kind: not K.Ident } pattern)
                    {
                        // What is in the pattern doesn't see the names in the block.
                        Open(pattern);
                        VisitTarget(pattern, Declared.Let, null, null);
                    }

                    Open(handler);
                    if (node.B is { Kind: K.Ident } parameter)
                    {
                        VisitTarget(parameter, Declared.Let, null, null);
                        _block.Variables[parameter.Text!].IsCaught = true;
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
                foreach (var item in node.Items!)
                {
                    _block.CaseEnd = item.End;
                    _end = 0;
                    if (item.A is not null)
                    {
                        Visit(item.A);
                    }

                    _end = item.End;
                    VisitStatements(item.Items!);
                }

                (_block, _end) = (outer, end);
                break;
            case K.Regex:
                CheckRegex(node);
                break;
            case K.Function:
                if (node.Is(F.Declaration))
                {
                    if (node.A is not null)
                    {
                        Declare(node.A, Declared.Function).Values.Add(node);
                        if (!_function.IsStrict && _block != _function.VarBlock && _block != _function.Block && !node.Is(F.Async | F.Generator))
                        {
                            _blockFunctions.Add((node, _block));
                        }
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
                if (!_function.Owner.HasSuper)
                {
                    throw Error("'super' keyword unexpected here.", node);
                }

                UseOfOwner(node, "this", _function.Owner.IsDerived);
                UseOfOwner(node, "super", false);
                _function.Owner.UsesSuper = true;
                _function.UsesThis = true;
                _function.Owner.UsesThis = true;
                break;
            case K.Call when node.A!.Kind == K.Super:
                if (!_function.Owner.IsDerived)
                {
                    throw Error("'super' keyword unexpected here.", node);
                }

                _function.HasCalls = true;
                _function.UsesThis = true;
                _function.Owner.UsesThis = true;
                UseOfOwner(node, "this", true);
                UseOfOwner(node, "new.target", true);
                UseOfOwner(node, Constructor, true);
                VisitStatements(node.Items!);
                break;
            case K.NewTarget:
                if (_function.Owner.Kind == FunctionKind.Script)
                {
                    throw Error("new.target can't be used outside of a function.", node);
                }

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
                    VisitTarget(node.A!, null, node.B, null);
                    Name(node.B!, node.A!);
                }
                else
                {
                    Visit(node.A!);
                    var changed = Unwrap(node.A!);
                    if (changed.Kind == K.Ident)
                    {
                        _writes.Add((changed, node));
                    }

                    if (node.Text is "&&=" or "||=" or "??=")
                    {
                        Name(node.B!, node.A!);
                    }
                }

                Visit(node.B!);
                break;
            case K.Update:
                Visit(node.A!);
                _writes.Add((Unwrap(node.A!), node));
                break;
            case K.Call or K.New or K.Tagged:
                _function.HasCalls = true;
                if (node.Kind == K.Call && !node.Is(F.Optional) && Unwrap(node.A!).Kind == K.Ident && !node.Items!.Exists(i => i.Kind == K.Spread))
                {
                    _calls.Add(node);
                }

                if (node.IsEval)
                {
                    VisitEval(node);
                }

                VisitParts(node);
                break;
            case K.Property:
                if (node.Is(F.Computed))
                {
                    Visit(node.A!);
                }

                if (!node.Is(F.Computed))
                {
                    if (node.B is { Kind: K.Function } method && method.Is(F.Method))
                    {
                        method.Text ??= Prefix(node) + Emitter.KeyOf(node.A!);
                    }
                    else if (node.B is not null && Nameless(node.B) is { } inner && node.A!.Text != "__proto__")
                    {
                        inner.Text ??= Emitter.KeyOf(node.A);
                    }
                }

                Visit(node.B!);
                if (node.B is { Kind: K.Function } whole && whole.Is(F.Method))
                {
                    FunctionOf[whole].Written = (node.Start, node.End);
                }

                break;
            default:
                VisitParts(node);
                break;
        }
    }

    // What is given to eval can use everything that the code around it can use.
    private void VisitEval(Node node)
    {
        _hasNames = true;
        _evals.Add((node, _block));
        Evals[node] = _function.IsStrict;
        var owner = _function.Owner;
        _function.UsesThis = owner.UsesThis = true;
        DeclareInOwner("this");
        if (owner.Kind != FunctionKind.Script)
        {
            owner.UsesNewTarget = true;
            DeclareInOwner("new.target");
        }

        if (owner.HasSuper)
        {
            owner.UsesSuper = true;
            DeclareInOwner("super");
        }

        if (owner.IsDerived)
        {
            DeclareInOwner(Constructor);
        }
    }

    private void DeclareInOwner(string name) => _function.Owner.Block.Declare(name).Values.Add(null);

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
            DeclareInOwner(name);
            Use(node, name);
        }
    }

    /// <summary>The variable with the function itself, for super() in an arrow function.</summary>
    public const string Constructor = "constructor()";

    private void CheckRegex(Node node)
    {
        var end = _source.LastIndexOf('/', node.End - 1);
        var (pattern, flags) = (_source[(node.Start + 1)..end], _source[(end + 1)..node.End]);
        for (var i = 0; i < flags.Length; i++)
        {
            if (!"dgimsuvy".Contains(flags[i]) || flags.IndexOf(flags[i]) != i || flags[i] == 'v' && flags.Contains('u'))
            {
                throw Error("Invalid regular expression flags.", node);
            }
        }

        try
        {
            RegexReader.Read(pattern, flags);
        }
        catch (FormatException e)
        {
            throw Error($"Invalid regular expression: {e.Message}.", node);
        }
    }

    private FunctionScope VisitFunction(Node node, bool isClassConstructor, bool isDerived, Node? type = null)
    {
        var (function, block, end) = (_function, _block, _end);
        _end = node.End;
        var scope = Enter(node, node.Is(F.Arrow) ? FunctionKind.Arrow : FunctionKind.Function);
        scope.Class = type;
        FunctionOf[node] = scope;
        (scope.IsClassConstructor, scope.IsDerived, scope.UsesNewTarget) = (isClassConstructor, isDerived, isClassConstructor);
        scope.IsStrict |= node.B!.Kind == K.Block && IsStrict(node.B);
        scope.Name = node.A?.Text ?? node.Text ?? "";
        if (isClassConstructor)
        {
            scope.Block.Declare("new.target");
            Use(node, "new.target");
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

        var isSimple = node.Items!.TrueForAll(p => p.Kind == K.Ident);
        var (functions, uses, evals) = (Functions.Count, _uses.Count - _declared.Count, _evals.Count);
        for (var i = 0; i < node.Items.Count; i++)
        {
            var parameter = node.Items[i];
            VisitTarget(parameter, Declared.Parameter, null, null);
            var name = parameter.Kind == K.AssignPattern ? parameter.A! : parameter;
            if (name.Kind == K.Ident)
            {
                var variable = scope.Block.Variables[name.Text!];
                variable.IsSelf = false;
                // Arguments are gone when a function goes on after it has waited.
                variable.Argument = scope.IsWaiting ? -1 : i;
            }
        }

        foreach (var variable in scope.Block.Variables.Values)
        {
            variable.IsLexical |= variable.IsParameter && !isSimple;
        }

        if ((Functions.Count > functions || _uses.Count - _declared.Count > uses) && node.B.Kind == K.Block || _evals.Count > evals
            || !isSimple && _mayHaveEval && _source.AsSpan(node.B.Start, node.B.End - node.B.Start).Contains("eval", StringComparison.Ordinal))
        {
            // Default values don't see the variables of the body.
            _block = scope.VarBlock = new(scope.Block, scope, node.B.Start);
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
            variable.IsSelf &= variable.Values.Count == 0 && !variable.IsVar;
        }

        Leave(function, block);
        _end = end;
        return scope;
    }

    private void VisitClass(Node node)
    {
        if (node.A is not null && node.Is(F.Declaration))
        {
            var variable = Declare(node.A, Declared.Let);
            variable.Values.Add(null);
            variable.ReadyFrom = node.End;
        }

        var outer = Open(node);
        var scope = ClassOf[node] = new() { Block = _block };
        var isStrict = _function.IsStrict;
        _function.IsStrict = true;
        if (node.A is not null)
        {
            var self = _block.Declare(node.A.Text!);
            (self.IsLexical, self.IsConst, self.Class) = (true, true, node);
            self.Values.Add(null);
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
                member.B!.Text ??= isConstructor ? node.A?.Text ?? node.Text ?? "" : member.Is(F.Computed) ? null : Prefix(member) + Emitter.KeyOf(member.A!);
                VisitFunction(member.B, isConstructor, isConstructor && node.B is not null, node).Written = isConstructor ? (node.Start, node.End) : (StartOf(member), member.End);
            }
            else if (member.Is(F.Static))
            {
                scope.StaticMembers[member] = VisitFields([member], member, node);
            }
        }

        if (fields.Count > 0)
        {
            scope.Fields = VisitFields(fields, node, node);
        }

        _function.IsStrict = isStrict;
        _block = outer;
    }

    // static isn't a part of the method.
    private int StartOf(Node member)
    {
        var at = member.Start;
        if (!member.Is(F.Static))
        {
            return at;
        }

        for (at += "static".Length; ;)
        {
            var rest = _source.AsSpan(at);
            if (rest.StartsWith("/*"))
            {
                at += rest[2..].IndexOf("*/") + 4;
            }
            else if (rest.StartsWith("//"))
            {
                at += rest.IndexOfAny('\n', '\r');
            }
            else if (char.IsWhiteSpace(rest[0]) || rest[0] == '\ufeff')
            {
                at++;
            }
            else
            {
                return at;
            }
        }
    }

    public static bool IsConstructor(Node member) => member.Is(F.Method) && !member.Is(F.Static | F.Computed) && member.A is { Kind: not K.PrivateName, Text: "constructor" };

    private FunctionScope VisitFields(List<Node> members, Node node, Node type)
    {
        var (function, block, end) = (_function, _block, _end);
        var scope = Enter(node, FunctionKind.Fields);
        scope.Class = type;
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
                if (!member.Is(F.Computed) && Nameless(member.B) is { } inner)
                {
                    inner.Text ??= Emitter.KeyOf(member.A);
                }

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
            if (!VariableOf.TryGetValue(name, out var variable))
            {
                continue;
            }

            if (variable.IsConst || variable.IsSelf)
            {
                Constants.Add(name);
            }
            else
            {
                variable.Values.Add(value);
            }
        }

        foreach (var (name, start, end) in _known)
        {
            if (VariableOf.TryGetValue(name, out var variable))
            {
                variable.Known.Add((start, end));
            }
        }
    }
}

/// <summary>What is on the stack in .NET.</summary>
internal enum Kind { Any, Number, Int, Long, Bool, Text, Value }
