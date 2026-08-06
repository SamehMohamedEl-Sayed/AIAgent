using AgentSystem.DocGen;
using QuestPDF.Infrastructure;

// QuestPDF's Community licence covers open-source use and organisations under
// the revenue threshold. Review https://www.questpdf.com/license/ before
// shipping this tool in a commercial product.
QuestPDF.Settings.License = LicenseType.Community;

var root = ResolveSolutionRoot();
var sourceDirectory = Path.Combine(root, "docs", "source");
var outputDirectory = args.Length > 0 ? args[0] : Path.Combine(root, "docs", "pdf");

if (!Directory.Exists(sourceDirectory))
{
    Console.Error.WriteLine($"No documentation source was found at '{sourceDirectory}'.");
    return 1;
}

Directory.CreateDirectory(outputDirectory);

var sources = Directory.GetFiles(sourceDirectory, "*.md")
    .OrderBy(Path.GetFileName, StringComparer.Ordinal)
    .ToArray();

if (sources.Length == 0)
{
    Console.Error.WriteLine($"No .md files were found in '{sourceDirectory}'.");
    return 1;
}

Console.WriteLine($"Rendering {sources.Length} document(s) to {outputDirectory}");

var renderer = new PdfRenderer();
var generated = new List<GeneratedDocument>();

foreach (var source in sources)
{
    var document = MarkdownParser.Parse(File.ReadAllText(source), Path.GetFileNameWithoutExtension(source));
    var outputPath = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(source) + ".pdf");

    renderer.Render(document, outputPath);

    var size = new FileInfo(outputPath).Length;
    generated.Add(new GeneratedDocument(document.Title, outputPath, size));

    Console.WriteLine($"  {Path.GetFileName(outputPath),-52} {size / 1024.0,8:0.0} KB");
}

// A combined volume is convenient for review and for printing.
var bundlePath = Path.Combine(outputDirectory, "AgentSystem-Technical-Documentation.pdf");
renderer.RenderBundle(
    sources.Select(s => MarkdownParser.Parse(File.ReadAllText(s), Path.GetFileNameWithoutExtension(s))).ToArray(),
    bundlePath);

Console.WriteLine($"  {Path.GetFileName(bundlePath),-52} {new FileInfo(bundlePath).Length / 1024.0,8:0.0} KB  (combined)");
Console.WriteLine($"\nDone. {generated.Count + 1} PDF(s) written.");

return 0;

/// <summary>Walks upwards until the solution file is found, so the tool works from any working directory.</summary>
static string ResolveSolutionRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);

    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentSystem.sln")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? Directory.GetCurrentDirectory();
}

internal sealed record GeneratedDocument(string Title, string Path, long SizeInBytes);
