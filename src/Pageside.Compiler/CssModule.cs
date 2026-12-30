using System.Text;

namespace Pageside.Compiler;

/// <summary>Gives the classes in a *.module.css names that no other file has, and tells JavaScript about them.</summary>
internal sealed class CssModule
{
    private readonly string _prefix, _source;

    // The names in the order that they come, and what each class is composed of.
    private readonly List<string> _names = [];
    private readonly Dictionary<string, List<string>> _composed = [];
    private readonly List<string> _imports = [];

    // Animations and such that are defined in the file. The others are for all files.
    private readonly HashSet<string> _keyframes = [], _counters = [], _containers = [];

    /// <param name="prefix">What the names begin with. It has to be the same each time the file is built.</param>
    /// <param name="source">All that is in the file.</param>
    private CssModule(string prefix, string source) => (_prefix, _source) = (prefix, source);

    /// <returns>The CSS with the new names, and an ES module that exports them.</returns>
    /// <exception cref="SyntaxException">There is no selector after :global or :local.</exception>
    public static (Stylesheet Sheet, string Script) Read(string path, string source, string prefix)
    {
        var module = new CssModule(prefix, source);
        var sheet = CssParser.Parse(path, source, module.Localize);
        module.FindNames(sheet.Nodes);
        module.Rename(sheet.Nodes);
        return (sheet, module.Script());
    }

    private string Local(string name)
    {
        if (!_names.Contains(name))
        {
            _names.Add(name);
        }

        return _prefix + name;
    }

    // Selectors

    private List<CssToken> Localize(List<CssToken> tokens) => Localize(tokens, false);

    private List<CssToken> Localize(List<CssToken> tokens, bool isGlobal)
    {
        var result = new List<CssToken>();
        var isGlobalHere = isGlobal;
        for (var i = 0; i < tokens.Count; i++)
        {
            var (token, next) = (tokens[i], i + 1 < tokens.Count ? tokens[i + 1] : null);
            if (token.Kind == C.Colon && next is not null && (next.Is(C.Function, "global") || next.Is(C.Function, "local")))
            {
                var inside = Localize(next.Items!, next.Is(C.Function, "global"));
                if (inside.Count > 0)
                {
                    inside[0].HasSpace = token.HasSpace;
                }

                result.AddRange(inside);
                i++;
            }
            else if (token.Kind == C.Colon && next is not null && (next.Is(C.Ident, "global") || next.Is(C.Ident, "local")))
            {
                // It is so for the rest of the selector.
                isGlobalHere = next.Is(C.Ident, "global");
                i++;
                if (result is [] or [.., { Kind: C.Comma }] && (i + 1 == tokens.Count || tokens[i + 1].Kind == C.Comma))
                {
                    // Other tools let it be for all that is in the rule. Without an error, all of that would only be left out.
                    throw new SyntaxException($"There has to be a selector after ':{next.Text}', such as ':{next.Text} .title'.", _source, token.Start);
                }
            }
            else if (token.IsDelim('.') && next is { Kind: C.Ident, HasSpace: false })
            {
                result.Add(token);
                result.Add(next);
                next.Text = isGlobalHere ? next.Text : Local(next.Text);
                i++;
            }
            else
            {
                if (token.Kind == C.Hash && !isGlobalHere)
                {
                    token.Text = Local(token.Text);
                }
                else if (token.Kind == C.Comma)
                {
                    isGlobalHere = isGlobal;
                }
                else if (token.Kind is C.Function or C.Parens)
                {
                    token.Items = Localize(token.Items!, isGlobalHere);
                }

                result.Add(token);
            }
        }

        return result;
    }

    // Properties

    private void FindNames(List<CssNode> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case CssAtRule at:
                    if (at.Name.EndsWith("keyframes", StringComparison.Ordinal) || at.Name == "counter-style")
                    {
                        (at.Name == "counter-style" ? _counters : _keyframes).UnionWith(at.Prelude.Where(t => t.Kind is C.Ident or C.String).Select(t => t.Text));
                    }

                    FindNames(at.Items ?? []);
                    break;
                case CssRule rule:
                    FindNames(rule.Items);
                    break;
                case CssDeclaration { Name: "container-name" or "container" } container:
                    _containers.UnionWith(container.Value.TakeWhile(t => !t.IsDelim('/')).Where(t => t.Kind == C.Ident && t.Text is not ("none" or "inherit" or "initial" or "unset" or "revert")).Select(t => t.Text));
                    break;
            }
        }
    }

    private void Rename(List<CssNode> nodes, CssRule? around = null)
    {
        foreach (var node in nodes.ToList())
        {
            switch (node)
            {
                case CssRule rule:
                    Rename(rule.Items, rule);
                    break;
                case CssAtRule at:
                    var names = at.Name.EndsWith("keyframes", StringComparison.Ordinal) ? _keyframes : at.Name == "counter-style" ? _counters : at.Name == "container" ? _containers : null;
                    if (names is not null && at.Prelude.Count > 0)
                    {
                        Rename(at.Prelude[..1], names);
                    }
                    else if (at.Name == "scope")
                    {
                        at.Prelude = Localize(at.Prelude);
                    }

                    Rename(at.Items ?? [], around);
                    break;
                case CssDeclaration { Name: "composes" } composes:
                    Compose(composes, around);
                    nodes.Remove(composes);
                    break;
                case CssDeclaration declaration:
                    switch (declaration.Name)
                    {
                        case "animation" or "animation-name" or "-webkit-animation" or "-webkit-animation-name": Rename(declaration.Value, _keyframes); break;
                        case "container" or "container-name": Rename([.. declaration.Value.TakeWhile(t => !t.IsDelim('/'))], _containers); break;
                        case "list-style" or "list-style-type": Rename(declaration.Value, _counters); break;
                        case "content":
                            foreach (var function in declaration.Value.Where(t => t.Is(C.Function, "counter") || t.Is(C.Function, "counters")))
                            {
                                Rename(function.Items![1..], _counters);
                            }

                            break;
                    }

                    break;
            }
        }
    }

    private void Rename(List<CssToken> tokens, HashSet<string> names)
    {
        foreach (var token in tokens.Where(t => t.Kind is C.Ident or C.String && names.Contains(t.Text)))
        {
            token.Text = Local(token.Text);
        }
    }

    /// <summary>composes: a b from './other.module.css' gives the element those classes too.</summary>
    private void Compose(CssDeclaration composes, CssRule? rule)
    {
        var from = composes.Value.FindIndex(t => t.Is(C.Ident, "from"));
        var names = composes.Value[..(from < 0 ? composes.Value.Count : from)].Where(t => t.Kind == C.Ident).Select(t => t.Text);
        var values = names.Select(name => from < 0 ? $"class:{name}" : from + 1 < composes.Value.Count && composes.Value[from + 1] is { Kind: C.String } file ? $"i{IndexOf(file.Text)}[{Text.Quote(name)}]" : Text.Quote(name)).ToList();
        foreach (var selector in rule?.Selectors ?? [])
        {
            if (selector.Parts is [{ Type: [], Rest: [{ Kind: C.Delim, Text: "." }, { Kind: C.Ident } name] }] && name.Text.StartsWith(_prefix, StringComparison.Ordinal))
            {
                var own = name.Text[_prefix.Length..];
                _composed[own] = [.. _composed.GetValueOrDefault(own) ?? [], .. values];
            }
        }

        int IndexOf(string file)
        {
            if (!_imports.Contains(file))
            {
                _imports.Add(file);
            }

            return _imports.IndexOf(file);
        }
    }

    private string Script()
    {
        var script = new StringBuilder();
        for (var i = 0; i < _imports.Count; i++)
        {
            script.Append($"import i{i} from {Text.Quote(_imports[i])};\n");
        }

        for (var i = 0; i < _names.Count; i++)
        {
            script.Append($"const c{i} = {string.Join(" + \" \" + ", ValuesOf(_names[i], []))};\n");
        }

        var all = _names.Select((name, i) => (Name: name, Value: $"c{i}")).ToList();
        script.Append($"export {{ {string.Join(", ", all.Where(n => n.Name != "default").Select(n => $"{n.Value} as {(Text.IsIdentifier(n.Name) ? n.Name : Text.Quote(n.Name))}"))} }};\n");
        script.Append($"export default {{ {string.Join(", ", all.Select(n => $"{(Text.IsIdentifier(n.Name) ? n.Name : Text.Quote(n.Name))}: {n.Value}"))} }};\n");
        return script.ToString();
    }

    /// <summary>The classes that a name stands for, with what they are composed of before.</summary>
    private List<string> ValuesOf(string name, HashSet<string> seen)
    {
        if (!seen.Add(name))
        {
            return [];
        }

        var values = (_composed.GetValueOrDefault(name) ?? []).SelectMany(v => v.StartsWith("class:", StringComparison.Ordinal) ? ValuesOf(v["class:".Length..], seen) : [v])
            .Append(Text.Quote(_prefix + name)).Distinct().ToList();

        // One string is shorter than several.
        for (var i = values.Count - 1; i > 0; i--)
        {
            if (values[i][0] == '"' && values[i - 1][0] == '"')
            {
                values[i - 1] = values[i - 1][..^1] + " " + values[i][1..];
                values.RemoveAt(i);
            }
        }

        return values;
    }
}
