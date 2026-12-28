namespace Pageside.Compiler;

/// <summary>Makes JavaScript as short as possible, without changing what it does.</summary>
public static class Minifier
{
    /// <param name="source">An ES module or a script.</param>
    /// <param name="isInside">Whether nothing else can see the variables at the top. It is always so for a file with imports or exports.</param>
    /// <exception cref="SyntaxException">There is something wrong in the code.</exception>
    public static string Minify(string source, bool isInside = true) => Minify(source, isInside, null);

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
}
