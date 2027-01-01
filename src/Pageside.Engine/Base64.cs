using System.Runtime.InteropServices;

namespace Pageside.Engine;

/// <summary>Bytes as text, for Uint8Array: base64, and two digits for each byte.</summary>
internal static class ByteText
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private static readonly sbyte[] s_values = [.. Enumerable.Range(0, 128).Select(c => (sbyte)Alphabet.IndexOf((char)c, StringComparison.Ordinal))];

    /// <summary>What to do with the last characters, when they aren't four.</summary>
    internal enum Last { Loose, Strict, StopBeforePartial }

    /// <summary>What was read, and how far. What is right before an error is there too.</summary>
    internal readonly record struct Result(int Read, List<byte> Bytes, string? Error);

    private static int SkipSpace(string text, int at)
    {
        while (at < text.Length && text[at] is ' ' or '\t' or '\n' or '\f' or '\r')
        {
            at++;
        }

        return at;
    }

    public static Result ReadBase64(string text, bool isForUrl, Last last, int most = int.MaxValue)
    {
        var (bytes, read, bits, count, at) = (new List<byte>(), 0, 0, 0, 0);
        if (most == 0)
        {
            return new(0, bytes, null);
        }

        while (true)
        {
            at = SkipSpace(text, at);
            if (at == text.Length)
            {
                if (count == 0)
                {
                    return new(at, bytes, null);
                }

                return last == Last.StopBeforePartial ? new(read, bytes, null)
                    : last == Last.Strict || count == 1 ? new(read, bytes, "The base64 text ends too early") : End();
            }

            var c = text[at++];
            if (c == '=')
            {
                if (count < 2)
                {
                    return new(read, bytes, "There is a '=' too early in the base64 text");
                }

                at = SkipSpace(text, at);
                if (count == 2)
                {
                    if (at == text.Length)
                    {
                        return new(read, bytes, last == Last.StopBeforePartial ? null : "There should be another '=' in the base64 text");
                    }

                    at = text[at] == '=' ? SkipSpace(text, at + 1) : at;
                }

                return at < text.Length ? new(read, bytes, "There is something after the end of the base64 text")
                    : last == Last.Strict && (bits & (count == 2 ? 15 : 3)) != 0 ? new(read, bytes, "The last character of the base64 text has bits that don't belong to a byte") : End();
            }

            c = !isForUrl ? c : c switch { '-' => '+', '_' => '/', '+' or '/' => ' ', _ => c };
            var value = c < 128 ? s_values[c] : -1;
            if (value < 0)
            {
                return new(read, bytes, $"'{text[at - 1]}' can't be in a base64 text");
            }

            var room = most - bytes.Count;
            if (room == 1 && count == 2 || room == 2 && count == 3)
            {
                return new(read, bytes, null);
            }

            bits = bits << 6 | value;
            if (++count == 4)
            {
                bytes.AddRange([(byte)(bits >> 16), (byte)(bits >> 8), (byte)bits]);
                (bits, count, read) = (0, 0, at);
                if (bytes.Count == most)
                {
                    return new(read, bytes, null);
                }
            }
        }

        Result End()
        {
            bytes.AddRange(count == 2 ? [(byte)(bits >> 4)] : [(byte)(bits >> 10), (byte)(bits >> 2)]);
            return new(text.Length, bytes, null);
        }
    }

    public static Result ReadHex(string text, int most = int.MaxValue)
    {
        var bytes = new List<byte>();
        if (text.Length % 2 != 0)
        {
            return new(0, bytes, "The text should have two characters for each byte");
        }

        var at = 0;
        for (; at < text.Length && bytes.Count < most; at += 2)
        {
            if (!char.IsAsciiHexDigit(text[at]) || !char.IsAsciiHexDigit(text[at + 1]))
            {
                return new(at, bytes, $"'{text.AsSpan(at, 2)}' isn't a byte");
            }

            bytes.Add(Convert.FromHexString(text.AsSpan(at, 2))[0]);
        }

        return new(at, bytes, null);
    }

    public static string WriteBase64(ReadOnlySpan<byte> bytes, bool isForUrl, bool isPadded)
    {
        var text = Convert.ToBase64String(bytes);
        text = isForUrl ? text.Replace('+', '-').Replace('/', '_') : text;
        return isPadded ? text : text.TrimEnd('=');
    }
}

public sealed partial class Realm
{
    private static string Among(JsObject? options, string name, ReadOnlySpan<string> texts) => options?.Get(name) switch
    {
        null => texts[0],
        var value when (value is string or Rope ? Runtime.ToStr(value) : "") is { Length: > 0 } text && texts.Contains(text) => text,
        var other => throw Runtime.TypeError($"{Runtime.Describe(other)} can't be the option {name}"),
    };

    private static JsObject? GivenOptions(object? options) => options is null ? null : options as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(options)} can't be options");

    private void AddByteText()
    {
        var type = _typedTypes[NumberKind.Uint8];
        var p = (JsObject)type.Get("prototype")!;
        static JsTyped Self(object? self) => self as JsTyped is { Kind: NumberKind.Uint8 } typed ? typed : throw Runtime.TypeError("this is not a Uint8Array");
        static JsTyped Attached(JsTyped typed) => typed.IsOutside ? throw Runtime.TypeError("The Uint8Array has lost its buffer") : typed;
        static string Text(object? value) => value is string or Rope ? Runtime.ToStr(value) : throw Runtime.TypeError($"{Runtime.Describe(value)} is not a string");
        static (bool, ByteText.Last) Ways(object? given)
        {
            var options = GivenOptions(given);
            var isForUrl = Among(options, "alphabet", ["base64", "base64url"]) == "base64url";
            return (isForUrl, Among(options, "lastChunkHandling", ["loose", "strict", "stop-before-partial"]) switch { "strict" => ByteText.Last.Strict, "loose" => ByteText.Last.Loose, _ => ByteText.Last.StopBeforePartial });
        }

        JsTyped Made(ByteText.Result result)
        {
            Check(result);
            var made = NewTyped(NumberKind.Uint8, result.Bytes.Count);
            CollectionsMarshal.AsSpan(result.Bytes).CopyTo(made.Bytes);
            return made;
        }

        // What is right is written even if there is an error after it.
        JsObject Written(JsTyped to, ByteText.Result result)
        {
            CollectionsMarshal.AsSpan(result.Bytes).CopyTo(to.Bytes);
            Check(result);
            var answer = new JsObject(ObjectPrototype);
            answer.Add("read", Runtime.Box(result.Read), P.All);
            answer.Add("written", Runtime.Box(result.Bytes.Count), P.All);
            return answer;
        }

        void Check(ByteText.Result result)
        {
            if (result.Error is { } error)
            {
                throw Runtime.Error(SyntaxErrorPrototype, error);
            }
        }

        Method(type, "fromBase64", 1, (_, a) => Text(a[0]) is var text && Ways(a[1]) is var (isForUrl, last) ? Made(ByteText.ReadBase64(text, isForUrl, last)) : null);
        Method(type, "fromHex", 1, (_, a) => Made(ByteText.ReadHex(Text(a[0]))));
        Method(p, "setFromBase64", 1, (self, a) =>
        {
            var (to, text, (isForUrl, last)) = (Self(self), Text(a[0]), Ways(a[1]));
            return Written(to, ByteText.ReadBase64(text, isForUrl, last, Attached(to).Length));
        });
        Method(p, "setFromHex", 1, (self, a) =>
        {
            var (to, text) = (Self(self), Text(a[0]));
            return Written(to, ByteText.ReadHex(text, Attached(to).Length));
        });
        Method(p, "toBase64", 0, (self, a) =>
        {
            var (from, options) = (Self(self), GivenOptions(a[0]));
            var isForUrl = Among(options, "alphabet", ["base64", "base64url"]) == "base64url";
            var isPadded = !Runtime.Truthy(options?.Get("omitPadding"));
            return ByteText.WriteBase64(Attached(from).Bytes, isForUrl, isPadded);
        });
        Method(p, "toHex", 0, (self, _) => Convert.ToHexStringLower(Attached(Self(self)).Bytes));
    }
}
