namespace Pageside.Engine;

/// <summary>How a script has something outermost. The last ones win over the first, except for let and const, which nothing else can have the name of.</summary>
internal enum Outermost
{
    /// <summary>A function in a block, which in old code also is a var. It is left out if something else has the name.</summary>
    Old,
    Var,
    Function,
    Let,
    Const,
}

/// <summary>
/// What the scripts in an engine have outermost with let, const and class. All of them see it, but it isn't on the global object. Nothing is ever taken away.
/// </summary>
internal sealed class ScriptNames
{
    private readonly List<(string Name, object?[] Variables, int Slot, bool IsConst)> _all = [];
    private readonly Dictionary<string, int> _places = [];

    /// <summary>What a place in the code remembers when it has found a name here, and not on the global object.</summary>
    public readonly Shape Mark = Shape.NewRoot();

    public void Add(string name, object?[] variables, int slot, bool isConst)
    {
        _places.Add(name, _all.Count);
        _all.Add((name, variables, slot, isConst));
    }

    /// <summary>The place of a name, or -1 if no script has it.</summary>
    public int Find(string name) => _places.TryGetValue(name, out var place) ? place : -1;

    public object? Get(int place)
    {
        var (name, variables, slot, _) = _all[place];
        // The script that has it can add to a text in place, as long as nobody else has the text.
        return Runtime.Shared(Runtime.CheckReady(variables[slot], name));
    }

    public void Set(int place, object? value)
    {
        Get(place);
        var (_, variables, slot, isConst) = _all[place];
        if (isConst)
        {
            Runtime.CannotChange();
        }

        variables[slot] = value;
    }
}

// What is global: the names that scripts have outermost, and after them the properties of the global object.
public static unsafe partial class Runtime
{
    public static object? GetGlobal(Realm realm, string name, ref Site? site)
    {
        var (global, names) = (realm.Global, realm.Names);
        if (site is { } known)
        {
            if (ReferenceEquals(known.Shape, global.Shape))
            {
                return global.Slots[known.Place];
            }

            if (ReferenceEquals(known.Shape, names.Mark))
            {
                return names.Get(known.Place);
            }
        }

        var place = names.Find(name);
        if (place >= 0)
        {
            site = new() { Shape = names.Mark, Place = place };
            return names.Get(place);
        }

        place = global.Shape.Find(name);
        if (place < 0)
        {
            return global.Has(name) ? global.Get(name) : throw NotDefined(name);
        }

        if ((global.Shape.FlagsAt(place) & P.Accessor) != 0)
        {
            return CallGetter(global.Slots[place], global);
        }

        site = new() { Shape = global.Shape, Place = place };
        return global.Slots[place];
    }

    public static object? GetGlobalOrNothing(Realm realm, string name) => realm.Names.Find(name) is >= 0 and var place ? realm.Names.Get(place) : realm.Global.Get(name);

    public static void SetGlobal(object? value, Realm realm, string name, bool isStrict, ref Site? site)
    {
        var (global, names) = (realm.Global, realm.Names);
        if (site is { } known)
        {
            if (ReferenceEquals(known.Shape, global.Shape))
            {
                global.Slots[known.Place] = value;
                return;
            }

            if (ReferenceEquals(known.Shape, names.Mark))
            {
                names.Set(known.Place, value);
                return;
            }
        }

        var place = names.Find(name);
        if (place >= 0)
        {
            site = new() { Shape = names.Mark, Place = place };
            names.Set(place, value);
            return;
        }

        if (isStrict && !global.Has(name))
        {
            throw NotDefined(name);
        }

        if (!global.TrySet(name, value))
        {
            if (isStrict)
            {
                throw CannotSet(global, name);
            }
        }
        else if (global.Shape.Find(name) is >= 0 and var found && (global.Shape.FlagsAt(found) & (P.Accessor | P.Writable)) == P.Writable)
        {
            site = new() { Shape = global.Shape, Place = found };
        }
    }

    /// <summary>delete with a name that isn't a variable in the script.</summary>
    public static bool DeleteGlobal(Realm realm, string name) => realm.Names.Find(name) < 0 && realm.Global.Delete(name);

    /// <summary>Declares what a script has outermost. Either all of it is right, or nothing is declared.</summary>
    /// <param name="realm">The engine.</param>
    /// <param name="declared">The names. Before each is a number, which is how it is declared.</param>
    /// <param name="variables">Where let, const and classes are, in the same order as the names of them.</param>
    public static void DeclareGlobals(Realm realm, string declared, object?[]? variables)
    {
        var (global, names) = (realm.Global, realm.Names);
        var all = declared.Split('\0').Select(text => (Kind: (Outermost)(text[0] - '0'), Name: text[1..])).ToList();
        foreach (var (kind, name) in all)
        {
            var isOnGlobal = global.TryGetOwn(name, out _, out var flags);
            if (kind != Outermost.Old && names.Find(name) >= 0 || kind >= Outermost.Let && isOnGlobal && (flags & P.Configurable) == 0)
            {
                throw Error(realm.SyntaxErrorPrototype, $"'{name}' is declared already.");
            }
        }

        foreach (var (kind, name) in all)
        {
            if (kind == Outermost.Function && (global.TryGetOwn(name, out _, out var flags)
                ? (flags & P.Configurable) == 0 && (flags & (P.Accessor | P.Writable | P.Enumerable)) != (P.Writable | P.Enumerable) : !global.IsExtensible))
            {
                throw TypeError($"Cannot declare global function '{name}'");
            }
        }

        // What exists already keeps its value.
        foreach (var (kind, name) in all)
        {
            if (kind is Outermost.Var or Outermost.Old && names.Find(name) < 0 && !global.TryGetOwn(name, out _, out _)
                && !global.TryDefine(name, Descriptor.Of(null, FlagsOfGlobals(realm))) && kind == Outermost.Var)
            {
                throw TypeError($"Cannot declare global variable '{name}'");
            }
        }

        var slot = 0;
        foreach (var (kind, name) in all.Where(d => d.Kind >= Outermost.Let))
        {
            names.Add(name, variables!, ++slot, kind == Outermost.Const);
            if (global.Shape.Find(name) is >= 0 and var place)
            {
                // Places in the code that know where it is on the global object have to look again.
                global.Shape = global.Shape.With(place, global.Shape.FlagsAt(place));
            }
        }
    }

    // What eval declares can be deleted.
    private static P FlagsOfGlobals(Realm realm) => realm.IsEvaluating ? P.All : P.Writable | P.Enumerable;

    public static void SetGlobalFunction(Realm realm, string name, object? function)
    {
        if (!realm.Global.TryGetOwn(name, out _, out var flags) || (flags & P.Configurable) != 0)
        {
            realm.Global.Define(name, function, FlagsOfGlobals(realm));
        }
        else
        {
            realm.Global.Set(name, function);
        }
    }

    /// <summary>Gives the var that a function in a block also is the function, unless a script has something else with that name.</summary>
    public static void SetOldGlobal(object? function, Realm realm, string name)
    {
        if (realm.Names.Find(name) < 0)
        {
            realm.Global.TrySet(name, function);
        }
    }
}
