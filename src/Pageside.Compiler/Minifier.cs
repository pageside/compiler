namespace Pageside.Compiler;

/// <summary>Makes JavaScript and CSS as short as possible, without changing what they do.</summary>
public static class Minifier
{
    /// <param name="source">An ES module or a script.</param>
    /// <param name="isInside">Whether nothing else can see the variables at the top. It is always so for a file with imports or exports.</param>
    /// <exception cref="SyntaxException">There is something wrong in the code.</exception>
    public static string Minify(string source, bool isInside = true) => DeepScheduler.Run(source, () => Minify(source, isInside, null));

    /// <param name="licenses">The comments that have to be there. Otherwise it is those in the code.</param>
    internal static string Minify(string source, bool isInside, IEnumerable<string>? licenses)
    {
        var tree = Parser.Parse(source, new(IsTypeScript: false, HasJsx: false));
        var templates = new Dictionary<Node, List<string>>();
        FindTemplates(tree.Program);
        _ = new Simplifier(tree, templates);
        string Print() => new Printer(source, templates).Print(tree.Program);
        new Renamer(tree, isInside || tree.HasModuleSyntax).Run(Print);
        var code = Print();
        var comments = string.Join('\n', (licenses ?? tree.Licenses).Distinct());
        return comments == "" ? code : $"{code}\n{comments}\n";

        void FindTemplates(Node? node)
        {
            if (node is null)
            {
                return;
            }

            if (node.Kind == K.Template)
            {
                templates[node] = node.TextsOf(source);
            }

            FindTemplates(node.A);
            FindTemplates(node.B);
            FindTemplates(node.C);
            FindTemplates(node.D);
            node.Items?.ForEach(FindTemplates);
        }
    }

    /// <summary>Makes CSS short, and writes what is new in it in a way that browsers from the spring of 2023 understand.</summary>
    public static string MinifyCss(string source) => DeepScheduler.Run(source, () => Short(source));

    private static string Short(string source)
    {
        var sheet = CssParser.Parse("", source);
        var output = new Output();
        new CssPrinter(output, isMinified: true, hasMap: false).Print(CssMinifier.Minify(CssLowerer.Lower(sheet.Nodes.FindAll(n => n is not CssAtRule { Name: "charset" }))));
        return string.Join('\n', sheet.Licenses.Distinct().Prepend(output.ToString()));
    }
}
