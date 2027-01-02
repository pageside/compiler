using System.Globalization;
using Pageside.Compiler;

namespace Pageside.Engine;

/// <summary>
/// Writes down which variables that can be seen from an eval, and where they are, so that what it is given can be compiled later. There is a line for each
/// function and each block, from the outermost: what it is, a letter for everything that is so, and then the variables in the same way.
/// </summary>
internal static class Surroundings
{
    private const char Function = 'F', Parameters = 'P', Body = 'V', Other = 'B';

    /// <param name="block">Where the eval is.</param>
    /// <param name="isStrict">Whether the code there is strict.</param>
    public static string Write(Block block, bool isStrict)
    {
        var lines = new List<string>();
        for (var at = block; at is not null; at = at.Parent)
        {
            var function = at.Function;
            var kind = at == function.Block ? Parameters : at == function.VarBlock ? Body : Other;
            if (kind != Other || at.Shared > 0)
            {
                lines.Add(string.Join(' ', [$"{kind}", $"{at.Shared}", .. at.Variables.Values.Where(v => v.IsShared).Select(v =>
                    $"{v.Name} {v.Slot}{Letters((v.IsLexical, 'l'), (v.IsConst, 'c'), (v.IsCaught, 'e'), (v.IsSelf, 's'))}{(v.Arguments is null ? "" : $"p{v.Position}")}")]));
            }

            if (kind == Parameters)
            {
                lines.Add($"{Function} {(int)function.Kind}{Letters((function == block.Function ? isStrict : function.IsStrict, 's'), (function.IsDerived, 'd'), (function.IsClassConstructor, 'c'), (function.HasSuper, 'm'),
                    (function.IsOpen, 'o'), (function.VarBlock != at && !function.IsOpen, 'b'))}");
            }
        }

        lines.Reverse();
        return string.Join('\n', lines);

        static string Letters(params ReadOnlySpan<(bool Is, char Letter)> all)
        {
            var text = "";
            foreach (var (isSo, letter) in all)
            {
                text += isSo ? letter : "";
            }

            return text;
        }
    }

    /// <summary>Makes blocks like those that were written, and gives the one where the eval is.</summary>
    public static Block Read(string text)
    {
        FunctionScope? function = null;
        Block? block = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ');
            var (number, letters) = Parse(parts[1]);
            if (line[0] == Function)
            {
                function = new()
                {
                    Parent = function,
                    Kind = (FunctionKind)number,
                    Node = new(K.Function, 0) { Flags = letters.Contains('m') ? F.Method : default, Items = [] },
                    IsStrict = letters.Contains('s'),
                    IsDerived = letters.Contains('d'),
                    IsClassConstructor = letters.Contains('c'),
                };
                function.VarBlock = letters.Contains('o') ? Binder.VarBlockAround(block!) : letters.Contains('b') ? new(null, function, 0) : null!;
                continue;
            }

            block = new(block, function!, 0) { Shared = number };
            function!.MapsArguments = true;
            if (line[0] == Parameters)
            {
                function!.Block = block;
                function.VarBlock ??= block;
            }
            else if (line[0] == Body)
            {
                function!.VarBlock = block;
            }

            for (var i = 2; i < parts.Length; i += 2)
            {
                var variable = block.Declare(parts[i]);
                (variable.Slot, letters) = Parse(parts[i + 1]);
                // Nobody knows if they have got their values when the eval runs, so that is always checked.
                (variable.IsLexical, variable.ReadyFrom) = (letters.Contains('l'), int.MaxValue);
                // Other code can add to a text in it, so whoever reads it has to tell.
                variable.IsGrowing = true;
                (variable.IsConst, variable.IsCaught, variable.IsSelf) = (letters.Contains('c'), letters.Contains('e'), letters.Contains('s'));
                if (variable.Name is Binder.NamesOfWith or Binder.NamesOfEval)
                {
                    block.Names = variable;
                }

                if (letters.IndexOf('p') is >= 0 and var position)
                {
                    (variable.Arguments, variable.Position) = (block.Declare(Binder.ArgumentsOfFunction), int.Parse(letters[(position + 1)..], CultureInfo.InvariantCulture));
                }
            }
        }

        return block!;

        static (int Number, string Letters) Parse(string text)
        {
            var end = text.AsSpan().IndexOfAnyExceptInRange('0', '9');
            return end < 0 ? (int.Parse(text, CultureInfo.InvariantCulture), "") : (int.Parse(text[..end], CultureInfo.InvariantCulture), text[end..]);
        }
    }

    /// <summary>The names with # in the classes around a block.</summary>
    public static IEnumerable<string> PrivateNamesIn(Block? block)
    {
        for (; block is not null; block = block.Parent)
        {
            foreach (var name in block.Variables.Keys.Where(name => name[0] == '#'))
            {
                yield return name;
            }
        }
    }
}
