namespace Pageside.Compiler;

/// <summary>Makes and writes what isn't in the source.</summary>
internal sealed partial class SolidRewriter
{
    // What is in the source has a place in it, and is copied from there. This isn't, and has -1.
    private static Node New(K kind, string? text = null, Node? a = null, Node? b = null, Node? c = null, List<Node>? items = null, F flags = F.None) =>
        new(kind, -1) { Text = text, A = a, B = b, C = c, Items = items, Flags = flags };

    private static Node Name(string name) => New(K.Ident, name);

    private static Node String(string text) => New(K.String, text);

    private static Node Number(double number) => New(K.Number, Constants.Show(number));

    private static Node Boolean(bool value) => New(value ? K.True : K.False);

    private static Node List(List<Node> items) => New(K.Array, items: items);

    private static Node Object(List<Node> properties) => New(K.Object, items: properties);

    private static Node Property(string name, Node value) => New(K.Property, a: String(name), b: value);

    private static Node Getter(string name, Node body) => New(K.Property, a: String(name), b: New(K.Function, b: BlockOf(body), items: [], flags: F.Method), flags: F.Method | F.Get);

    private static Node Call(Node function, params ReadOnlySpan<Node> arguments) => New(K.Call, a: function, items: [.. arguments]);

    private static Node Dot(string of, string name) => New(K.Dot, name, Name(of));

    private static Node Not(Node value) => New(K.Unary, "!", value);

    private static Node Binary(string text, Node left, Node right) => New(K.Binary, text, left, right);

    private static Node Assign(Node target, Node value) => New(K.Assign, "=", target, value);

    private static Node Conditional(Node test, Node then, Node otherwise) => New(K.Conditional, a: test, b: then, c: otherwise);

    private static Node Arrow(Node body, params ReadOnlySpan<Node> parameters) => New(K.Function, b: body, items: [.. parameters], flags: F.Arrow);

    private static Node Block(List<Node> statements) => New(K.Block, items: statements);

    private static Node Return(Node value) => New(K.Return, a: value);

    private static Node BlockOf(Node body) => body.Kind == K.Block ? body : Block([Return(body)]);

    private static Node Statement(Node expression) => New(K.ExprStmt, a: expression);

    private static Node Declarator(string name, Node value) => New(K.Declarator, a: Name(name), b: value);

    private static Node Var(params ReadOnlySpan<Node> declarators) => New(K.Var, "var", items: [.. declarators]);

    private static int LevelOf(Node node)
    {
        var bare = BareOfTypes(node);
        return node.Kind == K.Paren ? Printer.Member : Math.Min(Printer.LevelOf(bare, isIn: false), bare == node ? Printer.Member : Printer.Compare);
    }

    /// <param name="output">Where to write it.</param>
    /// <param name="node">An expression, a statement or a property.</param>
    /// <param name="level">What is held together less than this needs parentheses.</param>
    private void Write(Output output, Node node, int level = Printer.Lowest)
    {
        if (node.Kind is < K.Ident and not (K.Function or K.Class))
        {
            WriteStatement(output, node);
            return;
        }

        var needsParentheses = LevelOf(node) < level;
        output.Write(needsParentheses ? "(" : "");
        if (node.Start >= 0)
        {
            rewriter.Copy(node);
        }
        else
        {
            WriteNew(output, node);
        }

        output.Write(needsParentheses ? ")" : "");
    }

    private void WriteStatement(Output output, Node node)
    {
        if (node.Start >= 0)
        {
            rewriter.Copy(node);
            return;
        }

        switch (node.Kind)
        {
            case K.Block:
                output.Write("{ ");
                foreach (var statement in node.Items!)
                {
                    Write(output, statement);
                    output.Write(" ");
                }

                output.Write("}");
                break;
            case K.Var:
                output.Write("var ");
                WriteList(output, node.Items!);
                output.Write(";");
                break;
            case K.Declarator:
                Write(output, node.A!);
                output.Write(" = ");
                Write(output, node.B!, Printer.Assign);
                break;
            case K.ExprStmt:
                Write(output, node.A!);
                output.Write(";");
                break;
            case K.Return:
                output.Write("return ");
                Write(output, node.A!);
                output.Write(";");
                break;
            default:
                throw new InvalidOperationException($"{node.Kind} can't be written.");
        }
    }

    private void WriteList(Output output, List<Node> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            output.Write(i > 0 ? ", " : "");
            Write(output, nodes[i], Printer.Assign);
        }
    }

    private void WriteNew(Output output, Node node)
    {
        switch (node.Kind)
        {
            case K.Ident or K.Number:
                output.Write(node.Text!);
                break;
            case K.String:
                output.Write(Text.Quote(node.Text!));
                break;
            case K.True or K.False or K.Null or K.This:
                output.Write(node.Kind.ToString().ToLowerInvariant());
                break;
            case K.Template:
                var texts = _constants.TextsOf(node);
                output.Write($"`{texts[0]}");
                for (var i = 0; i < node.Items!.Count; i++)
                {
                    output.Write("${");
                    Write(output, node.Items[i]);
                    output.Write($"}}{texts[i + 1]}");
                }

                output.Write("`");
                break;
            case K.Array:
                output.Write("[");
                WriteList(output, node.Items!);
                output.Write("]");
                break;
            case K.Object:
                output.Write(node.Items!.Count > 0 ? "{ " : "{");
                WriteList(output, node.Items);
                output.Write(node.Items.Count > 0 ? " }" : "}");
                break;
            case K.Spread:
                output.Write("...");
                Write(output, node.A!, Printer.Assign);
                break;
            case K.Property:
                WriteProperty(output, node);
                break;
            case K.Unary:
                output.Write(node.Text == "typeof" ? "typeof " : node.Text!);
                Write(output, node.A!, Printer.Prefix);
                break;
            case K.Binary:
                var level = Printer.LevelOf(node, isIn: false);
                // These two can't be together without parentheses.
                WriteSide(node.A!, level);
                output.Write($" {node.Text} ");
                WriteSide(node.B!, level + 1);
                break;
            case K.Assign:
                Write(output, node.A!, Printer.Call);
                output.Write(" = ");
                Write(output, node.B!, Printer.Assign);
                break;
            case K.Conditional:
                Write(output, node.A!, Printer.Coalesce);
                output.Write(" ? ");
                Write(output, node.B!, Printer.Assign);
                output.Write(" : ");
                Write(output, node.C!, Printer.Assign);
                break;
            case K.Function when node.Is(F.Arrow):
                output.Write(node.Is(F.Async) ? "async (" : "(");
                WriteList(output, node.Items!);
                output.Write(") => ");
                // An object would look like a block.
                var isObject = node.B!.Kind != K.Block && Begins(node.B).Kind == K.Object;
                output.Write(isObject ? "(" : "");
                Write(output, node.B, Printer.Assign);
                output.Write(isObject ? ")" : "");
                break;
            case K.Call:
                Write(output, node.A!, Parser.IsOptionalChain(node.A!) ? Printer.Member + 1 : Printer.Call);
                output.Write("(");
                WriteList(output, node.Items!);
                output.Write(")");
                break;
            case K.Dot:
                Write(output, node.A!, Printer.Call);
                output.Write($".{node.Text}");
                break;
            case K.Index:
                Write(output, node.A!, Printer.Call);
                output.Write("[");
                Write(output, node.B!);
                output.Write("]");
                break;
            default:
                throw new InvalidOperationException($"{node.Kind} can't be written.");
        }

        static Node Begins(Node node) => node.Kind is K.Dot or K.Index or K.Call or K.Tagged or K.Binary or K.Conditional or K.Assign or K.As or K.Sequence
            ? Begins(node.A ?? node.Items![0]) : node;

        void WriteSide(Node side, int needed) =>
            Write(output, side, (node.Text == "??") != (Bare(side).Text == "??") && IsLogical(node) && IsLogical(Bare(side)) ? Printer.Member : needed);
    }

    private void WriteProperty(Output output, Node node)
    {
        output.Write(node.Is(F.Get) ? "get " : "");
        if (node.Is(F.Computed))
        {
            output.Write("[");
            Write(output, node.A!);
            output.Write("]");
        }
        else if (node.A is { Start: -1, Text: { } name })
        {
            output.Write(Text.IsIdentifier(name) ? name : Text.Quote(name));
        }
        else
        {
            Write(output, node.A!);
        }

        if (node.Is(F.Method))
        {
            output.Write("(");
            WriteList(output, node.B!.Items!);
            output.Write(") ");
            Write(output, node.B.B!);
            return;
        }

        output.Write(": ");
        Write(output, node.B!, Printer.Assign);
    }
}
