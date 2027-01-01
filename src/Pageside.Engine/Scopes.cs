namespace Pageside.Engine;

/// <summary>What eval has declared with var or function in the function around it, when that had no such variable.</summary>
internal sealed class EvalNames() : JsObject(null);

// Names that can be in an object, because there is a with or an eval around them.
public static unsafe partial class Runtime
{
    public static object? ObjectOfWith(object? value) =>
        IsNullish(value) ? throw TypeError($"Cannot convert {ToStr(value)} to object") : ToObject(value);

    /// <summary>Gives the object back if it has the name. What eval declares has no object until it has declared something.</summary>
    public static object? FindName(object? names, string name)
    {
        if (names is null or EvalNames)
        {
            return names is EvalNames declared && declared.TryGetOwn(name, out _, out _) ? declared : null;
        }

        var target = (JsObject)names;
        return target.Has(name) && !(target.Get(JsSymbol.Unscopables) is JsObject hidden && Truthy(hidden.Get(name))) ? target : null;
    }

    public static object? GetName(object? owner, string name, bool isStrict)
    {
        var target = (JsObject)owner!;
        return target is EvalNames || target.Has(name) ? target.Get(name) : isStrict ? throw NotDefined(name) : null;
    }

    public static void SetName(object? owner, string name, object? value, bool isStrict)
    {
        var target = (JsObject)owner!;
        // Others can tell if it is asked, so that is done in code that isn't strict too.
        if (!target.Has(name) && isStrict)
        {
            throw NotDefined(name);
        }

        if (!target.TrySet(name, value) && isStrict)
        {
            throw CannotSet(target, name);
        }
    }

    public static bool DeleteName(object? owner, Realm realm, string name, bool isVariable) =>
        owner is JsObject target ? target.Delete(name) : !isVariable && DeleteGlobal(realm, name);

    /// <summary>What this is when a name is called.</summary>
    public static object? ThisOf(object? owner) => owner is EvalNames ? null : owner;

    /// <summary>Declares names for the function around an eval. They are kept in one of its variables.</summary>
    public static void DeclareNames(object?[] variables, int slot, string names)
    {
        var declared = (JsObject)(variables[slot] ??= new EvalNames());
        foreach (var name in names.Split('\0'))
        {
            if (!declared.TryGetOwn(name, out _, out _))
            {
                declared.Define(name, null);
            }
        }
    }

    /// <summary>Calls something that is named eval. If it is the real one, the code that it is given sees the variables around it.</summary>
    /// <param name="function">What it is.</param>
    /// <param name="self">What this is, if it is something else.</param>
    /// <param name="count">How many arguments there are.</param>
    /// <param name="a">The first.</param>
    /// <param name="b">The second.</param>
    /// <param name="c">The third.</param>
    /// <param name="more">The rest.</param>
    /// <param name="caller">The function that it is in.</param>
    /// <param name="variables">The variables around it.</param>
    /// <param name="around">What they are called.</param>
    public static object? Eval(object? function, object? self, int count, object? a, object? b, object? c, object?[]? more, JsFunction caller, object?[]? variables, string around) =>
        ReferenceEquals(function, caller.Realm.Eval) ? Evaluate(a, caller, variables, around) : Call(function, self, count, a, b, c, more);

    public static object? EvalList(object? function, object? self, JsArray arguments, JsFunction caller, object?[]? variables, string around) =>
        ReferenceEquals(function, caller.Realm.Eval) ? Evaluate(arguments.Length > 0 ? arguments.Get("0") : null, caller, variables, around) : CallList(function, self, arguments);

    private static object? Evaluate(object? code, JsFunction caller, object?[]? variables, string around) =>
        code is string or Rope ? caller.Realm.Run(code.ToString()!, variables, around) : code;

    private static JsException NotDefined(string name) => Error(Realm.Current.ReferenceErrorPrototype, $"{name} is not defined");
}
