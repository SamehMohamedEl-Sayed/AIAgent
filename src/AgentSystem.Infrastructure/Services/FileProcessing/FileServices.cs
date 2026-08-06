using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AgentSystem.Application.Common.Interfaces;
using ClosedXML.Excel;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Services.FileProcessing;

/// <summary>
/// Excel read/write built on ClosedXML (MIT). EPPlus 5+ was avoided because it
/// requires a commercial licence; the surface here is equivalent for the
/// import/export and template cases the system needs.
/// </summary>
public sealed class ExcelService : IExcelService
{
    private readonly ILogger<ExcelService> _logger;

    public ExcelService(ILogger<ExcelService> logger) => _logger = logger;

    public Task<TabularData> ReadAsync(Stream stream, SheetReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SheetReadOptions();

        using var workbook = new XLWorkbook(stream);

        var worksheet = string.IsNullOrWhiteSpace(options.SheetName)
            ? workbook.Worksheets.FirstOrDefault()
            : workbook.Worksheets.FirstOrDefault(w => string.Equals(w.Name, options.SheetName, StringComparison.OrdinalIgnoreCase));

        if (worksheet is null)
        {
            return Task.FromResult(TabularData.Empty);
        }

        var used = worksheet.RangeUsed();

        if (used is null)
        {
            return Task.FromResult(TabularData.Empty);
        }

        var headerRow = used.Row(options.HeaderRow);

        var columns = headerRow.Cells()
            .Select((cell, index) =>
            {
                var name = cell.GetString().Trim();
                // Unnamed columns still need a stable key.
                return string.IsNullOrWhiteSpace(name) ? $"Column{index + 1}" : name;
            })
            .ToArray();

        var rows = new List<IReadOnlyDictionary<string, string?>>();
        var lastRow = options.MaxRows is { } max ? Math.Min(used.RowCount(), options.HeaderRow + max) : used.RowCount();

        for (var rowNumber = options.HeaderRow + 1; rowNumber <= lastRow; rowNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var row = used.Row(rowNumber);
            var values = new Dictionary<string, string?>(columns.Length, StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < columns.Length; i++)
            {
                var value = row.Cell(i + 1).GetString();
                values[columns[i]] = string.IsNullOrWhiteSpace(value) ? null : value;
            }

            // Skip rows that are entirely blank.
            if (values.Values.Any(v => v is not null))
            {
                rows.Add(values);
            }
        }

        _logger.LogDebug("Read {Rows} row(s) from worksheet {Sheet}", rows.Count, worksheet.Name);
        return Task.FromResult(new TabularData(columns, rows));
    }

    public async Task<IReadOnlyList<T>> ReadAsync<T>(Stream stream, SheetReadOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        var table = await ReadAsync(stream, options, cancellationToken).ConfigureAwait(false);
        var properties = WritableProperties<T>();
        var results = new List<T>(table.RowCount);

        foreach (var row in table.Rows)
        {
            var item = new T();

            foreach (var property in properties)
            {
                if (!row.TryGetValue(property.Name, out var raw) || raw is null)
                {
                    continue;
                }

                if (TryConvert(raw, property.PropertyType, out var converted))
                {
                    property.SetValue(item, converted);
                }
            }

            results.Add(item);
        }

        return results;
    }

    public Task<byte[]> WriteAsync<T>(IEnumerable<T> rows, string sheetName = "Data", CancellationToken cancellationToken = default)
    {
        var properties = ReadableProperties<T>();
        var materialised = rows.ToArray();

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(SanitiseSheetName(sheetName));

        for (var i = 0; i < properties.Length; i++)
        {
            worksheet.Cell(1, i + 1).Value = properties[i].Name;
        }

        for (var r = 0; r < materialised.Length; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            for (var c = 0; c < properties.Length; c++)
            {
                SetCell(worksheet.Cell(r + 2, c + 1), properties[c].GetValue(materialised[r]));
            }
        }

        StyleHeader(worksheet, properties.Length, materialised.Length);

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return Task.FromResult(output.ToArray());
    }

    public Task<byte[]> WriteAsync(TabularData data, string sheetName = "Data", CancellationToken cancellationToken = default)
    {
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(SanitiseSheetName(sheetName));

        for (var i = 0; i < data.Columns.Count; i++)
        {
            worksheet.Cell(1, i + 1).Value = data.Columns[i];
        }

        for (var r = 0; r < data.Rows.Count; r++)
        {
            for (var c = 0; c < data.Columns.Count; c++)
            {
                worksheet.Cell(r + 2, c + 1).Value = data.Rows[r].GetValueOrDefault(data.Columns[c]) ?? string.Empty;
            }
        }

        StyleHeader(worksheet, data.Columns.Count, data.Rows.Count);

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return Task.FromResult(output.ToArray());
    }

    /// <summary>Header-only workbook for users to populate and upload back.</summary>
    public Task<byte[]> CreateTemplateAsync<T>(string sheetName = "Template", CancellationToken cancellationToken = default)
        => WriteAsync(Array.Empty<T>(), sheetName, cancellationToken);

    private static void StyleHeader(IXLWorksheet worksheet, int columnCount, int rowCount)
    {
        if (columnCount == 0)
        {
            return;
        }

        var header = worksheet.Range(1, 1, 1, columnCount);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.LightGray;

        worksheet.SheetView.FreezeRows(1);
        worksheet.Columns().AdjustToContents();

        if (rowCount > 0)
        {
            worksheet.Range(1, 1, rowCount + 1, columnCount).SetAutoFilter();
        }
    }

    private static void SetCell(IXLCell cell, object? value)
    {
        switch (value)
        {
            case null:
                cell.Value = string.Empty;
                break;
            case DateTime dateTime:
                cell.Value = dateTime;
                break;
            case DateTimeOffset dateTimeOffset:
                cell.Value = dateTimeOffset.UtcDateTime;
                break;
            case DateOnly dateOnly:
                cell.Value = dateOnly.ToDateTime(TimeOnly.MinValue);
                break;
            case bool boolean:
                cell.Value = boolean;
                break;
            case decimal or double or float or int or long or short:
                cell.Value = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                break;
            default:
                cell.Value = value.ToString() ?? string.Empty;
                break;
        }
    }

    /// <summary>Excel rejects certain characters and names longer than 31 characters.</summary>
    internal static string SanitiseSheetName(string name)
    {
        var cleaned = new string(name.Where(c => !"[]:*?/\\".Contains(c)).ToArray()).Trim();
        cleaned = string.IsNullOrWhiteSpace(cleaned) ? "Sheet1" : cleaned;
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static PropertyInfo[] ReadableProperties<T>()
        => typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead).ToArray();

    private static PropertyInfo[] WritableProperties<T>()
        => typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToArray();

    internal static bool TryConvert(string raw, Type targetType, out object? converted)
    {
        converted = null;
        var type = Nullable.GetUnderlyingType(targetType) ?? targetType;

        try
        {
            converted = type switch
            {
                _ when type == typeof(string) => raw,
                _ when type == typeof(Guid) => Guid.Parse(raw),
                _ when type == typeof(DateOnly) => DateOnly.Parse(raw, CultureInfo.InvariantCulture),
                _ when type == typeof(DateTime) => DateTime.Parse(raw, CultureInfo.InvariantCulture),
                _ when type == typeof(DateTimeOffset) => DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture),
                _ when type.IsEnum => Enum.Parse(type, raw, ignoreCase: true),
                _ => Convert.ChangeType(raw, type, CultureInfo.InvariantCulture)
            };

            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// CSV read/write on CsvHelper, with a streaming reader so very large files do
/// not have to be held in memory.
/// </summary>
public sealed class CsvService : ICsvService
{
    private readonly ILogger<CsvService> _logger;

    public CsvService(ILogger<CsvService> logger) => _logger = logger;

    public async Task<TabularData> ReadAsync(Stream stream, CsvOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new CsvOptions();

        using var reader = new StreamReader(stream, Encoding.GetEncoding(options.Encoding));
        using var csv = new CsvReader(reader, BuildConfiguration(options));

        var columns = new List<string>();
        var rows = new List<IReadOnlyDictionary<string, string?>>();

        if (options.HasHeader)
        {
            await csv.ReadAsync().ConfigureAwait(false);
            csv.ReadHeader();
            columns.AddRange(csv.HeaderRecord ?? []);
        }

        while (await csv.ReadAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Without a header row, synthesise positional column names once.
            if (columns.Count == 0)
            {
                columns.AddRange(Enumerable.Range(1, csv.Parser.Count).Select(i => $"Column{i}"));
            }

            var values = new Dictionary<string, string?>(columns.Count, StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < columns.Count; i++)
            {
                var value = i < csv.Parser.Count ? csv.GetField(i) : null;
                values[columns[i]] = string.IsNullOrWhiteSpace(value) ? null : value;
            }

            rows.Add(values);
        }

        _logger.LogDebug("Read {Rows} CSV row(s)", rows.Count);
        return new TabularData(columns, rows);
    }

    public async IAsyncEnumerable<T> StreamAsync<T>(
        Stream stream,
        CsvOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : class
    {
        options ??= new CsvOptions();

        using var reader = new StreamReader(stream, Encoding.GetEncoding(options.Encoding));
        using var csv = new CsvReader(reader, BuildConfiguration(options));

        await foreach (var record in csv.GetRecordsAsync<T>(cancellationToken).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    public async Task<byte[]> WriteAsync<T>(IEnumerable<T> rows, CsvOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new CsvOptions();

        using var output = new MemoryStream();
        await using (var writer = new StreamWriter(output, Encoding.GetEncoding(options.Encoding), leaveOpen: true))
        await using (var csv = new CsvWriter(writer, BuildConfiguration(options)))
        {
            await csv.WriteRecordsAsync(rows, cancellationToken).ConfigureAwait(false);
        }

        return output.ToArray();
    }

    private static CsvConfiguration BuildConfiguration(CsvOptions options)
        => new(CultureInfo.InvariantCulture)
        {
            Delimiter = options.Delimiter,
            HasHeaderRecord = options.HasHeader,
            // Real-world exports are rarely clean; tolerate rather than throw.
            MissingFieldFound = null,
            HeaderValidated = null,
            BadDataFound = null,
            TrimOptions = TrimOptions.Trim
        };
}

/// <summary>
/// Filesystem-backed blob storage. Keys are laid out as
/// <c>{tenant}/{yyyy}/{MM}/{guid}{ext}</c> so a directory never accumulates an
/// unbounded number of entries. Swap for an S3 or Azure Blob implementation by
/// registering a different <see cref="IFileStorage"/>.
/// </summary>
public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _rootPath;
    private readonly ILogger<LocalFileStorage> _logger;

    public LocalFileStorage(string rootPath, ILogger<LocalFileStorage> logger)
    {
        _rootPath = rootPath;
        _logger = logger;
        Directory.CreateDirectory(_rootPath);
    }

    public async Task<string> SaveAsync(
        Stream content,
        string fileName,
        string contentType,
        Guid? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var extension = Path.GetExtension(fileName);

        var relativeKey = Path.Combine(
            tenantId?.ToString() ?? "shared",
            now.Year.ToString("D4"),
            now.Month.ToString("D2"),
            $"{Guid.NewGuid():N}{extension}").Replace('\\', '/');

        var fullPath = ResolvePath(relativeKey);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await using (var file = File.Create(fullPath))
        {
            await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug("Stored {FileName} as {Key}", fileName, relativeKey);
        return relativeKey;
    }

    public Task<Stream?> OpenAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(storageKey);

        return Task.FromResult<Stream?>(File.Exists(path)
            ? File.OpenRead(path)
            : null);
    }

    public Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(storageKey);

        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
    }

    public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default)
        => Task.FromResult(File.Exists(ResolvePath(storageKey)));

    /// <summary>
    /// Resolves a key to an absolute path and refuses anything that escapes the
    /// storage root - the guard against path traversal in a supplied key.
    /// </summary>
    private string ResolvePath(string storageKey)
    {
        var combined = Path.GetFullPath(Path.Combine(_rootPath, storageKey));
        var root = Path.GetFullPath(_rootPath);

        if (!combined.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"The storage key '{storageKey}' resolves outside the storage root.");
        }

        return combined;
    }
}
