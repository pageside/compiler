using System.Reflection;
using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

/// <summary>Writes a script as IL, with a static method for each function.</summary>
internal sealed partial class Emitter
{
    private static readonly Type[] s_parameters = [typeof(JsFunction), typeof(object), typeof(int), typeof(object), typeof(object), typeof(object), typeof(object[])];
    private static readonly FieldInfo s_realm = typeof(JsFunction).GetField(nameof(JsFunction.Realm))!;
    private static readonly FieldInfo s_env = typeof(JsFunction).GetField(nameof(JsFunction.Env))!;
    private static readonly MethodInfo s_home = typeof(JsFunction).GetProperty(nameof(JsFunction.Home))!.GetMethod!;
    private static readonly FieldInfo s_null = typeof(Null).GetField(nameof(Null.Value))!;
    private static readonly FieldInfo s_hole = typeof(JsArray).GetField(nameof(JsArray.Hole))!;
    private static readonly FieldInfo s_notReady = typeof(Runtime).GetField(nameof(Runtime.NotReady))!;
    private static readonly FieldInfo s_isStopping = typeof(Realm).GetField(nameof(Realm.IsStopping))!;
    private static readonly MethodInfo s_moveNext = typeof(Steps).GetMethod(nameof(Steps.MoveNext))!;
    private static readonly MethodInfo s_skip = typeof(Steps).GetMethod(nameof(Steps.Skip))!;
    private static readonly MethodInfo s_current = typeof(Steps).GetProperty(nameof(Steps.Current))!.GetMethod!;
    private static readonly MethodInfo s_close = typeof(Steps).GetMethod(nameof(Steps.Close))!;
    private static readonly MethodInfo s_closeQuietly = typeof(Steps).GetMethod(nameof(Steps.CloseQuietly))!;
    private static readonly MethodInfo s_addToDisposer = typeof(Disposer).GetMethod(nameof(Disposer.Add), [typeof(object), typeof(bool)])!;
    private static readonly MethodInfo s_fail = typeof(Disposer).GetMethod(nameof(Disposer.Fail))!;
    private static readonly MethodInfo s_nextDisposal = typeof(Disposer).GetMethod(nameof(Disposer.Next))!;
    private static readonly MethodInfo s_endDisposal = typeof(Disposer).GetMethod(nameof(Disposer.End))!;
    private static readonly MethodInfo s_dispose = typeof(Disposer).GetMethod(nameof(Disposer.Dispose))!;
    private static readonly Dictionary<(string, string), MethodInfo> s_runtime = [];

    /// <summary>What the methods of functions without a name are called, and those that new Function makes.</summary>
    public const string NoName = "anonymous";

    private readonly ModuleBuilder _module;
    private readonly TypeBuilder _type;
    private readonly FieldInfo _number;

    // Classes without a constructor. They come after the functions when toString looks for the code.
    private readonly List<Node> _classes = [];
    private readonly string _source;
    private readonly Binder _binder;
    private readonly List<TypeBuilder> _places = [];
    private int _placeCount;

    // The function that is being written.
    private FunctionScope _function = null!;
    private Code _il = null!;
    private Block _block = null!;
    private readonly Dictionary<Block, LocalBuilder> _outer = [];
    private readonly Dictionary<Node, (bool IsText, bool IsValue)> _sums = [];
    private readonly Dictionary<Type, Stack<LocalBuilder>> _free = [];
    private readonly List<Jump> _jumps = [];
    private readonly bool _isKept;
    private LocalBuilder? _result;

    /// <summary>What a script gives if it ends now. It is only there in the part of a script that can decide it.</summary>
    private LocalBuilder? _completion;
    private Label _end;
    private int _tries;
    private bool _hasLoop;

    /// <summary>Whether the parameters get what the function was given. Arguments has that already.</summary>
    private bool _isStarting;

    /// <summary>Something around the code that is being written, which break, continue or return have to do with.</summary>
    private sealed class Jump
    {
        public List<string> Names { get; init; } = [];
        public Label Break { get; init; }
        public Label? Continue { get; init; }
        public int Tries { get; init; }
        /// <summary>What a loop goes through, which is told when the loop stops early.</summary>
        public LocalBuilder? Steps { get; init; }
        public bool IsAwaiting { get; init; }
        /// <summary>Whether break without a name means something else.</summary>
        public bool IsOnlyNamed { get; init; }
        public Finally? Finally { get; init; }
    }

    /// <summary>What runs after a try. How the code got there tells where it goes then.</summary>
    private sealed class Finally
    {
        public required Label Start { get; init; }
        public required LocalBuilder Reason { get; init; }
        public required LocalBuilder Value { get; init; }

        /// <summary>The ways out of the try that aren't its end or an error. Nothing is return.</summary>
        public List<(Jump? Jump, bool IsContinue)> Exits { get; } = [];
    }

    private Emitter(ModuleBuilder module, Tree tree, Binder binder, bool isKept)
    {
        (_module, _source, _binder, _isKept) = (module, tree.Source, binder, isKept);
        _type = module.DefineType("Script", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        _number = _type.DefineField(Traces.Number, I, FieldAttributes.Public | FieldAttributes.Static);
    }

    /// <param name="module">Gets the code.</param>
    /// <param name="tree">The script.</param>
    /// <param name="binder">What the names in it are.</param>
    /// <param name="isKept">Whether it stays in memory until the program ends. Otherwise, the functions in it have to keep it there.</param>
    public static void Emit(ModuleBuilder module, Tree tree, Binder binder, bool isKept) => new Emitter(module, tree, binder, isKept).EmitScript();

    private void EmitScript()
    {
        foreach (var (function, i) in _binder.Functions.Select((f, i) => (f, i)))
        {
            var name = i == 0 ? "Main" : $"{(function.Name.Length > 0 ? function.Name : NoName)}_{i}";
            function.Index = i;
            function.Method = _type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, O, s_parameters);
            if (function.IsDirect)
            {
                function.Direct = _type.DefineMethod($"{name}_direct", MethodAttributes.Public | MethodAttributes.Static, O,
                    [typeof(JsFunction), O, .. Enumerable.Repeat(O, function.Node.Items!.Count)]);
            }
        }

        foreach (var function in _binder.Functions)
        {
            EmitFunction(function);
            if (!_isKept && function.Kind is FunctionKind.Script or FunctionKind.Eval && !_hasLoop)
            {
                // .NET only gets this code ready once, so it would take the time to make it fast. But it only runs once too.
                function.Method.SetImplementationFlags(MethodImplAttributes.NoOptimization);
            }

            if (function.IsDirect)
            {
                EmitIndirect(function);
            }
        }

        foreach (var (name, text) in new[] { (Traces.Places, Traces.Write(_source, _binder.Functions, _classes)), (Traces.Source, Traces.Pack(_source)) })
        {
            var writer = _type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, S, []).GetILGenerator();
            writer.Emit(OpCodes.Ldstr, text);
            writer.Emit(OpCodes.Ret);
        }

        _type.CreateType();
        _places.ForEach(p => p.CreateType());
    }

    // A place to remember something in, for code that runs many times.
    private FieldInfo NewPlace(Type type)
    {
        if (_placeCount++ % 256 == 0)
        {
            _places.Add(_module.DefineType($"Places{_places.Count}", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed));
        }

        return _places[^1].DefineField($"_{_placeCount}", type, FieldAttributes.Public | FieldAttributes.Static);
    }

    // IL

    private static MethodInfo Find(string name, params Type[] types)
    {
        var key = (name, string.Join(',', types.Select(t => t.Name)));
        lock (s_runtime)
        {
            if (!s_runtime.TryGetValue(key, out var method))
            {
                s_runtime[key] = method = typeof(Runtime).GetMethod(name, types) ?? throw new MissingMethodException($"Runtime.{name}({key.Item2})");
            }

            return method;
        }
    }

    private static readonly Dictionary<string, MethodInfo> s_only = typeof(Runtime).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .GroupBy(m => m.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());

    /// <summary>Calls the method in the runtime with this name, when there is only one.</summary>
    private void Do(string name) => _il.Emit(OpCodes.Call, s_only[name]);

    private void Do(string name, params Type[] types) => _il.Emit(OpCodes.Call, Find(name, types));

    private static readonly Type O = typeof(object), S = typeof(string), D = typeof(double), I = typeof(int), L = typeof(long), B = typeof(bool), V = typeof(Value);

    /// <summary>The type of a variable that has something of a kind.</summary>
    private static Type TypeFor(Kind kind) => kind switch { Kind.Number => D, Kind.Int or Kind.Bool => I, Kind.Long => L, Kind.Value => V, _ => O };

    private void LoadInt(int value) => _il.Emit(OpCodes.Ldc_I4, value);

    private void LoadText(string value) => _il.Emit(OpCodes.Ldstr, value);

    private void LoadSelf() => _il.Emit(OpCodes.Ldarg_0);

    private void LoadRealm()
    {
        LoadSelf();
        _il.Emit(OpCodes.Ldfld, s_realm);
    }

    /// <summary>Whether what can't be set is an error.</summary>
    private void LoadStrict() => LoadInt(_function.IsStrict ? 1 : 0);

    private void LoadUndefined() => _il.Emit(OpCodes.Ldnull);

    private LocalBuilder Take(Type type) => _free.TryGetValue(type, out var free) && free.TryPop(out var local) ? local : _il.DeclareLocal(type);

    private LocalBuilder Take() => Take(O);

    private void Give(LocalBuilder local)
    {
        if (!_free.TryGetValue(local.LocalType, out var free))
        {
            _free[local.LocalType] = free = new();
        }

        free.Push(local);
    }

    private void Load(LocalBuilder local) => _il.Emit(OpCodes.Ldloc, local);

    private void Store(LocalBuilder local) => _il.Emit(OpCodes.Stloc, local);

    /// <summary>Makes what is on the stack into another kind.</summary>
    private void Convert(Kind from, Kind to)
    {
        if (from == to)
        {
            return;
        }

        switch (from, to)
        {
            case (Kind.Int or Kind.Long, Kind.Number): _il.Emit(OpCodes.Conv_R8); break;
            case (Kind.Int or Kind.Bool, Kind.Long): _il.Emit(OpCodes.Conv_I8); break;
            case (Kind.Long, Kind.Int): _il.Emit(OpCodes.Conv_I4); break;
            case (Kind.Long, Kind.Bool):
                _il.Emit(OpCodes.Ldc_I8, 0L);
                _il.Emit(OpCodes.Cgt_Un);
                break;
            case (Kind.Long, Kind.Any): Do(nameof(Runtime.Box), L); break;
            case (Kind.Long, Kind.Text or Kind.Value):
                _il.Emit(OpCodes.Conv_R8);
                Convert(Kind.Number, to);
                break;
            // Only for what is known to be a whole number.
            case (_, Kind.Long):
                Convert(from, Kind.Number);
                _il.Emit(OpCodes.Conv_I8);
                break;
            case (Kind.Bool, Kind.Number): _il.Emit(OpCodes.Conv_R8); break;
            case (Kind.Bool, Kind.Int): break;
            case (Kind.Int, Kind.Bool):
                LoadInt(0);
                _il.Emit(OpCodes.Cgt_Un);
                break;
            case (Kind.Text, Kind.Any): break;
            case (Kind.Any or Kind.Text, Kind.Number): Do(nameof(Runtime.ToNumber), O); break;
            case (Kind.Any or Kind.Text, Kind.Int): Do(nameof(Runtime.ToInt32), O); break;
            case (Kind.Number, Kind.Int): Do(nameof(Runtime.ToInt32), D); break;
            case (Kind.Any or Kind.Text, Kind.Bool): Do(nameof(Runtime.Truthy), O); break;
            case (Kind.Number, Kind.Bool): Do(nameof(Runtime.Truthy), D); break;
            case (Kind.Any, Kind.Text): Do(nameof(Runtime.ToStr), O); break;
            case (Kind.Number, Kind.Text): Do(nameof(Runtime.ToStr), D); break;
            case (Kind.Int, Kind.Text): Do(nameof(Runtime.ToStr), I); break;
            case (Kind.Bool, Kind.Text): Do(nameof(Runtime.ToStr), B); break;
            case (Kind.Number, Kind.Any): Do(nameof(Runtime.Box), D); break;
            case (Kind.Int, Kind.Any): Do(nameof(Runtime.Box), I); break;
            case (Kind.Bool, Kind.Any): Do(nameof(Runtime.Box), B); break;
            case (Kind.Value, Kind.Any): Do(nameof(Runtime.FromValue)); break;
            case (Kind.Value, Kind.Number): Do(nameof(Runtime.ToNumber), V); break;
            case (Kind.Value, Kind.Int): Do(nameof(Runtime.ToInt32), V); break;
            case (Kind.Value, Kind.Bool): Do(nameof(Runtime.Truthy), V); break;
            case (Kind.Value, Kind.Text): Do(nameof(Runtime.ToStr), V); break;
            case (Kind.Any or Kind.Text, Kind.Value): Do(nameof(Runtime.ToValue), O); break;
            case (Kind.Number, Kind.Value): Do(nameof(Runtime.ToValue), D); break;
            case (Kind.Int, Kind.Value):
                _il.Emit(OpCodes.Conv_R8);
                Do(nameof(Runtime.ToValue), D);
                break;
            case (Kind.Bool, Kind.Value):
                Do(nameof(Runtime.Box), B);
                Do(nameof(Runtime.ToValue), O);
                break;
        }
    }

    private void EmitAs(Node node, Kind kind)
    {
        if (kind == Kind.Number && node.Kind == K.Number)
        {
            _il.Emit(OpCodes.Ldc_R8, NumberOf(node.Text!));
            return;
        }

        if (kind == Kind.Int && node.Kind == K.Number)
        {
            LoadInt(Runtime.ToInt32(NumberOf(node.Text!)));
            return;
        }

        if (kind == Kind.Long && _binder.RangeOf(node) is not null)
        {
            EmitLong(node);
            return;
        }

        if (kind is not (Kind.Any or Kind.Value) && IsGrowing(node = Binder.Unwrap(node)))
        {
            // Nobody gets the text itself.
            LoadUnshared(node);
            Convert(Kind.Any, kind);
            return;
        }

        if (kind == Kind.Number && IsLength(node))
        {
            EmitWithLength(node);
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
            Do(nameof(Runtime.GetLengthAsNumber));
            return;
        }

        if (kind == Kind.Value && IsLength(node))
        {
            EmitWithLength(node);
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
            Do(nameof(Runtime.GetLengthAsValue));
            return;
        }

        if (kind == Kind.Int && Binder.Unwrap(node) is { Kind: K.Binary, Text: "+" or "-" or "*" } && _binder.RangeOf(node) is not null)
        {
            EmitLong(node);
            _il.Emit(OpCodes.Conv_I4);
            return;
        }

        if (kind is Kind.Int or Kind.Number && Binder.Unwrap(node) is { Kind: K.Call } call && IsValue(call) && Binder.IsPlainSum(call.Items![0]))
        {
            EmitCharCode(call, kind);
            return;
        }

        // The sum of two numbers doesn't have to be an object when it is the number that matters.
        if (kind is Kind.Number or Kind.Int or Kind.Value && GivesValue(node) && Binder.Unwrap(node) is { Kind: K.Binary } sum)
        {
            EmitAs(sum.A!, Kind.Value);
            EmitAs(sum.B!, Kind.Value);
            Do(nameof(Runtime.Add), V, V);
            Convert(Kind.Value, kind);
            return;
        }

        Convert(Emit(node), kind);
    }

    /// <summary>Works out a whole number that is so small that a double would be exact. Then it is the same in a long, which is faster when the lowest bits are wanted.</summary>
    private void EmitLong(Node node)
    {
        node = Binder.Unwrap(node);
        if (node is { Kind: K.Binary, Text: "+" or "-" or "*" })
        {
            EmitLong(node.A!);
            EmitLong(node.B!);
            _il.Emit(node.Text switch { "+" => OpCodes.Add, "-" => OpCodes.Sub, _ => OpCodes.Mul });
        }
        else if (node is { Kind: K.Binary, Text: ">>>" })
        {
            EmitAs(node.A!, Kind.Int);
            EmitAs(node.B!, Kind.Int);
            LoadInt(31);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Shr_Un);
            _il.Emit(OpCodes.Conv_U8);
        }
        else if (node is { Kind: K.Number })
        {
            _il.Emit(OpCodes.Ldc_I8, (long)NumberOf(node.Text!));
        }
        else if (node is { Kind: K.Unary, Text: "-" })
        {
            EmitLong(node.A!);
            _il.Emit(OpCodes.Neg);
        }
        else
        {
            Convert(Emit(node), Kind.Long);
        }
    }

    /// <summary>Whether an expression gives a value where a number doesn't have to be an object.</summary>
    private bool IsValue(Node node) => !_function.IsWaiting && !_function.HasLongPatterns && (node = Binder.Unwrap(node)) switch
    {
        { Kind: K.Ident } => KindOf(node) == Kind.Value,
        { Kind: K.Binary, Text: "+" } => AboutSum(node).IsValue,
        { Kind: K.Call } => IsCharCodeAt(node),
        { Kind: K.Update } => _binder.MayBeBigInt(node) && Binder.Unwrap(node.A!) is { Kind: K.Ident } changed && KindOf(changed) == Kind.Value,
        _ => false,
    };

    /// <summary>Whether it can do that, when that is what is wanted.</summary>
    private bool GivesValue(Node node) => IsValue(node)
        || !_function.IsWaiting && !_function.HasLongPatterns && (node = Binder.Unwrap(node)) is { Kind: K.Binary, Text: "+" } && _binder.TypeOf(node) == Kind.Any && !AboutSum(node).IsText;

    /// <summary>Whether something with + certainly is a text, and whether it has a value in it. It is only found out once, since a sum can have many parts.</summary>
    private (bool IsText, bool IsValue) AboutSum(Node node)
    {
        if (!_sums.TryGetValue(node, out var about))
        {
            Runtime.EnsureStack();
            var isText = IsText(node.A!) || IsText(node.B!);
            _sums[node] = about = (isText, !isText && _binder.TypeOf(node) == Kind.Any && (IsValue(node.A!) || IsValue(node.B!)));
        }

        return about;
    }

    private bool IsText(Node node) => _binder.IsText(node) || (node = Binder.Unwrap(node)) is { Kind: K.Binary, Text: "+" } && AboutSum(node).IsText;

    /// <summary>
    /// What a text is put together from, where each part is a known text or something to work out. What is in ${} is made into a text in another way than what
    /// is added with +.
    /// </summary>
    private List<(string? Text, Node? Node, bool IsInTemplate)> PartsOf(Node sum)
    {
        var parts = new List<(string? Text, Node? Node, bool IsInTemplate)>();
        Collect(sum);
        return parts;

        void Collect(Node node)
        {
            Runtime.EnsureStack();
            node = Binder.Unwrap(node);
            switch (node.Kind)
            {
                case K.String:
                    AddText(node.Text!);
                    break;
                case K.Template:
                    var texts = node.TextsOf(_source).ConvertAll(Node.TextOf);
                    for (var i = 0; i < texts.Count; i++)
                    {
                        AddText(texts[i]);
                        if (i < node.Items!.Count)
                        {
                            if (IsText(node.Items[i]))
                            {
                                Collect(node.Items[i]);
                            }
                            else
                            {
                                parts.Add((null, node.Items[i], true));
                            }
                        }
                    }

                    break;
                // In a + b(), b is called before a is made into a text. So they only go apart when nobody can see when that is done.
                case K.Binary when node.Text == "+" && IsText(node) && (IsText(node.A!) || Binder.Unwrap(node.B!).Kind == K.String || _binder.TypeOf(node.A!) != Kind.Any):
                    Collect(node.A!);
                    Collect(node.B!);
                    break;
                default:
                    parts.Add((null, node, false));
                    break;
            }
        }

        void AddText(string text)
        {
            if (text.Length > 0)
            {
                if (parts.Count > 0 && parts[^1].Text is { } before)
                {
                    parts[^1] = (before + text, null, false);
                }
                else
                {
                    parts.Add((text, null, false));
                }
            }
        }
    }

    /// <summary>Puts the parts on the stack, as texts. When there are too many, some of them are put together first.</summary>
    private int EmitParts(List<(string? Text, Node? Node, bool IsInTemplate)> parts, int most)
    {
        if (parts.Count > most)
        {
            var size = (parts.Count + most - 1) / most;
            var count = 0;
            for (var i = 0; i < parts.Count; i += size, count++)
            {
                EmitText(parts.GetRange(i, Math.Min(size, parts.Count - i)));
            }

            return count;
        }

        foreach (var (text, node, isInTemplate) in parts)
        {
            if (node is null)
            {
                LoadText(text!);
            }
            else if (_binder.TypeOf(node) != Kind.Any || isInTemplate && IsValue(node))
            {
                EmitAs(node, Kind.Text);
            }
            else if (IsText(node))
            {
                Emit(node);
            }
            else if (isInTemplate)
            {
                EmitAny(node);
                Do(nameof(Runtime.PartOfTemplate));
            }
            else if (IsValue(node))
            {
                EmitAs(node, Kind.Value);
                Do(nameof(Runtime.PartOf), V);
            }
            else
            {
                EmitAny(node);
                Do(nameof(Runtime.PartOf), O);
            }
        }

        return parts.Count;
    }

    private void EmitText(List<(string? Text, Node? Node, bool IsInTemplate)> parts)
    {
        const int Most = 5;
        if (parts.Count == 0)
        {
            LoadText("");
        }

        var count = EmitParts(parts, Most);
        if (count > 1)
        {
            Do(nameof(Runtime.JoinTexts), [.. Enumerable.Repeat(O, count)]);
        }
    }

    private void EmitAny(Node node) => EmitAs(node, Kind.Any);

    // Functions

    private void EmitFunction(FunctionScope function)
    {
        (_function, _il, _block) = (function, new((function.Direct ?? function.Method).GetILGenerator(), function.IsWaiting || function.HasLongPatterns), function.Block);
        _outer.Clear();
        _free.Clear();
        _jumps.Clear();
        (_result, _completion, _tries, _hasLoop) = (null, null, 0, false);
        _end = _il.DefineLabel();
        var node = function.Node;
        if (function.MayBeMissing)
        {
            LoadSelf();
            Do(nameof(Runtime.CheckFunction));
        }

        if (function.HasCalls || function.IsWaiting)
        {
            LoadSelf();
            Do(nameof(Runtime.EnsureStackFor));
        }

        _il.Position = node.Start;
        if (function.CanFail || function.IsWaiting || function.Kind is FunctionKind.Script or FunctionKind.Fields or FunctionKind.Eval || function.IsClassConstructor)
        {
            _il.Spot = _il.DeclareLocal(typeof(Spot).MakePointerType(), isKept: false);
            LoadSelf();
            _il.Emit(OpCodes.Ldsfld, _number);
            Do(nameof(Runtime.Enter));
            Store(_il.Spot);
        }

        if (function.IsWaiting)
        {
            BeginWaiting();
        }

        LoadOuterVariables();
        OpenBlock(function.Block);
        PrepareThis();
        switch (function.Kind)
        {
            case FunctionKind.Script or FunctionKind.Eval:
                if (_binder.Globals.Count > 0)
                {
                    LoadRealm();
                    LoadText(string.Join('\0', _binder.Globals.Select(g => $"{(int)g.Value}{g.Key}")));
                    if (function.Block.Env is { } variables)
                    {
                        Load(variables);
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldnull);
                    }

                    Do(nameof(Runtime.DeclareGlobals));
                }
                else if (_binder.Hoisted.Values.Where(v => !v.IsShared).ToList() is { Count: > 0 } added)
                {
                    var names = function.VarBlock.Names!;
                    Load(EnvOf(names));
                    LoadInt(names.Slot);
                    LoadText(string.Join('\0', added.Select(v => v.Name)));
                    Do(nameof(Runtime.DeclareNames));
                }

                EmitFunctions(function.Block);
                EmitScript(node.Items!);
                break;
            case FunctionKind.Fields:
                function.Members.ForEach(EmitField);
                break;
            default:
                EmitParameters(node);
                OpenBody(function);
                EmitFunctions(function.VarBlock);
                if (node.Is(F.Generator))
                {
                    // The rest runs when somebody asks for the first value.
                    EmitWait(WaitKind.Yield);
                }

                if (node.B!.Kind == K.Block)
                {
                    EmitStatements(node.B.Items!);
                }
                else
                {
                    EmitReturn(node.B);
                }

                break;
        }

        // What happens when the end is reached without return.
        if (_completion is null)
        {
            LoadUndefined();
        }
        else
        {
            Load(_completion);
        }

        EmitResult();
        EmitRet();
        if (_result is not null)
        {
            _il.MarkLabel(_end);
            Load(_result);
            EmitResult();
            EmitRet();
        }

        if (function.IsWaiting)
        {
            EndWaiting();
        }
    }

    private void EmitRet()
    {
        EmitLeave();
        _il.Emit(OpCodes.Ret);
    }

    private void EmitLeave()
    {
        if (_il.Spot is not null)
        {
            LoadSelf();
            Load(_il.Spot);
            Do(nameof(Runtime.Leave));
        }
    }

    // The method that is called by those who don't know which function it is.
    private void EmitIndirect(FunctionScope function)
    {
        _il = new(function.Method.GetILGenerator(), false);
        LoadSelf();
        _il.Emit(OpCodes.Ldarg_1);
        for (var i = 0; i < function.Node.Items!.Count; i++)
        {
            LoadArgument(i, isDirect: false);
        }

        _il.Emit(OpCodes.Call, function.Direct!);
        _il.Emit(OpCodes.Ret);
    }

    // A derived class gives this when the constructor doesn't give another object.
    private void EmitResult()
    {
        if (_function.IsDerived)
        {
            Load(_function.Block.Variables["this"]);
            Do(nameof(Runtime.DerivedResult));
        }
    }

    // Follows the way out to the variables around that the function uses.
    private void LoadOuterVariables()
    {
        var left = _function.Outer.Count;
        if (left == 0)
        {
            return;
        }

        LoadSelf();
        _il.Emit(OpCodes.Ldfld, s_env);
        for (var block = _function.Block.Parent!.Closest(); ; block = block!.Parent!.Closest())
        {
            if (_function.Outer.Contains(block!))
            {
                var local = _outer[block!] = _il.DeclareLocal(typeof(object[]));
                if (--left == 0)
                {
                    Store(local);
                    return;
                }

                _il.Emit(OpCodes.Dup);
                Store(local);
            }

            LoadInt(0);
            _il.Emit(OpCodes.Ldelem_Ref);
        }
    }

    private void LoadEnv(Block? block)
    {
        if (block?.Closest() is not { } closest)
        {
            LoadUndefined();
        }
        else if (closest.Function == _function)
        {
            Load(closest.Env!);
        }
        else
        {
            LoadSelf();
            _il.Emit(OpCodes.Ldfld, s_env);
        }
    }

    private Block OpenBlock(Block block)
    {
        var outer = _block;
        _block = block;
        if (block.Shared > 0)
        {
            block.Env ??= _il.DeclareLocal(typeof(object[]));
            LoadInt(block.Shared + 1);
            _il.Emit(OpCodes.Newarr, O);
            _il.Emit(OpCodes.Dup);
            LoadInt(0);
            LoadEnv(block.Parent);
            _il.Emit(OpCodes.Stelem_Ref);
            Store(block.Env);
        }

        foreach (var variable in block.Variables.Values)
        {
            if (variable.NeedsCheck)
            {
                StoreInto(variable, () => _il.Emit(OpCodes.Ldsfld, s_notReady));
            }
        }

        return outer;
    }

    // Variables in the body that have the same name as a parameter begin with its value.
    private void OpenBody(FunctionScope function)
    {
        if (function.VarBlock == function.Block)
        {
            return;
        }

        OpenBlock(function.VarBlock);
        foreach (var variable in function.VarBlock.Variables.Values)
        {
            if (variable is { IsVar: true, IsNumber: false } && function.Block.Variables.TryGetValue(variable.Name, out var other) && (other.IsParameter || other.Name == "arguments"))
            {
                StoreInto(variable, () =>
                {
                    Load(other);
                    Convert(other.Kind, variable.Kind);
                });
            }
        }
    }

    private void PrepareThis()
    {
        var function = _function;
        var variables = function.Block.Variables;
        if (function is { UsesThis: true, IsStrict: false, Kind: FunctionKind.Function })
        {
            _il.Emit(OpCodes.Ldarg_1);
            LoadRealm();
            Do(nameof(Runtime.SloppyThis));
            _il.Emit(OpCodes.Starg_S, (byte)1);
        }

        if (variables.TryGetValue("new.target", out var target))
        {
            StoreInto(target, () =>
            {
                LoadRealm();
                Do(nameof(Runtime.TakeNewTarget));
                if (function.IsClassConstructor)
                {
                    LoadText(function.Name);
                    Do(nameof(Runtime.CheckNew));
                }
            });
        }

        if (function is { IsClassConstructor: true, IsDerived: false })
        {
            LoadSelf();
            _il.Emit(OpCodes.Ldarg_1);
            Do(nameof(Runtime.InitializeFields));
        }

        if (variables.TryGetValue(Binder.Constructor, out var constructor) && constructor.IsShared)
        {
            StoreInto(constructor, LoadSelf);
        }

        if (!function.IsDerived && variables.TryGetValue("this", out var self))
        {
            StoreInto(self, () => _il.Emit(OpCodes.Ldarg_1));
        }

        if (variables.TryGetValue("super", out var home))
        {
            StoreInto(home, () =>
            {
                LoadSelf();
                _il.Emit(OpCodes.Call, s_home);
            });
        }

        if (variables.TryGetValue("arguments", out var arguments) && arguments is { IsParameter: false, IsLexical: false } && function.Kind == FunctionKind.Function)
        {
            StoreInto(arguments, () =>
            {
                LoadSelf();
                LoadArguments();
                LoadInt(function.IsStrict || function.Node.Items!.Exists(p => p.Kind != K.Ident) ? 1 : 0);
                Do(nameof(Runtime.Arguments));
                if (function.MapsArguments)
                {
                    Load(function.Block.Env!);
                    _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(int[])));
                    LoadText(string.Join(',', function.Node.Items!.Select((p, i) => _binder.VariableOf[p] is var variable && variable.Position == i ? variable.Slot : 0)));
                    Do(nameof(Runtime.Mapped));
                }
            });
            if (variables.TryGetValue(Binder.ArgumentsOfFunction, out var hidden))
            {
                StoreInto(hidden, () => Load(arguments));
            }
        }

        foreach (var variable in variables.Values)
        {
            if (variable is { IsSelf: true, IsShared: true })
            {
                StoreInto(variable, LoadSelf);
            }
        }
    }

    private void LoadArguments()
    {
        for (var i = 2; i < 7; i++)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)i);
        }
    }

    /// <summary>Where an argument is, if it has a place of its own.</summary>
    private static int PlaceOf(int argument, bool isDirect) => argument < 0 ? -1 : isDirect ? argument + 2 : argument < 3 ? argument + 3 : -1;

    private void LoadArgument(int index, bool isDirect)
    {
        if (PlaceOf(index, isDirect) is >= 0 and var place)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)place);
            return;
        }

        _il.Emit(OpCodes.Ldarg_S, (byte)6);
        LoadInt(index - 3);
        Do(nameof(Runtime.Argument));
    }

    private void EmitParameters(Node node)
    {
        _isStarting = true;
        for (var i = 0; i < node.Items!.Count; i++)
        {
            var parameter = node.Items[i];
            if (parameter.Kind == K.Rest)
            {
                var rest = Take();
                LoadRealm();
                LoadInt(i);
                LoadArguments();
                Do(nameof(Runtime.RestArguments));
                Store(rest);
                EmitPattern(parameter.A!, rest);
                Give(rest);
                continue;
            }

            var place = PlaceOf(i, _function.IsDirect);
            if (place >= 0 && !_function.IsWaiting && parameter.Kind == K.Ident && _binder.VariableOf[parameter] is { IsShared: false, Argument: >= 0 })
            {
                // It stays in the argument.
                continue;
            }

            if (place >= 0 && !_function.IsWaiting && parameter is { Kind: K.AssignPattern, A.Kind: K.Ident } && _binder.VariableOf[parameter.A!] is { IsShared: false, Argument: >= 0 })
            {
                var hasValue = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)place);
                _il.Emit(OpCodes.Brtrue, hasValue);
                EmitAny(parameter.B!);
                _il.Emit(OpCodes.Starg_S, (byte)place);
                _il.MarkLabel(hasValue);
                continue;
            }

            var value = Take();
            LoadArgument(i, _function.IsDirect);
            Store(value);
            EmitPattern(parameter, value);
            Give(value);
        }

        _isStarting = false;
    }

    /// <summary>Functions that are declared are there from the start of the block.</summary>
    private void EmitFunctions(Block block)
    {
        foreach (var node in block.Functions)
        {
            if (node.A is null)
            {
                continue;
            }

            if (_function.IsOpen && block == _function.Block)
            {
                StoreHoisted(_binder.Hoisted[node.A.Text!], () => EmitClosure(_binder.FunctionOf[node], FunctionFlags.CanConstruct), isFunction: true);
                continue;
            }

            if (_binder.VariableOf.TryGetValue(node.A, out var variable))
            {
                StoreInto(variable, () => EmitClosure(_binder.FunctionOf[node], FunctionFlags.CanConstruct));
                continue;
            }

            LoadRealm();
            LoadText(node.A.Text!);
            EmitClosure(_binder.FunctionOf[node], FunctionFlags.CanConstruct);
            Do(nameof(Runtime.SetGlobalFunction));
        }
    }

    /// <summary>Gives a function or class without a name the one in key. Anything else is what it is.</summary>
    private void EmitNamed(Node value, LocalBuilder key)
    {
        switch (Binder.Nameless(value))
        {
            case { Kind: K.Function } function:
                EmitClosure(_binder.FunctionOf[function], FunctionFlags.CanConstruct, key);
                break;
            case { } type:
                EmitClass(type, key);
                break;
            default:
                EmitAny(value);
                break;
        }
    }

    /// <summary>Makes a function of the code. Without a name of its own, it gets the one in key.</summary>
    private void EmitClosure(FunctionScope function, FunctionFlags flags, LocalBuilder? key = null, int kind = 0)
    {
        flags = function.Kind == FunctionKind.Arrow ? FunctionFlags.Arrow : flags;
        flags |= function.UsesNewTarget ? FunctionFlags.UsesNewTarget : FunctionFlags.None;
        flags |= function.UsesSuper ? FunctionFlags.UsesSuper : FunctionFlags.None;
        flags |= function.IsClassConstructor ? FunctionFlags.ClassConstructor : FunctionFlags.None;
        flags |= function.IsDerived ? FunctionFlags.Derived : FunctionFlags.None;
        if (function.IsWaiting)
        {
            flags &= ~FunctionFlags.CanConstruct;
            flags |= function.Node.Is(F.Async) ? FunctionFlags.Async : FunctionFlags.None;
            flags |= function.Node.Is(F.Generator) ? FunctionFlags.Generator : FunctionFlags.None;
        }

        var length = function.Kind == FunctionKind.Fields ? 0 : function.Node.Items!.TakeWhile(p => p.Kind is not (K.Rest or K.AssignPattern)).Count();
        LoadRealm();
        LoadEnv(_block);
        EmitClosure(function.Method, function.Name, length, flags, function.Index, key, kind);
    }

    // The realm and the variables around it are there already.
    private void EmitClosure(MethodInfo method, string name, int length, FunctionFlags flags, int index, LocalBuilder? key, int kind = 0)
    {
        _il.Emit(OpCodes.Ldftn, method);
        if (key is not null)
        {
            Load(key);
        }
        else
        {
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(FunctionInfo)));
            LoadText(name);
        }

        LoadInt(length);
        LoadInt((int)flags | index << FunctionInfo.FlagBits);
        _il.Emit(OpCodes.Ldsfld, _number);
        if (key is not null)
        {
            LoadInt(kind);
        }

        Do(key is not null ? nameof(Runtime.NamedClosure) : nameof(Runtime.Closure));
        if (!_isKept)
        {
            LoadSelf();
            Do(nameof(Runtime.KeepScript));
        }
    }

    // Variables

    private void Load(Variable variable)
    {
        if (variable.IsShared)
        {
            Load(EnvOf(variable));
            LoadInt(variable.Slot);
            _il.Emit(OpCodes.Ldelem_Ref);
        }
        else if (variable.IsSelf)
        {
            LoadSelf();
        }
        else if (PlaceOf(variable.Argument, _function.IsDirect) is >= 0 and var place)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)place);
        }
        else
        {
            Load(LocalOf(variable));
        }
    }

    private LocalBuilder EnvOf(Variable variable) => variable.Block.Function == _function ? variable.Block.Env! : _outer[variable.Block];

    private LocalBuilder LocalOf(Variable variable) => variable.Local ??= _il.DeclareLocal(TypeFor(variable.Kind));

    /// <summary>Stores something of the kind that the variable has.</summary>
    private void StoreInto(Variable variable, Action emitValue)
    {
        StoreOnly(variable, emitValue);
        if (variable.Arguments is { } arguments && !_isStarting)
        {
            Load(arguments);
            LoadInt(variable.Position);
            Load(variable);
            Convert(variable.Kind, Kind.Any);
            Do(variable.Block.Function.MapsArguments ? nameof(Runtime.SetMappedArgument) : nameof(Runtime.SetArgument));
        }
    }

    private void StoreOnly(Variable variable, Action emitValue)
    {
        if (variable.IsShared)
        {
            Load(EnvOf(variable));
            LoadInt(variable.Slot);
            emitValue();
            _il.Emit(OpCodes.Stelem_Ref);
            return;
        }

        emitValue();
        if (variable.IsSelf)
        {
            // The name of a function expression can't be changed.
            _il.Emit(OpCodes.Pop);
        }
        else if (PlaceOf(variable.Argument, _function.IsDirect) is >= 0 and var place)
        {
            _il.Emit(OpCodes.Starg_S, (byte)place);
        }
        else
        {
            Store(LocalOf(variable));
        }
    }

    /// <summary>Gives something that eval has declared for the function around it a value.</summary>
    private void StoreHoisted(Variable variable, Action emitValue, bool isFunction = false)
    {
        if (variable.IsShared)
        {
            StoreInto(variable, emitValue);
        }
        else if (variable.Block.Function.Kind != FunctionKind.Script)
        {
            Load(variable.Block.Names!);
            LoadText(variable.Name);
            emitValue();
            LoadInt(0);
            Do(nameof(Runtime.SetName));
        }
        else if (isFunction)
        {
            LoadRealm();
            LoadText(variable.Name);
            emitValue();
            Do(nameof(Runtime.SetGlobalFunction));
        }
        else
        {
            emitValue();
            LoadRealm();
            LoadText(variable.Name);
            Do(nameof(Runtime.SetOldGlobal));
        }
    }

    /// <summary>Finds the object that has a name, if with or eval is around it. Otherwise it is nothing, and then the name is a variable or global.</summary>
    private LocalBuilder? FindOwner(Node name)
    {
        if (!_binder.NamesOf.TryGetValue(name, out var objects))
        {
            return null;
        }

        var (owner, end) = (Take(), _il.DefineLabel());
        foreach (var names in objects)
        {
            Load(names);
            LoadText(name.Text!);
            Do(nameof(Runtime.FindName));
            if (names != objects[^1])
            {
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Brtrue, end);
                _il.Emit(OpCodes.Pop);
            }
        }

        _il.MarkLabel(end);
        Store(owner);
        return owner;
    }

    /// <summary>Gives a name in the code a value of the kind that it has.</summary>
    private void StoreName(Node name, Action emitValue)
    {
        var owner = FindOwner(name);
        StoreName(name, owner, emitValue);
        if (owner is not null)
        {
            Give(owner);
        }
    }

    /// <param name="name">The name.</param>
    /// <param name="owner">What <see cref="FindOwner"/> gave.</param>
    /// <param name="emitValue">Puts the value on the stack.</param>
    private void StoreName(Node name, LocalBuilder? owner, Action emitValue)
    {
        if (owner is not null)
        {
            var (given, isVariable, end) = (Take(), _il.DefineLabel(), _il.DefineLabel());
            emitValue();
            Store(given);
            Load(owner);
            _il.Emit(OpCodes.Brfalse, isVariable);
            Load(owner);
            LoadText(name.Text!);
            Load(given);
            LoadStrict();
            Do(nameof(Runtime.SetName));
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(isVariable);
            StoreName(name, null, () => Load(given));
            _il.MarkLabel(end);
            Give(given);
            return;
        }

        if (!_binder.VariableOf.TryGetValue(name, out var variable))
        {
            emitValue();
            LoadRealm();
            LoadText(name.Text!);
            LoadStrict();
            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
            Do(nameof(Runtime.SetGlobal));
            return;
        }

        var (isUnsafe, isConstant) = (_binder.Unsafe.Contains(name), _binder.Constants.Contains(name));
        if (!isUnsafe && !isConstant)
        {
            StoreInto(variable, emitValue);
            return;
        }

        var value = Take(TypeFor(variable.Kind));
        emitValue();
        Store(value);
        if (isUnsafe)
        {
            Load(variable);
            LoadText(name.Text!);
            Do(nameof(Runtime.CheckReady));
            _il.Emit(OpCodes.Pop);
        }

        if (!isConstant)
        {
            StoreInto(variable, () => Load(value));
        }
        else if (!variable.IsSelf || _function.IsStrict)
        {
            // Old scripts can try to change the name of a function expression, but nothing happens.
            Do(nameof(Runtime.CannotChange));
        }

        Give(value);
    }

    // Patterns

    /// <summary>Gives names, or anything else that = can change, their values.</summary>
    private void EmitPattern(Node target, LocalBuilder value)
    {
        switch (target.Kind)
        {
            case K.Ident:
                StoreName(target, () =>
                {
                    Load(value);
                    Convert(value.LocalType == D ? Kind.Number : Kind.Any, KindOf(target));
                });
                break;
            case K.Paren:
                EmitPattern(target.A!, value);
                break;
            case K.AssignPattern or K.Assign:
                EmitElement(target, () => Load(value));
                break;
            case K.ObjectPattern or K.Object:
                EmitObjectPattern(target, value);
                break;
            case K.ArrayPattern or K.Array when !Binder.IsShort(target):
                EmitLongPattern(target, value);
                break;
            case K.ArrayPattern or K.Array:
                var items = target.Items!;
                var hasRest = items.Count > 0 && items[^1].Kind is K.Rest or K.Spread;
                var taken = Take(typeof(object[]));
                LoadRealm();
                Load(value);
                LoadInt(items.Count - (hasRest ? 1 : 0));
                LoadInt(hasRest ? 1 : 0);
                Do(nameof(Runtime.Take));
                Store(taken);
                var part = Take();
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i].Kind == K.Hole)
                    {
                        continue;
                    }

                    Load(taken);
                    LoadInt(i);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    Store(part);
                    EmitPattern(items[i].Kind is K.Rest or K.Spread ? items[i].A! : items[i], part);
                }

                Give(part);
                Give(taken);
                break;
            default:
                var place = Prepare(target, isRead: false);
                StorePlace(place, () => Load(value));
                Give(place);
                break;
        }
    }

    private Kind KindOf(Node name) => _binder.VariableOf.TryGetValue(name, out var variable) ? variable.Kind : Kind.Any;

    /// <summary>Gives a part of a pattern its value, or its default. In a.b = c, a is found first, then the value and last c.</summary>
    private void EmitElement(Node item, Action emitValue)
    {
        var (target, other) = item.Kind is K.AssignPattern or K.Assign ? (item.A!, item.B) : (item, null);
        while (target.Kind == K.Paren)
        {
            target = target.A!;
        }

        Place? place = target.Kind is K.Dot or K.Index || _binder.NamesOf.ContainsKey(target) ? Prepare(target, isRead: false) : null;
        var part = Take();
        emitValue();
        Store(part);
        if (other is not null)
        {
            var hasValue = _il.DefineLabel();
            Load(part);
            _il.Emit(OpCodes.Brtrue, hasValue);
            EmitAny(other);
            Store(part);
            _il.MarkLabel(hasValue);
        }

        if (place is { } prepared)
        {
            StorePlace(prepared, () => Load(part));
            Give(prepared);
        }
        else
        {
            EmitPattern(target, part);
        }

        Give(part);
    }

    // Takes one value at a time, and tells what it takes them from if something goes wrong.
    private void EmitLongPattern(Node target, LocalBuilder value)
    {
        var kept = PutAway();
        var (steps, error, end) = (Take(typeof(Steps)), Take(), _il.DefineLabel());
        Load(value);
        Do(nameof(Runtime.Iterate));
        Store(steps);
        EmitGuarded(
            () =>
            {
                _jumps.Add(new() { IsOnlyNamed = true, Tries = _tries, Steps = steps });
                foreach (var item in target.Items!)
                {
                    if (item.Kind == K.Hole)
                    {
                        Load(steps);
                        _il.Emit(OpCodes.Callvirt, s_skip);
                        _il.Emit(OpCodes.Pop);
                    }
                    else if (item.Kind is K.Rest or K.Spread)
                    {
                        EmitElement(item.A!, () =>
                        {
                            LoadRealm();
                            Load(steps);
                            Do(nameof(Runtime.TakeRest));
                        });
                    }
                    else
                    {
                        EmitElement(item, () =>
                        {
                            Load(steps);
                            Do(nameof(Runtime.TakeNext));
                        });
                    }
                }

                _jumps.RemoveAt(_jumps.Count - 1);
                EmitClose(steps, isAwaiting: false);
            },
            end,
            () =>
            {
                Do(nameof(Runtime.Kept));
                Store(error);
            });
        EmitCloseAfterError(steps, isAwaiting: false);
        Load(error);
        Do(nameof(Runtime.Rethrow));
        _il.MarkLabel(end);
        Give(steps);
        Give(error);
        TakeBack(kept);
    }

    private void EmitObjectPattern(Node target, LocalBuilder value)
    {
        Load(value);
        Do(nameof(Runtime.CheckObject));
        _il.Emit(OpCodes.Pop);
        var items = target.Items!;
        var hasRest = items.Count > 0 && items[^1].Kind is K.Rest or K.Spread;
        var keys = new List<object>();
        foreach (var item in items)
        {
            if (item.Kind is K.Rest or K.Spread)
            {
                EmitElement(item.A!, EmitRest);
                continue;
            }

            LocalBuilder? key = null;
            if (item.Is(F.Computed))
            {
                key = Take();
                EmitAny(item.A!);
                Do(nameof(Runtime.ToKey));
                Store(key);
            }

            EmitElement(item.B!, () =>
            {
                Load(value);
                if (key is null)
                {
                    EmitGet(KeyOf(item.A!));
                }
                else
                {
                    Load(key);
                    Do(nameof(Runtime.GetIndex), O, O);
                }
            });
            if (hasRest)
            {
                keys.Add(key ?? (object)KeyOf(item.A!));
            }
            else if (key is not null)
            {
                Give(key);
            }
        }

        keys.OfType<LocalBuilder>().ToList().ForEach(Give);

        void EmitRest()
        {
            LoadRealm();
            Load(value);
            if (keys.Exists(k => k is LocalBuilder))
            {
                EmitKeys();
            }
            else
            {
                // The names are always the same, so they are kept.
                var (names, hasNames) = (NewPlace(typeof(object[])), _il.DefineLabel());
                _il.Emit(OpCodes.Ldsfld, names);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Brtrue, hasNames);
                _il.Emit(OpCodes.Pop);
                EmitKeys();
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stsfld, names);
                _il.MarkLabel(hasNames);
            }

            _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Copies)));
            Do(nameof(Runtime.Rest));
        }

        void EmitKeys()
        {
            LoadInt(keys.Count);
            _il.Emit(OpCodes.Newarr, O);
            for (var i = 0; i < keys.Count; i++)
            {
                _il.Emit(OpCodes.Dup);
                LoadInt(i);
                if (keys[i] is LocalBuilder local)
                {
                    Load(local);
                }
                else
                {
                    LoadText((string)keys[i]);
                }

                _il.Emit(OpCodes.Stelem_Ref);
            }
        }
    }

    /// <summary>The name of a property that isn't computed.</summary>
    public static string KeyOf(Node key) => key.Kind != K.Number ? key.Text!
        : key.Text!.EndsWith('n') ? Runtime.ToStr(Runtime.BigInt(key.Text[..^1].Replace("_", ""))) : Runtime.ToStr(NumberOf(key.Text));

    /// <summary>A number as it is written in the code. In old scripts, 010 is 8.</summary>
    internal static double NumberOf(string text) =>
        text.Length > 1 && text[0] == '0' && !text.AsSpan().ContainsAnyExceptInRange('0', '7') ? Runtime.ParseNumber($"0o{text}") : Runtime.ParseNumber(text);

    /// <summary>Reads a property of what is on the stack.</summary>
    private void EmitGet(string name)
    {
        LoadText(name);
        _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
        Do(nameof(Runtime.Get), O, S, typeof(Runtime.Site).MakeByRefType());
    }

    /// <summary>Sets a property, when the object and the value are on the stack.</summary>
    private void EmitSet(string name)
    {
        LoadText(name);
        LoadStrict();
        _il.Emit(OpCodes.Ldsflda, NewPlace(typeof(Runtime.Site)));
        Do(nameof(Runtime.Set));
    }

    // Classes

    private void EmitField(Node member)
    {
        if (member.A is null)
        {
            EmitStatements(member.B!.Items!);
            return;
        }

        _il.Emit(OpCodes.Ldarg_1);
        if (_binder.VariableOf.TryGetValue(member, out var key))
        {
            Load(key);
        }
        else
        {
            LoadText(KeyOf(member.A));
        }

        if (member.B is null)
        {
            LoadUndefined();
        }
        else if (member.Is(F.Computed) && Binder.Nameless(member.B) is not null)
        {
            var name = Take();
            Load(key!);
            Store(name);
            EmitNamed(member.B, name);
            Give(name);
        }
        else
        {
            EmitAny(member.B);
        }

        Do(nameof(Runtime.DefineField));
    }

    /// <summary>Makes a class. Without a name of its own, it gets the one in name.</summary>
    private void EmitClass(Node node, LocalBuilder? name = null)
    {
        var scope = _binder.ClassOf[node];
        var outer = OpenBlock(scope.Block);
        foreach (var variable in scope.Block.Variables.Values.Where(v => v.Name.StartsWith('#')))
        {
            StoreInto(variable, () =>
            {
                LoadText(variable.Name);
                Do(nameof(Runtime.NewPrivateName));
            });
        }

        var type = _il.DeclareLocal(typeof(JsFunction));
        var constructor = node.Items!.Find(Binder.IsConstructor);
        if (constructor is not null)
        {
            EmitClosure(_binder.FunctionOf[constructor.B!], FunctionFlags.CanConstruct, name);
        }
        else
        {
            var flags = FunctionFlags.CanConstruct | FunctionFlags.ClassConstructor | FunctionFlags.UsesNewTarget | (node.B is null ? FunctionFlags.None : FunctionFlags.Derived);
            LoadRealm();
            LoadUndefined();
            _classes.Add(node);
            EmitClosure(typeof(Runtime).GetMethod(nameof(Runtime.DefaultConstructor))!, node.A?.Text ?? node.Text ?? "", 0, flags, _binder.Functions.Count + _classes.Count - 1, name);
        }

        if (node.B is null)
        {
            LoadUndefined();
        }
        else
        {
            EmitAny(node.B);
        }

        LoadInt(node.B is null ? 0 : 1);
        Do(nameof(Runtime.DefineClass));
        Store(type);
        var key = Take();
        foreach (var member in node.Items)
        {
            if (member == constructor || member.A is null)
            {
                continue;
            }

            if (!member.Is(F.Method))
            {
                if (member.Is(F.Computed))
                {
                    StoreInto(scope.Block.Variables[$"[{member.Start}]"], () =>
                    {
                        EmitAny(member.A);
                        Do(nameof(Runtime.ToKey));
                    });
                }

                continue;
            }

            if (member.Is(F.Computed))
            {
                EmitAny(member.A);
                Do(nameof(Runtime.ToKey));
            }
            else if (member.A.Kind == K.PrivateName)
            {
                Load(_binder.VariableOf[member.A]);
            }
            else
            {
                LoadText(KeyOf(member.A));
            }

            Store(key);
            Load(type);
            Load(key);
            var kind = member.Is(F.Get) ? 1 : member.Is(F.Set) ? 2 : 0;
            EmitClosure(_binder.FunctionOf[member.B!], FunctionFlags.Method, member.Is(F.Computed) ? key : null, kind);
            LoadInt(kind);
            LoadInt(member.Is(F.Static) ? 1 : 0);
            Do(nameof(Runtime.DefineMember));
        }

        Give(key);
        if (scope.Fields is { } fields)
        {
            Load(type);
            EmitClosure(fields, FunctionFlags.Method);
            LoadInt(0);
            Do(nameof(Runtime.SetFields));
        }

        if (node.A is not null)
        {
            StoreInto(scope.Block.Variables[node.A.Text!], () => Load(type));
        }

        foreach (var member in node.Items)
        {
            if (scope.StaticMembers.TryGetValue(member, out var function))
            {
                Load(type);
                EmitClosure(function, FunctionFlags.Method);
                LoadInt(1);
                Do(nameof(Runtime.SetFields));
            }
        }

        _block = outer;
        Load(type);
    }
}
