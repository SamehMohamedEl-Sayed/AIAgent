using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AgentSystem.DocGen;

/// <summary>
/// Renders the parsed document model to PDF.
///
/// The layout is intentionally plain: a cover page, a contents list built from
/// the headings, then the body. Everything a reader needs (page numbers,
/// running headers, code blocks that survive a page break) is handled here so
/// the Markdown source stays free of presentation concerns.
/// </summary>
public sealed class PdfRenderer
{
    // A single palette keeps the documents visually consistent. Change these
    // four values to re-brand every generated PDF.
    private static readonly Color Accent = Color.FromHex("#1F4E79");
    private static readonly Color Muted = Color.FromHex("#6B7280");
    private static readonly Color CodeBackground = Color.FromHex("#F5F6F8");
    private static readonly Color Rule = Color.FromHex("#D9DDE3");

    private const string BodyFont = "Segoe UI";
    private const string MonoFont = "Consolas";

    public void Render(DocumentModel model, string outputPath)
        => Document.Create(container =>
        {
            ComposeCover(container, model);
            ComposeBody(container, model, includeContents: true);
        }).GeneratePdf(outputPath);

    /// <summary>Renders every document into one volume with a shared cover.</summary>
    public void RenderBundle(IReadOnlyList<DocumentModel> models, string outputPath)
        => Document.Create(container =>
        {
            ComposeBundleCover(container, models);

            foreach (var model in models)
            {
                ComposeBody(container, model, includeContents: false);
            }
        }).GeneratePdf(outputPath);

    // -----------------------------------------------------------------------
    // Cover pages
    // -----------------------------------------------------------------------

    private static void ComposeCover(IDocumentContainer container, DocumentModel model)
        => container.Page(page =>
        {
            ConfigurePage(page);

            page.Content().PaddingTop(140).Column(column =>
            {
                column.Spacing(14);

                column.Item().Text("AgentSystem").FontSize(13).FontColor(Muted).LetterSpacing(0.25f);
                column.Item().PaddingTop(4).Height(3).Width(72).Background(Accent);

                column.Item().PaddingTop(18).Text(model.Title)
                    .FontSize(30).SemiBold().FontColor(Accent).LineHeight(1.2f);

                if (!string.IsNullOrWhiteSpace(model.Subtitle))
                {
                    column.Item().PaddingTop(6).Text(model.Subtitle).FontSize(13).FontColor(Muted).LineHeight(1.4f);
                }

                column.Item().PaddingTop(220).Column(footer =>
                {
                    footer.Spacing(3);
                    footer.Item().Text("Enterprise AI Agent Platform").FontSize(10).FontColor(Muted);
                    footer.Item().Text("Technical documentation").FontSize(10).FontColor(Muted);
                    footer.Item().PaddingTop(6).Text($"Generated {DateTime.UtcNow:yyyy-MM-dd}").FontSize(9).FontColor(Muted);
                });
            });
        });

    private static void ComposeBundleCover(IDocumentContainer container, IReadOnlyList<DocumentModel> models)
        => container.Page(page =>
        {
            ConfigurePage(page);

            page.Content().PaddingTop(120).Column(column =>
            {
                column.Spacing(14);

                column.Item().Text("AgentSystem").FontSize(13).FontColor(Muted).LetterSpacing(0.25f);
                column.Item().PaddingTop(4).Height(3).Width(72).Background(Accent);

                column.Item().PaddingTop(18).Text("Technical Documentation")
                    .FontSize(30).SemiBold().FontColor(Accent);

                column.Item().PaddingTop(6).Text("Complete reference across all parts of the platform")
                    .FontSize(13).FontColor(Muted);

                column.Item().PaddingTop(36).Text("Contents").FontSize(13).SemiBold().FontColor(Accent);

                column.Item().PaddingTop(8).Column(contents =>
                {
                    contents.Spacing(5);

                    foreach (var (model, index) in models.Select((m, i) => (m, i)))
                    {
                        contents.Item().Row(row =>
                        {
                            row.ConstantItem(28).Text($"{index + 1:00}").FontSize(10).FontColor(Muted);
                            row.RelativeItem().Text(model.Title).FontSize(10.5f);
                        });
                    }
                });

                column.Item().PaddingTop(60).Text($"Generated {DateTime.UtcNow:yyyy-MM-dd}").FontSize(9).FontColor(Muted);
            });
        });

    // -----------------------------------------------------------------------
    // Body
    // -----------------------------------------------------------------------

    private static void ComposeBody(IDocumentContainer container, DocumentModel model, bool includeContents)
        => container.Page(page =>
        {
            ConfigurePage(page);

            page.Header().PaddingBottom(10).BorderBottom(0.75f).BorderColor(Rule).Row(row =>
            {
                row.RelativeItem().Text(model.Title).FontSize(8.5f).FontColor(Muted);
                row.ConstantItem(110).AlignRight().Text("AgentSystem").FontSize(8.5f).FontColor(Muted);
            });

            page.Footer().PaddingTop(8).BorderTop(0.75f).BorderColor(Rule).Row(row =>
            {
                row.RelativeItem().Text($"Generated {DateTime.UtcNow:yyyy-MM-dd}").FontSize(8).FontColor(Muted);

                row.ConstantItem(90).AlignRight().Text(text =>
                {
                    text.DefaultTextStyle(style => style.FontSize(8).FontColor(Muted));
                    text.Span("Page ");
                    text.CurrentPageNumber();
                    text.Span(" of ");
                    text.TotalPages();
                });
            });

            page.Content().PaddingVertical(12).Column(column =>
            {
                column.Spacing(0);

                if (includeContents)
                {
                    RenderContents(column, model);
                }
                else
                {
                    // In the bundle each part opens with its own title instead
                    // of a full cover page.
                    column.Item().PaddingBottom(14).Column(header =>
                    {
                        header.Item().Text(model.Title).FontSize(21).SemiBold().FontColor(Accent);

                        if (!string.IsNullOrWhiteSpace(model.Subtitle))
                        {
                            header.Item().PaddingTop(3).Text(model.Subtitle).FontSize(10.5f).FontColor(Muted);
                        }

                        header.Item().PaddingTop(8).Height(2).Background(Accent);
                    });
                }

                foreach (var block in model.Blocks)
                {
                    RenderBlock(column, block);
                }
            });
        });

    private static void ConfigurePage(PageDescriptor page)
    {
        page.Size(PageSizes.A4);
        page.Margin(2, Unit.Centimetre);
        page.DefaultTextStyle(style => style.FontFamily(BodyFont).FontSize(10).LineHeight(1.45f));
    }

    /// <summary>Builds a contents list from the level 2 and 3 headings.</summary>
    private static void RenderContents(ColumnDescriptor column, DocumentModel model)
    {
        var headings = model.Blocks.OfType<DocHeading>().Where(h => h.Level is 2 or 3).ToArray();

        if (headings.Length < 3)
        {
            // Too few sections to be worth a contents page.
            return;
        }

        column.Item().PaddingBottom(6).Text("Contents").FontSize(15).SemiBold().FontColor(Accent);

        column.Item().PaddingBottom(16).Column(contents =>
        {
            contents.Spacing(4);

            foreach (var heading in headings)
            {
                contents.Item().PaddingLeft(heading.Level == 3 ? 16 : 0).Text(heading.Text)
                    .FontSize(heading.Level == 3 ? 9 : 10)
                    .FontColor(heading.Level == 3 ? Muted : Colors.Black);
            }
        });

        column.Item().PaddingBottom(14).Height(0.75f).Background(Rule);
    }

    private static void RenderBlock(ColumnDescriptor column, DocBlock block)
    {
        switch (block)
        {
            case DocHeading heading:
                RenderHeading(column, heading);
                break;

            case DocParagraph paragraph:
                column.Item().PaddingBottom(8).Text(text => RenderRuns(text, paragraph.Runs));
                break;

            case DocCode code:
                RenderCode(column, code);
                break;

            case DocList list:
                RenderList(column, list);
                break;

            case DocTable table:
                RenderTable(column, table);
                break;

            case DocQuote quote:
                column.Item().PaddingBottom(10)
                    .BorderLeft(3).BorderColor(Accent)
                    .PaddingLeft(10).PaddingVertical(4)
                    .Text(text =>
                    {
                        text.DefaultTextStyle(style => style.Italic().FontColor(Muted));
                        RenderRuns(text, quote.Runs);
                    });
                break;

            case DocDivider:
                column.Item().PaddingVertical(10).Height(0.75f).Background(Rule);
                break;
        }
    }

    private static void RenderHeading(ColumnDescriptor column, DocHeading heading)
    {
        var (size, top, bottom) = heading.Level switch
        {
            2 => (16f, 16f, 7f),
            3 => (12.5f, 12f, 5f),
            4 => (11f, 10f, 4f),
            _ => (10.5f, 8f, 3f)
        };

        var item = column.Item().PaddingTop(top).PaddingBottom(bottom);

        // A level-2 heading opens a major section and gets a rule beneath it.
        if (heading.Level == 2)
        {
            item.Column(section =>
            {
                section.Item().Text(heading.Text).FontSize(size).SemiBold().FontColor(Accent);
                section.Item().PaddingTop(3).Height(1).Background(Rule);
            });

            return;
        }

        item.Text(heading.Text).FontSize(size).SemiBold().FontColor(heading.Level == 3 ? Accent : Colors.Black);
    }

    private static void RenderCode(ColumnDescriptor column, DocCode code)
    {
        var text = code.Code.TrimEnd('\n', '\r');

        column.Item().PaddingBottom(10).Background(CodeBackground)
            .Border(0.75f).BorderColor(Rule)
            .Padding(9)
            .Column(inner =>
            {
                if (!string.IsNullOrWhiteSpace(code.Language))
                {
                    inner.Item().PaddingBottom(4).Text(code.Language.ToUpperInvariant())
                        .FontSize(7).FontColor(Muted).LetterSpacing(0.35f);
                }

                inner.Item().Text(text)
                    .FontFamily(MonoFont)
                    .FontSize(8.2f)
                    .LineHeight(1.35f);
            });
    }

    private static void RenderList(ColumnDescriptor column, DocList list)
    {
        column.Item().PaddingBottom(9).Column(items =>
        {
            items.Spacing(3);

            var ordinal = 1;

            foreach (var item in list.Items)
            {
                var marker = list.Ordered ? $"{ordinal++}." : "•";

                items.Item().PaddingLeft(item.Depth * 14).Row(row =>
                {
                    row.ConstantItem(list.Ordered ? 20 : 12).Text(marker).FontColor(Accent);
                    row.RelativeItem().Text(text => RenderRuns(text, item.Runs));
                });
            }
        });
    }

    private static void RenderTable(ColumnDescriptor column, DocTable table)
    {
        if (table.Headers.Count == 0)
        {
            return;
        }

        column.Item().PaddingBottom(12).Table(builder =>
        {
            builder.ColumnsDefinition(definition =>
            {
                foreach (var _ in table.Headers)
                {
                    definition.RelativeColumn();
                }
            });

            builder.Header(header =>
            {
                foreach (var heading in table.Headers)
                {
                    header.Cell()
                        .Background(Accent)
                        .Padding(6)
                        .Text(heading).FontSize(8.5f).SemiBold().FontColor(Colors.White);
                }
            });

            var striped = false;

            foreach (var row in table.Rows)
            {
                // Alternating background makes wide tables easier to scan.
                var background = striped ? CodeBackground : Colors.White;
                striped = !striped;

                for (var i = 0; i < table.Headers.Count; i++)
                {
                    var value = i < row.Count ? row[i] : string.Empty;

                    builder.Cell()
                        .Background(background)
                        .BorderBottom(0.5f).BorderColor(Rule)
                        .Padding(6)
                        .Text(value).FontSize(8.5f);
                }
            }
        });
    }

    private static void RenderRuns(TextDescriptor text, IReadOnlyList<DocRun> runs)
    {
        foreach (var run in runs)
        {
            var span = run.Code
                ? text.Span(run.Text).FontFamily(MonoFont).FontSize(8.8f).BackgroundColor(CodeBackground)
                : text.Span(run.Text);

            if (run.Bold)
            {
                span = span.SemiBold();
            }

            if (run.Italic)
            {
                span = span.Italic();
            }

            if (run.Link is not null)
            {
                span.FontColor(Accent).Underline();
            }
        }
    }
}
