using System.Buffers;
using System.Collections.Concurrent;

namespace Pageside.Engine;

/// <summary>A regular expression made into steps that are run on a text. When a step doesn't fit, it goes back to the latest place where it could have done something else.</summary>
internal sealed class RegexProgram
{
    private enum Op
    {
        /// <summary>The whole expression fits.</summary>
        Match,
        Char, Text, Set, WideSet, SetBack,
        /// <summary>Goes on, but can come back and go to another place.</summary>
        Split,
        Jump,
        /// <summary>Goes to another place if the next character isn't in a set.</summary>
        Unless,
        Save,
        /// <summary>As many as possible of one set: the set, the least, the most, and if it can take fewer when the rest doesn't fit.</summary>
        Run, WideRun,
        /// <summary>As few as possible of one set.</summary>
        Lazy,
        /// <summary>Loops with more in them: they count, and remember where each turn began.</summary>
        LoopStart, Loop, LoopEnd,
        Back,
        Start, End, LineStart, LineEnd, Boundary, NoBoundary,
        Look, LookEnd, NotLook, NotLookEnd,
    }

    // What the last part of a choice means, when it isn't the least place that a run can go back to.
    private const int Plain = -1;

    [ThreadStatic]
    private static int[]? t_stack;

    [ThreadStatic]
    private static int[]? t_registers;

    /// <summary>
    /// How much has been done since it was checked if the script is to stop, about as many as the characters that have been looked at.
    /// It goes on from one place in the text to the next, and from one match to the next, since each of them can be short.
    /// </summary>
    [ThreadStatic]
    private static int t_work;

    private const int Often = 1 << 16;

    private static readonly ConcurrentDictionary<(string Source, string Flags), RegexProgram> s_programs = new();
    private static int s_count;

    private readonly int[] _code;
    private readonly CharSet[] _sets;
    private readonly string[] _texts;
    private readonly int[][] _groups;
    private readonly int _registerCount;
    private readonly bool _isUnicode, _isAtStart, _canStartAtEnd;

    // How to find where it can begin.
    private readonly string? _prefix;
    private readonly CharSet? _first;
    private readonly SearchValues<char>? _firstValues;
    private readonly bool _isFirstInverted;

    /// <summary>How long a match is when all of it is found at once, because the expression is only a text or one of some characters. Otherwise 0.</summary>
    private readonly int _foundLength;

    private RegexProgram(string source, string flags)
    {
        var (node, count, names) = RegexReader.Read(source, flags);
        (GroupCount, Names, _isUnicode) = (count, names, flags.Contains('u') || flags.Contains('v'));
        var writer = new Writer(_isUnicode, count);
        writer.Write(node, CharSet.Empty, isBack: false);
        writer.Add(Op.Match);
        (_code, _sets, _texts, _groups, _registerCount) = ([.. writer.Code], [.. writer.Sets], [.. writer.Texts], [.. writer.Groups], writer.RegisterCount);

        _isAtStart = (Op)_code[0] == Op.Start;
        // What comes after the first part, if there is nothing else.
        var isAlone = !_isUnicode && _code.Length == 3;
        if (_code[0] == (int)Op.Text)
        {
            _prefix = _texts[_code[1]];
            _foundLength = isAlone ? _prefix.Length : 0;
        }
        else if (writer.First(node) is { CanPass: false } first)
        {
            _canStartAtEnd = first.IsEnd;
            _first = UnitsOf(first.Set);
            var inverted = _first.Inverted().And(CharSet.Of((0, char.MaxValue)));
            _firstValues = ValuesOf(_first) ?? ValuesOf(inverted);
            _isFirstInverted = _firstValues is not null && ValuesOf(_first) is null;
            _foundLength = isAlone && (Op)_code[0] is Op.Char or Op.Set ? 1 : 0;
        }
    }

    /// <summary>All matches in a text, and where the last one began.</summary>
    internal sealed record Matches(string Text, object?[] All, int Last);

    private readonly Matches?[] _matches = new Matches?[8];

    /// <summary>Where the matches in a text are kept, together with those of others.</summary>
    internal ref Matches? MatchesOf(string text) => ref _matches[text.Length == 0 ? 0 : text.Length + text[0] & 7];

    /// <summary>How many groups there are, without the whole match.</summary>
    public int GroupCount { get; }

    /// <summary>The names of groups. More than one group can have the same.</summary>
    public List<(string Name, int Number)> Names { get; }

    /// <summary>Reads an expression. If it is wrong, there is an exception that says how.</summary>
    public static RegexProgram Get(string source, string flags)
    {
        if (s_programs.TryGetValue((source, flags), out var program))
        {
            return program;
        }

        if (Interlocked.Increment(ref s_count) % 5000 == 0)
        {
            s_programs.Clear();
        }

        return s_programs[(source, flags)] = new(source, flags);
    }

    private static SearchValues<char>? ValuesOf(CharSet set)
    {
        var count = 0;
        for (var i = 0; i < set.Ranges.Length; i += 2)
        {
            count += set.Ranges[i + 1] - set.Ranges[i] + 1;
            if (count > 256 || set.Ranges[i + 1] > char.MaxValue)
            {
                return null;
            }
        }

        var characters = new List<char>(count);
        for (var i = 0; i < set.Ranges.Length; i += 2)
        {
            for (var c = set.Ranges[i]; c <= set.Ranges[i + 1]; c++)
            {
                characters.Add((char)c);
            }
        }

        return SearchValues.Create(characters.ToArray());
    }

    // The first of the UTF-16 that a character has.
    private static CharSet UnitsOf(CharSet set) => set.Overlaps(0x10000, CharSet.Max) ? set.With(CharSet.Of((0xd800, 0xdbff))) : set;

    // Finding

    /// <summary>Finds the first match from a place. Where it and its groups begin and end is written in places, with -1 for those that aren't a part of it.</summary>
    public bool TryFind(string text, int from, bool isSticky, Span<int> places)
    {
        if (_foundLength > 0 && !isSticky)
        {
            from = FindStart(text, from);
            if (from < 0)
            {
                return false;
            }

            Rest(t_work + 1);
            (places[0], places[1]) = (from, from + _foundLength);
            return true;
        }

        var registers = t_registers;
        if (registers is null || registers.Length < _registerCount)
        {
            t_registers = registers = new int[Math.Max(32, _registerCount)];
        }

        if (t_stack is { Length: > 1 << 20 })
        {
            t_stack = null;
        }

        registers.AsSpan(0, _registerCount).Fill(-1);
        if (_isUnicode && from > 0 && from < text.Length && char.IsLowSurrogate(text[from]) && char.IsHighSurrogate(text[from - 1]))
        {
            from--;
        }

        for (; ; from++)
        {
            if (!isSticky)
            {
                from = FindStart(text, from);
                if (from < 0)
                {
                    return false;
                }
            }

            if (Run(text, from, registers))
            {
                registers[0] = from;
                registers.AsSpan(0, Math.Min(places.Length, GroupCount * 2 + 2)).CopyTo(places);
                return true;
            }

            if (isSticky || from >= text.Length)
            {
                return false;
            }

            from += _isUnicode && char.IsHighSurrogate(text[from]) && from + 1 < text.Length && char.IsLowSurrogate(text[from + 1]) ? 1 : 0;
        }
    }

    private int FindStart(string text, int from)
    {
        if (_isAtStart)
        {
            return from == 0 ? 0 : -1;
        }

        if (_prefix is not null)
        {
            return text.IndexOf(_prefix, from, StringComparison.Ordinal);
        }

        if (_first is null)
        {
            return from <= text.Length ? from : -1;
        }

        var rest = text.AsSpan(from);
        var at = -1;
        if (_firstValues is not null)
        {
            at = _isFirstInverted ? rest.IndexOfAnyExcept(_firstValues) : rest.IndexOfAny(_firstValues);
        }
        else
        {
            for (var i = 0; i < rest.Length; i++)
            {
                if (_first.Contains(rest[i]))
                {
                    at = i;
                    break;
                }
            }
        }

        if (at < 0)
        {
            return _canStartAtEnd ? text.Length : -1;
        }

        // A character of two parts isn't begun in the middle.
        at += from;
        return _isUnicode && at > from && char.IsLowSurrogate(text[at]) && char.IsHighSurrogate(text[at - 1]) ? FindStart(text, at + 1) : at;
    }

    // Running

    private static int CharAt(string text, int position, out int length)
    {
        var c = text[position];
        if (char.IsHighSurrogate(c) && position + 1 < text.Length && char.IsLowSurrogate(text[position + 1]))
        {
            length = 2;
            return char.ConvertToUtf32(c, text[position + 1]);
        }

        length = 1;
        return c;
    }

    // Where it is after one character of a set, or -1.
    private static int Take(string text, int position, CharSet set, bool isWide)
    {
        if (position >= text.Length)
        {
            return -1;
        }

        var length = 1;
        return set.Contains(isWide ? CharAt(text, position, out length) : text[position]) ? position + length : -1;
    }

    private static void Push(ref int[] stack, ref int top, int a, int b, int c)
    {
        if (top + 3 > stack.Length)
        {
            if (stack.Length > 1 << 24)
            {
                t_stack = null;
                throw Runtime.RangeError("The regular expression is too large for the text");
            }

            Array.Resize(ref stack, stack.Length * 2);
            t_stack = stack;
        }

        stack[top] = a;
        stack[top + 1] = b;
        stack[top + 2] = c;
        top += 3;
    }

    // What a register was is kept, so that it is there again if this turns out to be the wrong way.
    private static void Keep(ref int[] stack, ref int top, int[] registers, int register, int value)
    {
        Push(ref stack, ref top, ~register, registers[register], 0);
        registers[register] = value;
    }

    private bool Run(string text, int position, int[] registers)
    {
        var (code, sets) = (_code, _sets);
        var stack = t_stack ??= new int[3 * 256];
        var (top, pc, work) = (0, 0, t_work);
        while (true)
        {
            // Those that fit go on to the next, and the others go out of the switch.
            switch ((Op)code[pc])
            {
                case Op.Match:
                    registers[1] = position;
                    Rest(work + 1 + top / 3);
                    return true;

                case Op.Char:
                    if (position < text.Length && text[position] == code[pc + 1])
                    {
                        position++;
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.Text:
                    var expected = _texts[code[pc + 1]];
                    if (text.AsSpan(position).StartsWith(expected))
                    {
                        position += expected.Length;
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.Set:
                    if (position < text.Length && sets[code[pc + 1]].Contains(text[position]))
                    {
                        position++;
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.WideSet:
                    if (Take(text, position, sets[code[pc + 1]], isWide: true) is >= 0 and var after)
                    {
                        position = after;
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.SetBack:
                    if (position == 0)
                    {
                        break;
                    }

                    var start = _isUnicode && position > 1 && char.IsLowSurrogate(text[position - 1]) && char.IsHighSurrogate(text[position - 2]) ? position - 2 : position - 1;
                    if (sets[code[pc + 1]].Contains(position - start == 2 ? char.ConvertToUtf32(text[start], text[start + 1]) : text[start]))
                    {
                        position = start;
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.Split:
                    Push(ref stack, ref top, code[pc + 1], position, Plain);
                    pc += 2;
                    continue;

                case Op.Jump:
                    work++;
                    pc = code[pc + 1];
                    continue;

                case Op.Unless:
                    pc = Take(text, position, sets[code[pc + 1]], _isUnicode) >= 0 ? pc + 3 : code[pc + 2];
                    continue;

                case Op.Save:
                    Keep(ref stack, ref top, registers, code[pc + 1], position);
                    pc += 2;
                    continue;

                case Op.Run or Op.WideRun:
                    {
                        var (set, min, max, begin, isWide) = (sets[code[pc + 1]], code[pc + 2], code[pc + 3], position, (Op)code[pc] == Op.WideRun);
                        var least = position;
                        var count = 0;
                        if (isWide)
                        {
                            for (; count < max && Take(text, position, set, true) is >= 0 and var next; position = next)
                            {
                                least = ++count == min ? next : least;
                            }
                        }
                        else
                        {
                            var end = max < text.Length - position ? position + max : text.Length;
                            while (position < end && set.Contains(text[position]))
                            {
                                position++;
                            }

                            count = position - begin;
                            least = begin + min;
                        }

                        work += count;
                        if (count < min)
                        {
                            break;
                        }

                        pc += 5;
                        if (code[pc - 1] != 0 && position > least)
                        {
                            Push(ref stack, ref top, pc, position, least);
                        }

                        continue;
                    }

                case Op.Lazy:
                    {
                        var (set, min, max) = (sets[code[pc + 1]], code[pc + 2], code[pc + 3]);
                        var count = 0;
                        while (count < min && Take(text, position, set, _isUnicode) is >= 0 and var next)
                        {
                            position = next;
                            count++;
                        }

                        work += count;
                        if (count < min)
                        {
                            break;
                        }

                        if (count < max)
                        {
                            Push(ref stack, ref top, pc, position, Plain - 1 - Math.Min(count, int.MaxValue - 4));
                        }

                        pc += 4;
                        continue;
                    }

                case Op.LoopStart:
                    registers[code[pc + 1] + 2] = -1;
                    Keep(ref stack, ref top, registers, code[pc + 1], 0);
                    pc += 2;
                    continue;

                case Op.Loop:
                    {
                        // The register, the least, the most, if it is greedy, the first group and the last, where it ends, and what a turn can begin with.
                        var (register, min, max, isGreedy) = (code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4] != 0);
                        var count = registers[register];
                        if (count >= max)
                        {
                            pc = code[pc + 7];
                            continue;
                        }

                        if (count >= min)
                        {
                            if (code[pc + 8] >= 0 && Take(text, position, sets[code[pc + 8]], _isUnicode) < 0)
                            {
                                pc = code[pc + 7];
                                continue;
                            }

                            if (!isGreedy && registers[register + 2] != 1)
                            {
                                // It comes back here to take one more.
                                Push(ref stack, ref top, pc, position, Plain);
                                Push(ref stack, ref top, ~(register + 2), 1, 0);
                                pc = code[pc + 7];
                                continue;
                            }

                            if (isGreedy)
                            {
                                Push(ref stack, ref top, code[pc + 7], position, Plain);
                            }
                            else
                            {
                                registers[register + 2] = -1;
                            }
                        }

                        Keep(ref stack, ref top, registers, register, count + 1);
                        Keep(ref stack, ref top, registers, register + 1, position);
                        for (var i = code[pc + 5] * 2; i < code[pc + 6] * 2; i++)
                        {
                            if (registers[i] >= 0)
                            {
                                Keep(ref stack, ref top, registers, i, -1);
                            }
                        }

                        pc += 9;
                        continue;
                    }

                case Op.LoopEnd:
                    {
                        // A turn that takes nothing isn't one, if it didn't have to be there.
                        var (register, min) = (code[pc + 1], code[pc + 2]);
                        if (registers[register + 1] == position)
                        {
                            if (registers[register] > min)
                            {
                                break;
                            }

                            Keep(ref stack, ref top, registers, register, min);
                        }

                        work++;
                        pc = code[pc + 3];
                        continue;
                    }

                case Op.Back:
                    var behind = position;
                    var isSame = IsSame(text, ref position, registers, _groups[code[pc + 1]], (code[pc + 2] & 1) != 0, (code[pc + 2] & 2) != 0);
                    // Many are compared at the same time.
                    work += Math.Abs(position - behind) >> 4;
                    if (isSame)
                    {
                        pc += 3;
                        continue;
                    }

                    break;

                case Op.Start:
                    if (position == 0)
                    {
                        pc++;
                        continue;
                    }

                    break;

                case Op.End:
                    if (position == text.Length)
                    {
                        pc++;
                        continue;
                    }

                    break;

                case Op.LineStart:
                    if (position == 0 || text[position - 1] is '\n' or '\r' or '\u2028' or '\u2029')
                    {
                        pc++;
                        continue;
                    }

                    break;

                case Op.LineEnd:
                    if (position == text.Length || text[position] is '\n' or '\r' or '\u2028' or '\u2029')
                    {
                        pc++;
                        continue;
                    }

                    break;

                case Op.Boundary or Op.NoBoundary:
                    var word = sets[code[pc + 1]];
                    if ((position > 0 && word.Contains(text[position - 1]) != (position < text.Length && word.Contains(text[position]))
                        || position == 0 && text.Length > 0 && word.Contains(text[0])) == ((Op)code[pc] == Op.Boundary))
                    {
                        pc += 2;
                        continue;
                    }

                    break;

                case Op.Look:
                    registers[code[pc + 1]] = top;
                    registers[code[pc + 1] + 1] = position;
                    pc += 2;
                    continue;

                case Op.LookEnd:
                    {
                        // It isn't tried in other ways, but what its groups were before has to be kept.
                        var to = registers[code[pc + 1]];
                        work += (top - to) / 3;
                        for (var i = to; i < top; i += 3)
                        {
                            if (stack[i] < 0)
                            {
                                (stack[to], stack[to + 1], stack[to + 2]) = (stack[i], stack[i + 1], stack[i + 2]);
                                to += 3;
                            }
                        }

                        top = to;
                        position = registers[code[pc + 1] + 1];
                        pc += 2;
                        continue;
                    }

                case Op.NotLook:
                    registers[code[pc + 1]] = top;
                    Push(ref stack, ref top, code[pc + 2], position, Plain);
                    pc += 3;
                    continue;

                case Op.NotLookEnd:
                    for (var bottom = registers[code[pc + 1]]; top > bottom; work++)
                    {
                        top -= 3;
                        if (stack[top] < 0)
                        {
                            registers[~stack[top]] = stack[top + 1];
                        }
                    }

                    break;
            }

            // It didn't fit. A script that is to stop does it even if this takes forever.
            if (++work >= Often)
            {
                work = 0;
                Runtime.CheckStopped();
            }

            while (true)
            {
                if (top == 0)
                {
                    t_work = work;
                    return false;
                }

                top -= 3;
                var (at, place, least) = (stack[top], stack[top + 1], stack[top + 2]);
                if (at < 0)
                {
                    registers[~at] = place;
                    continue;
                }

                if (least == Plain)
                {
                    (pc, position) = (at, place);
                    break;
                }

                if (least >= 0)
                {
                    // A run gives back one character.
                    place--;
                    if (!_isUnicode)
                    {
                        if ((Op)code[at] == Op.Char)
                        {
                            while (place > least && text[place] != code[at + 1])
                            {
                                place--;
                            }
                        }
                    }
                    else if (place > least && char.IsLowSurrogate(text[place]) && char.IsHighSurrogate(text[place - 1]))
                    {
                        place--;
                    }

                    if (place > least)
                    {
                        stack[top + 1] = place;
                        top += 3;
                    }

                    (pc, position) = (at, place);
                    break;
                }

                // One that takes few takes one more.
                var taken = Plain - 1 - least + 1;
                if (Take(text, place, sets[code[at + 1]], _isUnicode) is >= 0 and var more)
                {
                    if (taken < code[at + 3])
                    {
                        Push(ref stack, ref top, at, more, Plain - 1 - Math.Min(taken, int.MaxValue - 4));
                    }

                    (pc, position) = (at + 4, more);
                    break;
                }
            }
        }
    }

    private static void Rest(int work)
    {
        if (work >= Often)
        {
            work = 0;
            Runtime.CheckStopped();
        }

        t_work = work;
    }

    private bool IsSame(string text, ref int position, int[] registers, int[] groups, bool ignoresCase, bool isBack)
    {
        foreach (var group in groups)
        {
            var (from, to) = (registers[group * 2], registers[group * 2 + 1]);
            if (from < 0 || to < 0)
            {
                continue;
            }

            var length = to - from;
            var at = isBack ? position - length : position;
            if (at < 0 || at + length > text.Length)
            {
                return false;
            }

            var before = text.AsSpan(from, length);
            var now = text.AsSpan(at, length);
            if (!before.SequenceEqual(now))
            {
                if (!ignoresCase)
                {
                    return false;
                }

                for (var i = 0; i < length; i++)
                {
                    var (a, b) = ((int)before[i], (int)now[i]);
                    if (_isUnicode && i + 1 < length && char.IsSurrogatePair(before[i], before[i + 1]) && char.IsSurrogatePair(now[i], now[i + 1]))
                    {
                        (a, b) = (char.ConvertToUtf32(before[i], before[i + 1]), char.ConvertToUtf32(now[i], now[i + 1]));
                        i++;
                    }

                    if (a != b && Casing.Canonical(a, _isUnicode) != Casing.Canonical(b, _isUnicode))
                    {
                        return false;
                    }
                }
            }

            position = isBack ? at : at + length;
            return true;
        }

        return true;
    }

    // Writing the steps

    /// <summary>What a part can begin with: a character of a set, the end of the text, or anything if it can take nothing.</summary>
    /// <remarks>With a condition, such as \b, it matters what comes before or after even if it takes nothing.</remarks>
    private readonly record struct Beginning(CharSet Set, bool CanPass, bool IsEnd = false, bool HasCondition = false);

    private sealed class Writer(bool isUnicode, int groupCount)
    {
        public readonly List<int> Code = [];
        public readonly List<CharSet> Sets = [];
        public readonly List<string> Texts = [];
        public readonly List<int[]> Groups = [];

        public int RegisterCount { get; private set; } = groupCount * 2 + 2;

        public void Add(Op op, params ReadOnlySpan<int> values)
        {
            Code.Add((int)op);
            Code.AddRange(values);
        }

        private int NumberOf(CharSet set)
        {
            var number = Sets.IndexOf(set);
            if (number < 0)
            {
                number = Sets.Count;
                Sets.Add(set);
            }

            return number;
        }

        private int Registers(int count) => (RegisterCount += count) - count;

        // Whether characters of two parts have to be read as one.
        private bool IsWide(CharSet set) => isUnicode && (set.Overlaps(0xd800, 0xdfff) || set.Overlaps(0x10000, CharSet.Max));

        public Beginning First(RegexNode node)
        {
            Runtime.EnsureStack();
            switch (node)
            {
                case RegexNode.Char c: return new(CharSet.Of(c.Code), false);
                case RegexNode.Set set: return new(set.Characters, false);
                case RegexNode.Group group: return First(group.Inner);
                case RegexNode.Place { Kind: PlaceKind.End }: return new(CharSet.Empty, false, true);
                case RegexNode.Place { Kind: PlaceKind.LineEnd }: return new(CharSet.LineEnd, false, true);
                case RegexNode.Repeat repeat:
                    var inner = First(repeat.Inner);
                    return repeat.Max == 0 ? new(CharSet.Empty, true) : inner with { CanPass = inner.CanPass || repeat.Min == 0 };
                case RegexNode.Sequence sequence:
                    return First(sequence.Items, 0);
                case RegexNode.Choice choice:
                    var all = new Beginning(CharSet.Empty, false);
                    foreach (var item in choice.Items)
                    {
                        var one = First(item);
                        all = new(all.Set.With(one.Set), all.CanPass || one.CanPass, all.IsEnd || one.IsEnd, all.HasCondition || one.HasCondition);
                    }

                    return all;
                case RegexNode.Back: return new(CharSet.All, true, HasCondition: true);
                default: return new(CharSet.Empty, true, HasCondition: true);
            }
        }

        private Beginning First(List<RegexNode> items, int from)
        {
            var all = new Beginning(CharSet.Empty, true);
            for (var i = from; i < items.Count && all.CanPass; i++)
            {
                var one = First(items[i]);
                all = new(all.Set.With(one.Set), one.CanPass, all.IsEnd || one.IsEnd, all.HasCondition || one.HasCondition);
            }

            return all;
        }

        /// <summary>Writes a part. What can come after it is known if it can't be anything.</summary>
        public void Write(RegexNode node, CharSet? next, bool isBack)
        {
            Runtime.EnsureStack();
            switch (node)
            {
                case RegexNode.Char c when isBack:
                    Add(Op.SetBack, NumberOf(CharSet.Of(c.Code)));
                    break;
                case RegexNode.Char c when isUnicode && c.Code is >= 0xd800 and < 0xe000:
                    Add(Op.WideSet, NumberOf(CharSet.Of(c.Code)));
                    break;
                case RegexNode.Char c when c.Code > char.MaxValue:
                    Add(Op.Text, Texts.Count);
                    Texts.Add(char.ConvertFromUtf32(c.Code));
                    break;
                case RegexNode.Char c:
                    Add(Op.Char, c.Code);
                    break;
                case RegexNode.Set set:
                    Add(isBack ? Op.SetBack : IsWide(set.Characters) ? Op.WideSet : Op.Set, NumberOf(set.Characters));
                    break;
                case RegexNode.Sequence sequence:
                    WriteSequence(sequence.Items, next, isBack);
                    break;
                case RegexNode.Choice choice:
                    WriteChoice(choice, next, isBack);
                    break;
                case RegexNode.Group group:
                    Add(Op.Save, group.Number * 2 + (isBack ? 1 : 0));
                    Write(group.Inner, next, isBack);
                    Add(Op.Save, group.Number * 2 + (isBack ? 0 : 1));
                    break;
                case RegexNode.Repeat { Max: 0 }:
                    break;
                case RegexNode.Repeat repeat:
                    WriteRepeat(repeat, next, isBack);
                    break;
                case RegexNode.Back back:
                    Add(Op.Back, Groups.Count, (back.IgnoresCase ? 1 : 0) + (isBack ? 2 : 0));
                    Groups.Add(back.Groups);
                    break;
                case RegexNode.Place { Kind: PlaceKind.Boundary or PlaceKind.NoBoundary } place:
                    Add(place.Kind == PlaceKind.Boundary ? Op.Boundary : Op.NoBoundary, NumberOf(place.Word));
                    break;
                case RegexNode.Place place:
                    Add(place.Kind switch { PlaceKind.Start => Op.Start, PlaceKind.End => Op.End, PlaceKind.LineStart => Op.LineStart, _ => Op.LineEnd });
                    break;
                case RegexNode.Look look:
                    var register = Registers(2);
                    Add(look.IsNegative ? Op.NotLook : Op.Look, register);
                    var end = Code.Count;
                    if (look.IsNegative)
                    {
                        Code.Add(0);
                    }

                    Write(look.Inner, CharSet.Empty, look.IsBehind);
                    Add(look.IsNegative ? Op.NotLookEnd : Op.LookEnd, register);
                    if (look.IsNegative)
                    {
                        Code[end] = Code.Count;
                    }

                    break;
            }
        }

        private void WriteSequence(List<RegexNode> items, CharSet? next, bool isBack)
        {
            if (isBack)
            {
                for (var i = items.Count - 1; i >= 0; i--)
                {
                    Write(items[i], null, true);
                }

                return;
            }

            for (var i = 0; i < items.Count; i++)
            {
                // Letters in a row are compared all at once.
                var end = i;
                while (end < items.Count && items[end] is RegexNode.Char c && !(isUnicode && c.Code is >= 0xd800 and < 0xe000))
                {
                    end++;
                }

                if (end - i > 1)
                {
                    Add(Op.Text, Texts.Count);
                    Texts.Add(string.Concat(items[i..end].Select(c => ((RegexNode.Char)c).Code is var code && code > char.MaxValue ? char.ConvertFromUtf32(code) : ((char)code).ToString())));
                    i = end - 1;
                    continue;
                }

                var rest = First(items, i + 1);
                Write(items[i], !rest.CanPass ? rest.Set : next is null || rest.HasCondition ? null : rest.Set.With(next), false);
            }
        }

        private void WriteChoice(RegexNode.Choice choice, CharSet? next, bool isBack)
        {
            var ends = new List<int>();
            for (var i = 0; i < choice.Items.Count; i++)
            {
                var isLast = i == choice.Items.Count - 1;
                int? skip = null, other = null;
                if (!isLast)
                {
                    if (!isBack && First(choice.Items[i]) is { CanPass: false, IsEnd: false } first)
                    {
                        Add(Op.Unless, NumberOf(first.Set), 0);
                        skip = Code.Count - 1;
                    }

                    Add(Op.Split, 0);
                    other = Code.Count - 1;
                }

                Write(choice.Items[i], next, isBack);
                if (!isLast)
                {
                    Add(Op.Jump, 0);
                    ends.Add(Code.Count - 1);
                    Code[other!.Value] = Code.Count;
                    if (skip is { } from)
                    {
                        Code[from] = Code.Count;
                    }
                }
            }

            foreach (var end in ends)
            {
                Code[end] = Code.Count;
            }
        }

        private void WriteRepeat(RegexNode.Repeat repeat, CharSet? next, bool isBack)
        {
            var one = repeat.Inner switch { RegexNode.Set s => s.Characters, RegexNode.Char c => CharSet.Of(c.Code), _ => null };
            if (one is not null && !isBack)
            {
                if (repeat.IsGreedy)
                {
                    // If what comes after can't be one of these, there is no use in trying with fewer.
                    var canGiveBack = next is null || !one.And(next).IsEmpty;
                    Add(IsWide(one) ? Op.WideRun : Op.Run, NumberOf(one), repeat.Min, repeat.Max, canGiveBack ? 1 : 0);
                }
                else
                {
                    Add(Op.Lazy, NumberOf(one), repeat.Min, repeat.Max);
                }

                return;
            }

            var first = First(repeat.Inner);
            if (repeat is { Min: 0, Max: 1 } && !first.CanPass && !isBack)
            {
                if (repeat.IsGreedy)
                {
                    int? skip = null;
                    if (!first.IsEnd)
                    {
                        Add(Op.Unless, NumberOf(first.Set), 0);
                        skip = Code.Count - 1;
                    }

                    Add(Op.Split, 0);
                    var end = Code.Count - 1;
                    Write(repeat.Inner, next, false);
                    Code[end] = Code.Count;
                    if (skip is { } from)
                    {
                        Code[from] = Code.Count;
                    }

                    return;
                }
            }

            var register = Registers(3);
            Add(Op.LoopStart, register);
            var start = Code.Count;
            Add(Op.Loop, register, repeat.Min, repeat.Max, repeat.IsGreedy ? 1 : 0, repeat.First, repeat.Last, 0, first.CanPass || first.IsEnd || isBack ? -1 : NumberOf(first.Set));
            var exit = Code.Count - 2;
            Write(repeat.Inner, first.CanPass || first.IsEnd || next is null ? null : first.Set.With(next), isBack);
            Add(Op.LoopEnd, register, repeat.Min, start);
            Code[exit] = Code.Count;
        }
    }
}
