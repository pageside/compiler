namespace Pageside.Compiler;

/// <param name="Name">What it is called.</param>
/// <param name="Line">Where it is, from 1.</param>
/// <param name="Column">Where it is on the line, from 1.</param>
public sealed record Place(string Name, int Line, int Column);

/// <param name="Module">The module as it is written in the import.</param>
/// <param name="Name">The name in the module.</param>
/// <param name="Line">Where it is, from 1.</param>
/// <param name="Column">Where it is on the line, from 1.</param>
public sealed record Use(string Module, string Name, int Line, int Column);

/// <summary>What there is in a file, for tools that need to know it without running the file.</summary>
/// <param name="Exports">The names that the file exports, besides types. Those from export * aren't there, since they are in another file.</param>
/// <param name="Uses">
/// Each name that is imported, besides types and default, and each that is used through all of a module, as in React.useState and
/// &lt;Menu.Item>.
/// </param>
/// <param name="Handlers">The attributes for events on elements in HTML, such as onClick. What a component does with its own isn't known.</param>
public sealed record Contents(IReadOnlyList<string> Exports, IReadOnlyList<Use> Uses, IReadOnlyList<Place> Handlers)
{
    /// <param name="source">What is in the file.</param>
    /// <param name="path">Its extension tells what the file is written in.</param>
    /// <exception cref="SyntaxException">There is something wrong in the file.</exception>
    public static Contents Of(string source, string path) => DeepScheduler.Run(source, () => Read(source, path));

    private static Contents Read(string source, string path)
    {
        var tree = Parser.Parse(source, Language.Of(path));
        var uses = new List<(string Module, string Name, int Position)>();
        var modules = new Dictionary<Symbol, string>();
        foreach (var statement in tree.Program.Items!.Where(s => s is { Kind: K.Import, Items: not null }))
        {
            foreach (var item in statement.Items!.Where(i => !i.Is(F.TypeOnly)))
            {
                if (item.Text is "*" or "default")
                {
                    modules[tree.Scope.Find(item.A!.Text!)!] = statement.Text!;
                }
                else
                {
                    uses.Add((statement.Text!, item.Text!, item.Start));
                }
            }
        }

        var scopes = tree.References.Where(r => !r.IsDeclaration).ToDictionary(r => r.Ident, r => r.Scope);
        Visit(tree.Program);
        var handlers = tree.Jsx.Where(e => e.A?.Kind == K.JsxName).SelectMany(e => e.B!.Items!).Where(IsHandler);
        return new(
            [.. tree.Program.Items!.SelectMany(ExportsOf)],
            [.. uses.OrderBy(u => u.Position).Select(u => new Use(u.Module, u.Name, LineOf(u.Position), ColumnOf(u.Position)))],
            [.. handlers.OrderBy(a => a.Start).Select(a => new Place(a.Text!, LineOf(a.Start), ColumnOf(a.Start)))]);

        void Visit(Node? node)
        {
            if (node is null)
            {
                return;
            }

            if (node is { Kind: K.Dot, A: { Kind: K.Ident } all } && scopes.GetValueOrDefault(all)?.Find(all.Text!) is { } symbol && modules.TryGetValue(symbol, out var module))
            {
                uses.Add((module, node.Text!, node.End - node.Text!.Length));
            }

            Visit(node.A);
            Visit(node.B);
            Visit(node.C);
            Visit(node.D);
            node.Items?.ForEach(Visit);
        }

        int LineOf(int position) => source.AsSpan(0, position).Count('\n') + 1;

        int ColumnOf(int position) => position - source.AsSpan(0, position).LastIndexOf('\n');

        IEnumerable<string> ExportsOf(Node statement) => statement switch
        {
            { Kind: K.ExportDefault } => ["default"],
            { Kind: K.ExportAll, A: { } name } => [name.Text!],
            // Without a module, a name that isn't declared here is a type.
            { Kind: K.ExportNamed, Items: { } items } => items.Where(i => !i.Is(F.TypeOnly) && (statement.Text is not null || tree.Scope.Find(i.A!.Text!) is not null)).Select(i => i.Text!),
            { Kind: K.ExportNamed, A: { Kind: K.Var } variables } => variables.Items!.SelectMany(d => ModuleFile.NamesIn(d.A!)),
            { Kind: K.ExportNamed, A.A: { } name } => [name.Text!],
            _ => [],
        };
    }

    /// <summary>Such as onClick={...}, and on:click={...} in SolidJS.</summary>
    private static bool IsHandler(Node attribute) => attribute is { Kind: K.JsxAttribute, A: { } value, Text: { } name } && value.End < attribute.End
        && (name is ['o', 'n', >= 'A' and <= 'Z' or ':', ..] || name.StartsWith("oncapture:", StringComparison.Ordinal));
}
