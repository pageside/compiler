namespace Pageside.Engine;

// import() of something that isn't known until the program runs. There are no files here to find it in, so what the engine is a part of has to say what it is.
public sealed partial class Realm
{
    /// <summary>What has been imported, or is on its way, by its name and type.</summary>
    private readonly Dictionary<(string Name, string? Type), JsPromise> _modules = [];

    internal Func<string, string?, object?>? Importer { get; set; }

    internal void Import(string name, string? type, JsPromise promise)
    {
        if (!_modules.TryGetValue((name, type), out var module))
        {
            _modules[(name, type)] = module = new(this);
            // The code after import() runs first. What is loaded can also import what asks for it, and that shouldn't load it again.
            Jobs.Enqueue(() =>
            {
                var depth = Depth;
                try
                {
                    module.Settle(Importer?.Invoke(name, type) ?? throw Runtime.TypeError($"Cannot find module '{name}'"), isRejected: false);
                }
                catch (Exception e)
                {
                    _modules.Remove((name, type));
                    module.Reject(Caught(e, depth));
                }
            });
        }

        module.React(new Reaction((isRejected, value) =>
        {
            if (isRejected)
            {
                promise.Reject(value);
            }
            else
            {
                promise.Resolve(value);
            }
        }));
    }
}

public static unsafe partial class Runtime
{
    public static object? Import(object? name, object? options)
    {
        var realm = Realm.Current;
        var (promise, depth) = (new JsPromise(realm), realm.Depth);
        try
        {
            realm.Import(ToStr(name), TypeOfImport(options), promise);
        }
        catch (Exception e)
        {
            promise.Reject(realm.Caught(e, depth));
        }

        return promise;
    }

    // { with: { type: 'json' } }
    private static string? TypeOfImport(object? options)
    {
        var with = options is null ? null : options is JsObject given ? given.Get("with") : throw TypeError("The second argument of import() must be an object");
        if (with is null)
        {
            return null;
        }

        var attributes = with as JsObject ?? throw TypeError("The 'with' option of import() must be an object");
        var all = new List<(string Name, string Value)>();
        foreach (var name in attributes.OwnKeys().OfType<string>())
        {
            if (attributes.TryGetOwn(name, out _, out var flags) && (flags & P.Enumerable) != 0)
            {
                all.Add((name, attributes.Get(name) switch
                {
                    string text => text,
                    Rope rope => rope.ToString(),
                    _ => throw TypeError($"The import attribute '{name}' must be a string"),
                }));
            }
        }

        return all.Find(a => a.Name != "type") is { Name: { } other } ? throw TypeError($"The import attribute '{other}' is not supported") : all.Select(a => a.Value).FirstOrDefault();
    }
}
