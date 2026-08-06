using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Specifications;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Data;

/// <summary>
/// Normalises a loosely typed parameter argument - either a dictionary or an
/// anonymous object - into a case-insensitive lookup.
/// </summary>
internal static class ParameterBag
{
    public static Dictionary<string, object?> From(object? parameters)
    {
        if (parameters is null)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        if (parameters is IDictionary<string, object?> dictionary)
        {
            return new Dictionary<string, object?>(dictionary, StringComparer.OrdinalIgnoreCase);
        }

        return parameters.GetType()
            .GetProperties()
            .ToDictionary(p => p.Name, p => p.GetValue(parameters), StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Exposes a spreadsheet through the same <see cref="IDataProvider"/> contract
/// as a database table.
///
/// The "query" for these providers is a storage key: the caller names the file
/// to read, and rows come back as strongly typed objects. Writes are not
/// supported through this path - generate a workbook with
/// <see cref="IExcelService.WriteAsync{T}"/> and store it instead.
/// </summary>
public sealed class ExcelDataProvider : IDataProvider
{
    private readonly IExcelService _excel;
    private readonly IFileStorage _storage;
    private readonly ILogger<ExcelDataProvider> _logger;

    public ExcelDataProvider(IExcelService excel, IFileStorage storage, ILogger<ExcelDataProvider> logger)
    {
        _excel = excel;
        _storage = storage;
        _logger = logger;
    }

    public string Kind => "excel";

    public bool IsReadOnly => true;

    /// <summary>
    /// Reads every row of the workbook named by <paramref name="query"/>.
    /// An optional <c>sheet</c>, <c>headerRow</c> or <c>maxRows</c> parameter
    /// selects and bounds the worksheet.
    /// </summary>
    public async Task<IEnumerable<T>> QueryAsync<T>(string query, object? parameters = null, CancellationToken cancellationToken = default)
    {
        await using var stream = await _storage.OpenAsync(query, cancellationToken).ConfigureAwait(false)
                                 ?? throw new FileNotFoundException($"No stored workbook was found for key '{query}'.");

        var options = BuildOptions(parameters);
        var table = await _excel.ReadAsync(stream, options, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Read {Rows} row(s) from workbook {Key}", table.RowCount, query);

        return Project<T>(table);
    }

    internal static SheetReadOptions BuildOptions(object? parameters)
    {
        if (parameters is null)
        {
            return new SheetReadOptions();
        }

        var values = ParameterBag.From(parameters);

        return new SheetReadOptions
        {
            SheetName = values.GetValueOrDefault("sheet")?.ToString(),
            HeaderRow = int.TryParse(values.GetValueOrDefault("headerRow")?.ToString(), out var header) ? header : 1,
            MaxRows = int.TryParse(values.GetValueOrDefault("maxRows")?.ToString(), out var max) ? max : null
        };
    }

    /// <summary>
    /// Converts the untyped grid into <typeparamref name="T"/>. Dictionary
    /// targets pass straight through so callers can work with dynamic sheets.
    /// </summary>
    internal static IEnumerable<T> Project<T>(TabularData table)
    {
        if (typeof(T) == typeof(Dictionary<string, string?>) || typeof(T) == typeof(object))
        {
            return table.Rows.Select(r => (T)(object)new Dictionary<string, string?>(r, StringComparer.OrdinalIgnoreCase));
        }

        return table.Rows.Select(row =>
        {
            var json = System.Text.Json.JsonSerializer.Serialize(row, SharedKernel.Extensions.JsonDefaults.Options);
            return System.Text.Json.JsonSerializer.Deserialize<T>(json, SharedKernel.Extensions.JsonDefaults.Options)!;
        });
    }

    // The remaining IDataProvider members are not meaningful for a read-only
    // file source; they fail loudly rather than silently doing nothing.

    public Task<T?> GetByIdAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("A workbook has no addressable rows; use QueryAsync with the storage key.");

    public Task<IEnumerable<T>> GetAllAsync<T>(CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("Specify a workbook storage key via QueryAsync.");

    public async Task<IEnumerable<T>> FindAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new NotSupportedException("Specify a workbook storage key via QueryAsync, then filter the result.");
    }

    public Task<T> AddAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The Excel provider is read-only.");

    public Task<T> UpdateAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The Excel provider is read-only.");

    public Task DeleteAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The Excel provider is read-only.");

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}

/// <summary>
/// CSV counterpart to <see cref="ExcelDataProvider"/>. Reads a stored delimited
/// file by storage key, with delimiter and encoding supplied as parameters.
/// </summary>
public sealed class CsvDataProvider : IDataProvider
{
    private readonly ICsvService _csv;
    private readonly IFileStorage _storage;
    private readonly ILogger<CsvDataProvider> _logger;

    public CsvDataProvider(ICsvService csv, IFileStorage storage, ILogger<CsvDataProvider> logger)
    {
        _csv = csv;
        _storage = storage;
        _logger = logger;
    }

    public string Kind => "csv";

    public bool IsReadOnly => true;

    public async Task<IEnumerable<T>> QueryAsync<T>(string query, object? parameters = null, CancellationToken cancellationToken = default)
    {
        await using var stream = await _storage.OpenAsync(query, cancellationToken).ConfigureAwait(false)
                                 ?? throw new FileNotFoundException($"No stored CSV file was found for key '{query}'.");

        var options = BuildOptions(parameters);
        var table = await _csv.ReadAsync(stream, options, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Read {Rows} row(s) from CSV {Key}", table.RowCount, query);

        return ExcelDataProvider.Project<T>(table);
    }

    internal static CsvOptions BuildOptions(object? parameters)
    {
        if (parameters is null)
        {
            return new CsvOptions();
        }

        var values = ParameterBag.From(parameters);

        return new CsvOptions
        {
            Delimiter = values.GetValueOrDefault("delimiter")?.ToString() ?? ",",
            HasHeader = !bool.TryParse(values.GetValueOrDefault("hasHeader")?.ToString(), out var hasHeader) || hasHeader,
            Encoding = values.GetValueOrDefault("encoding")?.ToString() ?? "utf-8"
        };
    }

    public Task<T?> GetByIdAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("A CSV file has no addressable rows; use QueryAsync with the storage key.");

    public Task<IEnumerable<T>> GetAllAsync<T>(CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("Specify a CSV storage key via QueryAsync.");

    public async Task<IEnumerable<T>> FindAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new NotSupportedException("Specify a CSV storage key via QueryAsync, then filter the result.");
    }

    public Task<T> AddAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The CSV provider is read-only.");

    public Task<T> UpdateAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The CSV provider is read-only.");

    public Task DeleteAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
        => throw new NotSupportedException("The CSV provider is read-only.");

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}
