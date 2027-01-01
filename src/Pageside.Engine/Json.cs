using System.Globalization;
using System.Text;

namespace Pageside.Engine;

public sealed partial class Realm
{
    private void AddJson()
    {
        var json = new JsObject(ObjectPrototype);
        Global.Define("JSON", json, P.Hidden);
        Tag(json, "JSON");
        Method(json, "parse", 2, (_, a) =>
        {
            var isRevived = Runtime.IsCallable(a[1]);
            var reader = new JsonReader(this, Runtime.ToStr(a[0]), isRevived);
            var value = reader.Read();
            if (!isRevived)
            {
                return value;
            }

            var root = new JsObject(ObjectPrototype);
            root.Add("", value, P.All);
            return Revive(a[1]!, root, "", reader.Last);
        });
        Method(json, "rawJSON", 1, (_, a) =>
        {
            var text = Runtime.ToStr(a[0]);
            if (text is "" or [' ' or '\t' or '\n' or '\r' or '{' or '[', ..] or [.., ' ' or '\t' or '\n' or '\r'])
            {
                throw Runtime.Error(SyntaxErrorPrototype, "JSON.rawJSON takes one value that isn't an object or an array, without space around it");
            }

            new JsonReader(this, text).Read();
            var raw = new JsRawJson();
            raw.Add("rawJSON", text, P.Enumerable);
            raw.PreventExtensions();
            return raw;
        });
        Method(json, "isRawJSON", 1, (_, a) => Runtime.Box(a[0] is JsRawJson));
        Method(json, "stringify", 3, (_, a) => new JsonWriter(this, a[1], a[2]).Write(a[0]));
    }

    private object? Revive(object revive, JsObject holder, string key, JsonSource? source)
    {
        Runtime.EnsureStack();
        var value = holder.Get(key);
        // The function can have put something else there.
        source = source is not null && Runtime.SameValue(source.Value, value) ? source : null;
        if (value is JsObject o)
        {
            var keys = Runtime.IsArray(o) ? Places(Runtime.LengthOf(o)) : o.OwnKeys().OfType<string>().Where(o.IsEnumerable).ToList();
            foreach (var name in keys)
            {
                if (Revive(revive, o, name, source?.Inside?.GetValueOrDefault(name)) is { } changed)
                {
                    o.TryDefine(name, Descriptor.Of(changed, P.All));
                }
                else
                {
                    o.Delete(name);
                }
            }
        }

        var context = new JsObject(ObjectPrototype);
        if (value is not JsObject && source is not null)
        {
            context.Add("source", source.Text, P.All);
        }

        return Runtime.Call(revive, holder, key, value, context);

        static IEnumerable<string> Places(double length)
        {
            for (var i = 0.0; i < length; i++)
            {
                yield return Runtime.ToStr(i);
            }
        }
    }
}

/// <summary>What JSON.rawJSON gives, which is written as it is.</summary>
internal sealed class JsRawJson() : JsObject(null);

/// <summary>How a value was written, for the function that JSON.parse can be given.</summary>
/// <param name="Value">What it became.</param>
/// <param name="Text">How it was written, if it isn't an object or an array.</param>
/// <param name="Inside">What is in an object or an array.</param>
internal sealed record JsonSource(object? Value, string? Text, Dictionary<string, JsonSource>? Inside);

internal ref struct JsonReader(Realm realm, string text, bool hasSources = false)
{
    // Where text ends, or has something that can't be copied as it is.
    private static readonly System.Buffers.SearchValues<char> s_special = System.Buffers.SearchValues.Create([.. Enumerable.Range(0, ' ').Select(i => (char)i), '"', '\\']);

    private int _position;

    private JsException Unexpected() => Runtime.Error(realm.SyntaxErrorPrototype,
        _position >= text.Length ? "Unexpected end of JSON input" : $"Unexpected token '{text[_position]}' in JSON at position {_position}");

    private char Next()
    {
        while (_position < text.Length && text[_position] is ' ' or '\n' or '\r' or '\t')
        {
            _position++;
        }

        return _position < text.Length ? text[_position] : '\0';
    }

    public object? Read()
    {
        var value = ReadValue();
        Next();
        return _position < text.Length ? throw Unexpected() : value;
    }

    /// <summary>How the last value was written, if somebody wants to know.</summary>
    public JsonSource? Last { get; private set; }

    private object? ReadValue()
    {
        if (!hasSources)
        {
            return ReadValue(null);
        }

        Next();
        var (start, inside) = (_position, new Dictionary<string, JsonSource>());
        var value = ReadValue(inside);
        Last = new(value, value is JsObject ? null : text[start.._position], inside);
        return value;
    }

    private object? ReadValue(Dictionary<string, JsonSource>? inside)
    {
        switch (Next())
        {
            case '{':
                // Anyone can have written the text, and it can be deeper than what there is room for.
                Runtime.EnsureStack();
                var o = new JsObject(realm.ObjectPrototype);
                _position++;
                if (Next() == '}')
                {
                    _position++;
                    return o;
                }

                while (true)
                {
                    var key = Next() == '"' ? ReadText() : throw Unexpected();
                    if (Next() != ':')
                    {
                        throw Unexpected();
                    }

                    _position++;
                    var value = ReadValue();
                    o.Define(key, value);
                    if (inside is not null)
                    {
                        inside[key] = Last!;
                    }

                    var next = Next();
                    if (next is not (',' or '}'))
                    {
                        throw Unexpected();
                    }

                    _position++;
                    if (next == '}')
                    {
                        return o;
                    }
                }

            case '[':
                Runtime.EnsureStack();
                var array = new JsArray(realm.ArrayPrototype, []);
                _position++;
                if (Next() == ']')
                {
                    _position++;
                    return array;
                }

                while (true)
                {
                    array.Push(ReadValue());
                    inside?.Add(Runtime.ToStr(array.Count - 1), Last!);
                    var next = Next();
                    if (next is not (',' or ']'))
                    {
                        throw Unexpected();
                    }

                    _position++;
                    if (next == ']')
                    {
                        return array;
                    }
                }

            case '"':
                return ReadText();
            case 't' when Eat("true"): return Runtime.True;
            case 'f' when Eat("false"): return Runtime.False;
            case 'n' when Eat("null"): return Null.Value;
            case '-' or >= '0' and <= '9':
                return ReadNumber();
            default:
                throw Unexpected();
        }
    }

    private object ReadNumber()
    {
        var start = _position;
        _position += text[_position] == '-' ? 1 : 0;
        if (_position < text.Length && text[_position] == '0')
        {
            _position++;
        }
        else
        {
            ReadDigits();
        }

        if (_position < text.Length && text[_position] == '.')
        {
            _position++;
            ReadDigits();
        }

        if (_position < text.Length && text[_position] is 'e' or 'E')
        {
            _position++;
            _position += _position < text.Length && text[_position] is '+' or '-' ? 1 : 0;
            ReadDigits();
        }

        return Runtime.Box(double.Parse(text.AsSpan(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    private void ReadDigits()
    {
        var start = _position;
        while (_position < text.Length && char.IsAsciiDigit(text[_position]))
        {
            _position++;
        }

        if (_position == start)
        {
            throw Unexpected();
        }
    }

    private JsException UnexpectedBefore()
    {
        _position--;
        return Unexpected();
    }

    private bool Eat(string word)
    {
        if (string.CompareOrdinal(text, _position, word, 0, word.Length) != 0)
        {
            return false;
        }

        _position += word.Length;
        return true;
    }

    private string ReadText()
    {
        var start = ++_position;
        var length = text.AsSpan(start).IndexOfAny(s_special);
        if (length >= 0 && text[start + length] == '"')
        {
            _position = start + length + 1;
            return text.Substring(start, length);
        }

        var value = new StringBuilder();
        while (_position < text.Length && text[_position] != '"')
        {
            var c = text[_position++];
            if (c != '\\')
            {
                value.Append(c >= ' ' ? c : throw UnexpectedBefore());
                continue;
            }

            c = _position < text.Length ? text[_position++] : throw Unexpected();
            switch (c)
            {
                case 'n': value.Append('\n'); break;
                case 't': value.Append('\t'); break;
                case 'r': value.Append('\r'); break;
                case 'b': value.Append('\b'); break;
                case 'f': value.Append('\f'); break;
                case '"' or '\\' or '/': value.Append(c); break;
                case 'u' when _position + 4 <= text.Length && int.TryParse(text.AsSpan(_position, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code):
                    value.Append((char)code);
                    _position += 4;
                    break;
                default: throw UnexpectedBefore();
            }
        }

        if (_position >= text.Length)
        {
            throw Unexpected();
        }

        _position++;
        return value.ToString();
    }
}

internal sealed class JsonWriter
{
    private readonly StringBuilder _text = new();
    private readonly Realm _realm;
    private readonly object? _replace;
    private readonly List<object>? _only;
    private readonly string _space;
    private readonly List<JsObject> _inside = [];

    public JsonWriter(Realm realm, object? replace, object? space)
    {
        _realm = realm;
        if (Runtime.IsCallable(replace))
        {
            _replace = replace;
        }
        else if (Runtime.IsArray(replace))
        {
            _only = [];
            var seen = new HashSet<string>();
            var names = (JsObject)replace!;
            var count = Runtime.LengthOf(names);
            for (var i = 0.0; i < count; i++)
            {
                if (Runtime.GetIndex(names, i) is var name and (string or double or JsWrapper { Value: string or double }) && Runtime.ToStr(name) is var text && seen.Add(text))
                {
                    _only.Add(text);
                }
            }
        }

        space = space switch { JsWrapper { Value: double } => Runtime.Box(Runtime.ToNumber(space)), JsWrapper { Value: string } => Runtime.ToStr(space), _ => space };
        _space = space is double width ? new(' ', (int)Math.Clamp(Runtime.ToInteger(width), 0, 10)) : space is string indent ? indent[..Math.Min(10, indent.Length)] : "";
    }

    public string? Write(object? value)
    {
        JsObject? holder = null;
        if (_replace is not null)
        {
            holder = new(_realm.ObjectPrototype);
            holder.Add("", value, P.All);
        }

        return Write(holder, "", value) ? _text.ToString() : null;
    }

    private bool Write(JsObject? holder, object key, object? value)
    {
        if (value is JsObject or System.Numerics.BigInteger && Runtime.Get(value, "toJSON") is var convert && Runtime.IsCallable(convert))
        {
            value = Runtime.Call(convert, value, Name());
        }

        if (_replace is not null)
        {
            value = Runtime.Call(_replace, holder, Name(), value);
        }

        value = value is JsWrapper wrapper ? wrapper.Value switch
        {
            double => Runtime.Box(Runtime.ToNumber(value)),
            string => Runtime.ToStr(value),
            bool or System.Numerics.BigInteger => wrapper.Value,
            _ => value,
        } : value;
        switch (value)
        {
            case null or JsSymbol:
                return false;
            case Null:
                _text.Append("null");
                return true;
            case bool truth:
                _text.Append(truth ? "true" : "false");
                return true;
            case double number:
                _text.Append(double.IsFinite(number) ? Runtime.ToStr(number) : "null");
                return true;
            case string or Rope:
                Quote(Runtime.ToStr(value));
                return true;
            case JsRawJson raw:
                _text.Append(Runtime.ToStr(raw.Get("rawJSON")));
                return true;
            case JsObject inner when !Runtime.IsCallable(inner):
                WriteObject(inner);
                return true;
            case JsObject:
                return false;
            default:
                throw Runtime.TypeError("Do not know how to serialize a BigInt");
        }

        // The number of a place in an array is only made into text if somebody is told about it.
        object Name() => key is double ? Runtime.ToStr(key) : key;
    }

    private void WriteObject(JsObject o)
    {
        Runtime.EnsureStack();
        if (_inside.Contains(o))
        {
            throw Runtime.TypeError("Converting circular structure to JSON");
        }

        _inside.Add(o);
        var isFirst = true;
        var isArray = Runtime.IsArray(o);
        _text.Append(isArray ? '[' : '{');
        if (isArray)
        {
            var length = Runtime.LengthOf(o);
            for (var i = 0.0; i < length; i++)
            {
                Separate(ref isFirst);
                if (!Write(o, Runtime.Box(i), Runtime.GetIndex(o, i)))
                {
                    _text.Append("null");
                }
            }
        }
        else
        {
            // What is there from the start is written, even if something is taken away meanwhile.
            IReadOnlyList<object> keys = _only is not null ? _only : o.GetType() == typeof(JsObject) ? o.Shape.Shown : o.OwnKeys().Where(k => k is string && o.IsEnumerable(k)).ToList();
            foreach (var key in keys)
            {
                var (length, wasFirst) = (_text.Length, isFirst);
                var value = o.Get(key);
                Separate(ref isFirst);
                Quote((string)key);
                _text.Append(_space.Length > 0 ? ": " : ":");
                if (!Write(o, key, value))
                {
                    _text.Length = length;
                    isFirst = wasFirst;
                }
            }
        }

        _inside.RemoveAt(_inside.Count - 1);
        if (!isFirst)
        {
            NewLine();
        }

        _text.Append(isArray ? ']' : '}');
    }

    private void Separate(ref bool isFirst)
    {
        if (!isFirst)
        {
            _text.Append(',');
        }

        isFirst = false;
        NewLine();
    }

    private void NewLine()
    {
        if (_space.Length > 0)
        {
            _text.Append('\n').Insert(_text.Length, _space, _inside.Count);
        }
    }

    private void Quote(string value)
    {
        _text.Append('"');
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var isAlone = char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(value[i - 1]));
            if (c is not ('"' or '\\' or < ' ') && !isAlone)
            {
                continue;
            }

            _text.Append(value, start, i - start);
            start = i + 1;
            _text.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                _ => $"\\u{(int)c:x4}",
            });
        }

        _text.Append(value, start, value.Length - start).Append('"');
    }
}
