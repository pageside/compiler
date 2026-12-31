using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Compiler;

public sealed record CompileOptions
{
    /// <summary>The package that has the functions that JSX becomes calls to.</summary>
    public string JsxImportSource { get; init; } = "react";

    /// <summary>
    /// Lets React replace the components in the file while the page is open, without losing what is in their state. This is the module
    /// that tells React about them. It has the functions register(component, id) and sign(), which are register and
    /// createSignatureFunctionForTransform in react-refresh/runtime. The id is the path, a space, and the component's name in the file.
    /// </summary>
    public string? RefreshSource { get; init; }
}

/// <param name="Code">An ES module, or a script if the file has no imports or exports.</param>
/// <param name="Map">A source map as JSON.</param>
public sealed record Compiled(string Code, string Map);

/// <summary>Turns one file with TypeScript or JSX into JavaScript. Other files are not needed for it.</summary>
public static partial class Compiler
{
    /// <param name="source">What is in the file.</param>
    /// <param name="path">Its extension tells what the file is written in.</param>
    /// <param name="options">How to translate it.</param>
    /// <exception cref="SyntaxException">There is something wrong in the file.</exception>
    public static Compiled Compile(string source, string path, CompileOptions? options = null) => DeepScheduler.RunAndWait(() => Written(Translate(source, path, options)));

    /// <summary>
    /// Only adds what React needs to replace the components in the file while the page is open. TypeScript and JSX are left as they are, for another
    /// tool that translates them.
    /// </summary>
    /// <param name="source">What is in the file.</param>
    /// <param name="path">Its extension tells what the file is written in.</param>
    /// <param name="refreshSource">See <see cref="CompileOptions.RefreshSource"/>.</param>
    /// <exception cref="SyntaxException">There is something wrong in the file.</exception>
    public static Compiled AddRefresh(string source, string path, string refreshSource) =>
        DeepScheduler.RunAndWait(() => Written(Translate(source, path, new() { RefreshSource = refreshSource }, isAll: false)));

    private static Compiled Written(Output output) => new(output.ToString(), output.Map());

    internal static Output Translate(string source, string path, CompileOptions? options, bool isAll = true)
    {
        var language = Language.Of(path);
        var tree = Parser.Parse(source, language);
        Checker.Check(tree, tree.GoalOf(path));
        var output = new Output();
        output.From(Path.GetFileName(path), source);
        var rewriter = new Rewriter(source, output);
        if (isAll && language.IsTypeScript)
        {
            new TypeScriptRewriter(tree, rewriter).Run();
        }

        // It is written last, when it is known what the file needs, but must be first in the file.
        var (start, added) = (AfterDirectives(tree), "");
        rewriter.Replace(start, start, () => output.Write(added));
        var jsx = isAll && tree.Jsx.Count > 0
            ? new JsxRewriter(tree, rewriter, JsxImportSource().Match(source, 0, tree.Program.Items!.FirstOrDefault()?.Start ?? 0) is { Success: true } own ? own.Groups[1].Value : options?.JsxImportSource ?? "react")
            : null;
        jsx?.Run();
        var refresh = options?.RefreshSource is { } module ? new RefreshRewriter(tree, rewriter, module, path) : null;
        refresh?.Run();
        added = jsx?.Imports() + refresh?.Start;
        if (added != "" && start > 0 && source[start - 1] is not ('\n' or ' ' or ';'))
        {
            added = $"; {added}";
        }

        rewriter.Copy(0, source.Length);
        output.Write(refresh?.End ?? "");
        return output;
    }

    /// <summary>Where the code begins, after comments and 'use client'.</summary>
    private static int AfterDirectives(Tree tree)
    {
        var last = tree.Program.Items!.TakeWhile(s => s is { Kind: K.ExprStmt, A.Kind: K.String }).LastOrDefault();
        return last?.End ?? tree.Program.Items!.FirstOrDefault()?.Start ?? 0;
    }

    /// <summary>A comment first in the file can have another package than the options.</summary>
    [GeneratedRegex(@"@jsxImportSource\s+([^\s*]+)")]
    private static partial Regex JsxImportSource();
}

/// <summary>Leaves out types, and translates what in TypeScript isn't only types.</summary>
internal sealed class TypeScriptRewriter(Tree tree, Rewriter rewriter)
{
    /// <summary>The members of every enum so far, with their values.</summary>
    private readonly Dictionary<Symbol, Dictionary<string, object?>> _enums = [];

    public void Run()
    {
        foreach (var (start, end, with) in tree.Erasures)
        {
            rewriter.Replace(start, end, with);
        }

        foreach (var statement in tree.Program.Items!)
        {
            switch (statement.Kind)
            {
                case K.Import when statement.Items is not null:
                    RewriteImport(statement);
                    break;
                case K.ExportNamed when statement.Items is not null:
                    RewriteExport(statement);
                    break;
                case K.ImportEquals:
                case K.ExportNamed when statement.A?.Kind == K.ImportEquals:
                    var import = statement.Kind == K.ImportEquals ? statement : statement.A!;
                    if (statement.Kind == K.ImportEquals && tree.Scope.Find(import.A!.Text!)!.Uses == 0)
                    {
                        rewriter.Replace(import.Start, import.End, "");
                    }
                    else
                    {
                        rewriter.Replace(import.Start, import.Start + "import".Length, "const");
                    }

                    break;
            }
        }

        var exported = tree.Program.Items!.Where(s => s.Kind == K.ExportNamed && s.A?.Kind == K.Enum).ToDictionary(s => s.A!);
        foreach (var (node, symbol) in tree.Enums)
        {
            // An enum can be declared again, to add to it. But JavaScript can only export it once.
            var isAgain = !_enums.TryAdd(symbol, []);
            var from = isAgain && exported.TryGetValue(node, out var export) ? export : node;
            rewriter.Replace(from.Start, node.End, () => WriteEnum(node, symbol, isAgain));
        }

        foreach (var (type, constructor) in tree.ParameterProperties)
        {
            RewriteParameterProperties(type, constructor);
        }
    }

    /// <summary>What an import is only used for in types is left out, as TypeScript does.</summary>
    private void RewriteImport(Node statement)
    {
        var kept = statement.Items!.Where(i => !i.Is(F.TypeOnly) && tree.Scope.Find(i.A!.Text!) is { Uses: > 0 }).ToList();
        if (kept.Count == statement.Items!.Count)
        {
            return;
        }

        if (kept.Count == 0)
        {
            rewriter.Replace(statement.Start, statement.End, "");
            return;
        }

        rewriter.Replace(statement.Start, statement.End, () =>
        {
            var parts = kept.Where(i => i.Text == "default" && i.A!.Start == i.Start).Select(i => i.A!.Text!)
                .Concat(kept.Where(i => i.Text == "*").Select(i => $"* as {i.A!.Text}")).ToList();
            var named = kept.Where(i => i.Text != "*" && !(i.Text == "default" && i.A!.Start == i.Start)).Select(i => rewriter.Source[i.Start..i.End]).ToList();
            if (named.Count > 0)
            {
                parts.Add($"{{ {string.Join(", ", named)} }}");
            }

            rewriter.Output.Write($"import {string.Join(", ", parts)} from {Text.Quote(statement.Text!)};");
        });
    }

    private void RewriteExport(Node statement)
    {
        bool IsValue(Node item) => !item.Is(F.TypeOnly) && (statement.Text is not null || tree.Scope.Find(item.A!.Text!) is not null);
        if (statement.Items!.TrueForAll(IsValue))
        {
            return;
        }

        var items = statement.Items.Where(IsValue).Select(i => rewriter.Source[i.Start..i.End]);
        rewriter.Replace(statement.Start, statement.End, $"export {{ {string.Join(", ", items)} }}{(statement.Text is null ? "" : $" from {Text.Quote(statement.Text)}")};");
    }

    private void WriteEnum(Node node, Symbol symbol, bool isAgain)
    {
        var name = node.A!.Text!;
        var inside = tree.UniqueName(name);
        var values = _enums[symbol];
        // In a function or a block it has to be let, which can't be declared twice, and can't be used before it has a value.
        var isVar = symbol.Scope == tree.Scope;
        var output = rewriter.Output;
        output.Write($"{(isVar ? $"var {name} = /* @__PURE__ */ " : isAgain ? ";" : $"let {name}; ")}(({inside}) => {{");
        double? next = 0;
        foreach (var member in node.Items!)
        {
            var key = Text.Quote(member.Text!);
            var value = member.A is null ? next : Evaluate(member.A, values);
            values[member.Text!] = value;
            next = value is double number ? number + 1 : null;
            output.Write($" {inside}[");
            if (value is string text)
            {
                output.Write($"{key}] = {Text.Quote(text)};");
                continue;
            }

            output.Write($"{inside}[{key}] = ");
            if (value is double constant)
            {
                output.Write(constant.ToString("R", CultureInfo.InvariantCulture));
            }
            else
            {
                WriteWithMembers(member.A ?? throw new SyntaxException("The member needs a value.", rewriter.Source, member.Start), inside, values);
            }

            output.Write($"] = {key};");
        }

        output.Write(isVar ? $" return {inside}; }})({name} || {{}});" : $" }})({name} || ({name} = {{}}));");
    }

    private void WriteWithMembers(Node value, string inside, Dictionary<string, object?> members)
    {
        var part = new Rewriter(rewriter.Source, rewriter.Output);
        foreach (var (ident, scope, _) in tree.References.Where(r => r.Ident.Start >= value.Start && r.Ident.End <= value.End))
        {
            if (members.ContainsKey(ident.Text!) && scope.Find(ident.Text!) is null)
            {
                part.Replace(ident.Start, ident.End, $"{inside}.{ident.Text}");
            }
        }

        part.Copy(value);
    }

    private static object? Evaluate(Node node, Dictionary<string, object?> members)
    {
        switch (node.Kind)
        {
            case K.Number: return node.Text!.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(node.Text, 16) * 1.0
                : double.TryParse(node.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
            case K.String: return node.Text;
            case K.Paren or K.As: return Evaluate(node.A!, members);
            case K.Ident: return members.GetValueOrDefault(node.Text!);
            case K.Dot when node.A!.Kind == K.Ident: return members.GetValueOrDefault(node.Text!);
            case K.Unary when Evaluate(node.A!, members) is double value:
                return node.Text switch { "-" => -value, "+" => value, "~" => ~(int)(long)value, _ => (double?)null };
            case K.Binary:
                var (left, right) = (Evaluate(node.A!, members), Evaluate(node.B!, members));
                if (left is string || right is string)
                {
                    return node.Text == "+" && left is not null && right is not null ? $"{Show(left)}{Show(right)}" : null;
                }

                if (left is not double a || right is not double b)
                {
                    return null;
                }

                var (x, y) = ((int)(long)a, (int)(long)b);
                return node.Text switch
                {
                    "+" => a + b, "-" => a - b, "*" => a * b, "/" => a / b, "%" => a % b, "**" => Math.Pow(a, b),
                    "|" => x | y, "&" => x & y, "^" => x ^ y, "<<" => x << y, ">>" => x >> y, ">>>" => (uint)x >>> y,
                    _ => (double?)null,
                };
            default: return null;
        }

        static string Show(object value) => value is double number ? number.ToString("R", CultureInfo.InvariantCulture) : (string)value;
    }

    /// <summary>constructor(private a: string) {} also declares a property and gives it a value.</summary>
    private void RewriteParameterProperties(Node type, Node constructor)
    {
        var names = constructor.Items!.Where(p => p.Is(F.ParameterProperty)).Select(p => (p.Kind == K.AssignPattern ? p.A! : p).Text!).ToList();
        // They come before the other properties.
        var first = rewriter.Source.IndexOf('{', type.B?.End ?? type.A?.End ?? type.Start) + 1;
        rewriter.Replace(first, first, string.Concat(names.Select(n => $" {n};")));
        var values = string.Concat(names.Select(n => $" this.{n} = {n};"));
        var super = constructor.B!.Items!.Find(s => s is { Kind: K.ExprStmt, A: { Kind: K.Call, A.Kind: K.Super } });
        var place = super?.End ?? constructor.B.Start + 1;
        rewriter.Replace(place, place, super is null ? values : $";{values}");
    }
}

/// <summary>Turns elements into calls to jsx and jsxs.</summary>
internal sealed class JsxRewriter(Tree tree, Rewriter rewriter, string importSource)
{
    private readonly string _jsx = tree.UniqueName("_jsx"), _jsxs = tree.UniqueName("_jsxs"), _fragment = tree.UniqueName("_Fragment"),
        _createElement = tree.UniqueName("_createElement");

    public void Run()
    {
        foreach (var node in tree.Jsx)
        {
            rewriter.Replace(node.Start, node.End, () => WriteElement(node));
        }
    }

    /// <summary>The imports that the file needs besides its own.</summary>
    public string Imports()
    {
        var used = new SortedSet<string>(StringComparer.Ordinal);
        var needsCreateElement = false;
        foreach (var node in tree.Jsx)
        {
            var isKeyLate = IsKeyLate(node);
            needsCreateElement |= isKeyLate;
            if (node.A is null)
            {
                used.Add($"Fragment as {_fragment}");
            }

            if (!isKeyLate)
            {
                used.Add(IsList(node, Children(node)) ? $"jsxs as {_jsxs}" : $"jsx as {_jsx}");
            }
        }

        return (needsCreateElement ? $"import {{ createElement as {_createElement} }} from {Text.Quote(importSource)}; " : "")
            + (used.Count > 0 ? $"import {{ {string.Join(", ", used)} }} from {Text.Quote($"{importSource}/jsx-runtime")}; " : "");
    }

    /// <summary>With {...props} before key, React can't tell which key is meant unless createElement is used.</summary>
    private static bool IsKeyLate(Node node)
    {
        var attributes = node.B!.Items!;
        var spread = attributes.FindIndex(a => a.Kind == K.Spread);
        return spread >= 0 && attributes.FindIndex(spread, a => a.Text == "key" && a.Kind == K.JsxAttribute) >= 0;
    }

    private static bool IsList(Node node, List<(string? Text, Node? Node)> children) => children.Count > 1 || children is [{ Node.Kind: K.Spread }];

    private static List<(string? Text, Node? Node)> Children(Node node)
    {
        var children = new List<(string?, Node?)>();
        foreach (var child in node.Items!)
        {
            if (child.Kind == K.JsxText)
            {
                if (TextOf(child.Text!) is { Length: > 0 } text)
                {
                    children.Add((text, null));
                }
            }
            else if (child.Kind != K.JsxExpression || child.A is not null)
            {
                children.Add((null, child));
            }
        }

        return children;
    }

    /// <summary>Lines are put together with a space between, and empty ones are left out.</summary>
    private static string TextOf(string source)
    {
        if (!source.Contains('\n') && !source.Contains('\r'))
        {
            return System.Net.WebUtility.HtmlDecode(source);
        }

        var text = new StringBuilder();
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].AsSpan();
            line = i > 0 ? line.TrimStart(" \t") : line;
            line = i < lines.Length - 1 ? line.TrimEnd(" \t") : line;
            if (line.Length > 0)
            {
                text.Append(text.Length > 0 ? " " : "").Append(System.Net.WebUtility.HtmlDecode(line.ToString()));
            }
        }

        return text.ToString();
    }

    private void WriteElement(Node node)
    {
        var output = rewriter.Output;
        var children = Children(node);
        var isKeyLate = IsKeyLate(node);
        var isList = IsList(node, children);
        output.At(node.Start);
        output.Write($"/* @__PURE__ */ {(isKeyLate ? _createElement : isList ? _jsxs : _jsx)}(");
        switch (node.A)
        {
            case null: output.Write(_fragment); break;
            case { Kind: K.JsxName } name: output.Write(Text.Quote(name.Text!)); break;
            default: rewriter.Copy(node.A); break;
        }

        output.Write(", {");
        Node? key = null;
        var separator = " ";
        foreach (var attribute in node.B!.Items!)
        {
            if (!isKeyLate && attribute is { Kind: K.JsxAttribute, Text: "key" })
            {
                key = attribute;
                continue;
            }

            output.Write(separator);
            separator = ", ";
            if (attribute.Kind == K.Spread)
            {
                output.Write("...");
                rewriter.Copy(attribute.A!);
                continue;
            }

            output.Write($"{(Text.IsIdentifier(attribute.Text!) ? attribute.Text : Text.Quote(attribute.Text!))}: ");
            WriteValue(attribute.A);
        }

        if (!isKeyLate && children.Count > 0)
        {
            output.Write($"{separator}children: {(isList ? "[" : "")}");
            separator = " ";
            WriteChildren(children, "");
            output.Write(isList ? "]" : "");
        }

        output.Write(separator == " " && node.B.Items.Count == 0 && children.Count == 0 ? "}" : " }");
        if (isKeyLate)
        {
            WriteChildren(children, ", ");
        }
        else if (key is not null)
        {
            output.Write(", ");
            WriteValue(key.A);
        }

        output.Write(")");
    }

    private void WriteChildren(List<(string? Text, Node? Node)> children, string separator)
    {
        foreach (var (text, child) in children)
        {
            rewriter.Output.Write(separator);
            separator = ", ";
            if (text is not null)
            {
                rewriter.Output.Write(Text.Quote(text));
            }
            else if (child!.Kind == K.Spread)
            {
                rewriter.Output.Write("...");
                rewriter.Copy(child.A!);
            }
            else if (child.Kind == K.JsxExpression)
            {
                WriteExpression(child.A!);
            }
            else
            {
                rewriter.Copy(child);
            }
        }
    }

    private void WriteValue(Node? value)
    {
        if (value is null)
        {
            rewriter.Output.Write("true");
        }
        else if (value.Kind == K.String && rewriter.Source[value.End] != '}')
        {
            rewriter.Output.Write(Text.Quote(value.Text!));
        }
        else
        {
            WriteExpression(value);
        }
    }

    /// <summary>A comma inside an expression must not look like the next argument.</summary>
    private void WriteExpression(Node value)
    {
        var isList = value.Kind == K.Sequence;
        rewriter.Output.Write(isList ? "(" : "");
        rewriter.Copy(value);
        rewriter.Output.Write(isList ? ")" : "");
    }
}
