using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgentSystem.DocGen;

/// <summary>A parsed document: a title, an optional subtitle and a flat block list.</summary>
public sealed record DocumentModel(string Title, string? Subtitle, IReadOnlyList<DocBlock> Blocks);

/// <summary>
/// One renderable element.
///
/// The model is deliberately flat rather than a tree: the PDF layout is linear,
/// and flattening keeps the renderer free of recursion. Type names are prefixed
/// <c>Doc</c> to avoid colliding with Markdig's own syntax types.
/// </summary>
public abstract record DocBlock;

public sealed record DocHeading(int Level, string Text) : DocBlock;

public sealed record DocParagraph(IReadOnlyList<DocRun> Runs) : DocBlock;

public sealed record DocCode(string Language, string Code) : DocBlock;

public sealed record DocList(bool Ordered, IReadOnlyList<DocListItem> Items) : DocBlock;

public sealed record DocListItem(int Depth, IReadOnlyList<DocRun> Runs);

public sealed record DocTable(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) : DocBlock;

public sealed record DocQuote(IReadOnlyList<DocRun> Runs) : DocBlock;

public sealed record DocDivider : DocBlock;

/// <summary>A span of text with its inline styling.</summary>
public sealed record DocRun(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Link = null);

/// <summary>
/// Converts Markdown into the flat block model the PDF renderer consumes.
/// Markdig performs the parsing; this class walks the AST and maps the subset
/// of constructs the documentation uses.
/// </summary>
public static class MarkdownParser
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UsePipeTables()
        .Build();

    public static DocumentModel Parse(string markdown, string fallbackTitle)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        var blocks = new List<DocBlock>();

        string? title = null;
        string? subtitle = null;

        foreach (var block in document)
        {
            switch (block)
            {
                case Markdig.Syntax.HeadingBlock heading:
                {
                    var text = PlainText(heading.Inline);

                    // The first level-1 heading becomes the cover title rather
                    // than a body heading.
                    if (heading.Level == 1 && title is null)
                    {
                        title = text;
                        break;
                    }

                    blocks.Add(new DocHeading(heading.Level, text));
                    break;
                }

                case Markdig.Syntax.ParagraphBlock paragraph:
                {
                    var runs = Runs(paragraph.Inline);

                    if (runs.Count == 0)
                    {
                        break;
                    }

                    // A fully italic paragraph immediately after the title is
                    // treated as the document subtitle.
                    if (subtitle is null && title is not null && blocks.Count == 0 && runs.All(r => r.Italic))
                    {
                        subtitle = string.Concat(runs.Select(r => r.Text));
                        break;
                    }

                    blocks.Add(new DocParagraph(runs));
                    break;
                }

                case FencedCodeBlock fenced:
                    blocks.Add(new DocCode(fenced.Info ?? string.Empty, fenced.Lines.ToString()));
                    break;

                case Markdig.Syntax.CodeBlock code:
                    blocks.Add(new DocCode(string.Empty, code.Lines.ToString()));
                    break;

                case Markdig.Syntax.ListBlock list:
                    blocks.Add(ConvertList(list, 0));
                    break;

                case Table table:
                    blocks.Add(ConvertTable(table));
                    break;

                case Markdig.Syntax.QuoteBlock quote:
                {
                    var quoteRuns = quote
                        .OfType<Markdig.Syntax.ParagraphBlock>()
                        .SelectMany(p => Runs(p.Inline))
                        .ToArray();

                    if (quoteRuns.Length > 0)
                    {
                        blocks.Add(new DocQuote(quoteRuns));
                    }

                    break;
                }

                case ThematicBreakBlock:
                    blocks.Add(new DocDivider());
                    break;
            }
        }

        return new DocumentModel(title ?? Prettify(fallbackTitle), subtitle, blocks);
    }

    private static DocList ConvertList(Markdig.Syntax.ListBlock source, int depth)
    {
        var items = new List<DocListItem>();

        foreach (var item in source.OfType<ListItemBlock>())
        {
            foreach (var child in item)
            {
                switch (child)
                {
                    case Markdig.Syntax.ParagraphBlock paragraph:
                        items.Add(new DocListItem(depth, Runs(paragraph.Inline)));
                        break;

                    case Markdig.Syntax.ListBlock nested:
                        // Nested lists are flattened with an increased depth so
                        // the renderer indents them without recursing.
                        items.AddRange(ConvertList(nested, depth + 1).Items);
                        break;
                }
            }
        }

        return new DocList(source.IsOrdered, items);
    }

    private static DocTable ConvertTable(Table table)
    {
        var headers = new List<string>();
        var rows = new List<IReadOnlyList<string>>();

        foreach (var row in table.OfType<TableRow>())
        {
            var cells = row
                .OfType<TableCell>()
                .Select(cell => string.Concat(
                    cell.OfType<Markdig.Syntax.ParagraphBlock>().Select(p => PlainText(p.Inline))))
                .ToArray();

            if (row.IsHeader)
            {
                headers.AddRange(cells);
            }
            else
            {
                rows.Add(cells);
            }
        }

        return new DocTable(headers, rows);
    }

    private static IReadOnlyList<DocRun> Runs(ContainerInline? container)
    {
        var runs = new List<DocRun>();

        if (container is not null)
        {
            Walk(container, runs, false, false, null);
        }

        return runs;
    }

    private static void Walk(ContainerInline container, List<DocRun> runs, bool bold, bool italic, string? link)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    runs.Add(new DocRun(literal.Content.ToString(), bold, italic, false, link));
                    break;

                case CodeInline code:
                    runs.Add(new DocRun(code.Content, bold, italic, true, link));
                    break;

                case EmphasisInline emphasis:
                    // Two delimiters means strong; one means emphasis.
                    Walk(emphasis, runs,
                        bold || emphasis.DelimiterCount >= 2,
                        italic || emphasis.DelimiterCount == 1,
                        link);
                    break;

                case LinkInline linkInline:
                    Walk(linkInline, runs, bold, italic, linkInline.Url);
                    break;

                case LineBreakInline:
                    runs.Add(new DocRun(" ", bold, italic, false, link));
                    break;

                case ContainerInline nested:
                    Walk(nested, runs, bold, italic, link);
                    break;
            }
        }
    }

    private static string PlainText(ContainerInline? container)
        => container is null ? string.Empty : string.Concat(Runs(container).Select(r => r.Text));

    /// <summary>Turns a file name such as <c>03-ai-providers</c> into "AI Providers".</summary>
    private static string Prettify(string fileName)
    {
        var withoutOrdinal = System.Text.RegularExpressions.Regex.Replace(fileName, @"^\d+[-_]", string.Empty);
        var words = withoutOrdinal.Replace('-', ' ').Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }
}
