using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Specifications;
using AgentSystem.Infrastructure.Persistence;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Data;

/// <summary>
/// Relational provider backed by EF Core. Supports both LINQ-shaped access via
/// specifications and raw parameterised SQL for reporting queries and stored
/// procedures.
/// </summary>
public sealed class SqlDataProvider : IDataProvider, IBulkDataProvider
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<SqlDataProvider> _logger;

    public SqlDataProvider(ApplicationDbContext context, ILogger<SqlDataProvider> logger)
    {
        _context = context;
        _logger = logger;
    }

    public string Kind => "sql";

    public bool IsReadOnly => false;

    public async Task<T?> GetByIdAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
        => await _context.Set<T>().FindAsync([id], cancellationToken).ConfigureAwait(false);

    public async Task<IEnumerable<T>> GetAllAsync<T>(CancellationToken cancellationToken = default) where T : class
        => await _context.Set<T>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IEnumerable<T>> FindAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class
        => await SpecificationEvaluator
            .Apply(_context.Set<T>().AsQueryable(), specification)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<T> AddAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
    {
        await _context.Set<T>().AddAsync(entity, cancellationToken).ConfigureAwait(false);
        return entity;
    }

    public Task<T> UpdateAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
    {
        _context.Set<T>().Update(entity);
        return Task.FromResult(entity);
    }

    public async Task DeleteAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
    {
        var entity = await _context.Set<T>().FindAsync([id], cancellationToken).ConfigureAwait(false);

        if (entity is not null)
        {
            _context.Set<T>().Remove(entity);
        }
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => _context.SaveChangesAsync(cancellationToken);

    /// <summary>
    /// Executes raw SQL. Parameters are bound by the provider, never
    /// interpolated - passing user input through <paramref name="query"/> would
    /// reintroduce injection risk, so callers must parameterise.
    /// </summary>
    public async Task<IEnumerable<T>> QueryAsync<T>(string query, object? parameters = null, CancellationToken cancellationToken = default)
    {
        var connection = _context.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;

        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = query;

            if (_context.Database.CurrentTransaction is { } transaction)
            {
                command.Transaction = transaction.GetDbTransaction();
            }

            BindParameters(command, parameters);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var rows = new List<T>();

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(Materialise<T>(reader));
            }

            return rows;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static void BindParameters(System.Data.Common.DbCommand command, object? parameters)
    {
        if (parameters is null)
        {
            return;
        }

        var values = parameters as IDictionary<string, object?>
                     ?? parameters.GetType()
                         .GetProperties()
                         .ToDictionary(p => p.Name, p => p.GetValue(parameters));

        foreach (var pair in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = pair.Key.StartsWith('@') ? pair.Key : $"@{pair.Key}";
            parameter.Value = pair.Value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>
    /// Maps a reader row onto <typeparamref name="T"/>. Dictionary rows are
    /// returned as-is; anything else goes through JSON so property names and
    /// converters behave consistently.
    /// </summary>
    private static T Materialise<T>(System.Data.Common.DbDataReader reader)
    {
        var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < reader.FieldCount; i++)
        {
            row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }

        if (typeof(T) == typeof(Dictionary<string, object?>) || typeof(T) == typeof(object))
        {
            return (T)(object)row;
        }

        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(row, JsonDefaults.Options), JsonDefaults.Options)!;
    }

    /// <summary>Inserts in partitions so one large payload does not swamp the transaction log.</summary>
    public async Task<int> BulkInsertAsync<T>(IEnumerable<T> entities, int batchSize = 1000, CancellationToken cancellationToken = default)
        where T : class
    {
        var total = 0;

        foreach (var batch in entities.Batch(batchSize))
        {
            await _context.Set<T>().AddRangeAsync(batch, cancellationToken).ConfigureAwait(false);
            total += await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // Releasing tracked entities keeps memory flat across a long import.
            _context.ChangeTracker.Clear();
        }

        _logger.LogInformation("Bulk inserted {Count} {Entity} row(s)", total, typeof(T).Name);
        return total;
    }

    public async Task<int> BulkUpdateAsync<T>(IEnumerable<T> entities, int batchSize = 1000, CancellationToken cancellationToken = default)
        where T : class
    {
        var total = 0;

        foreach (var batch in entities.Batch(batchSize))
        {
            _context.Set<T>().UpdateRange(batch);
            total += await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _context.ChangeTracker.Clear();
        }

        return total;
    }

    public async Task<int> BulkDeleteAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default)
        where T : class
        => await SpecificationEvaluator
            .Apply(_context.Set<T>().AsQueryable(), specification, ignorePaging: true)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>
/// Resolves a data provider by its declared kind. Register an implementation
/// here to make it addressable from an agent's data-source configuration.
/// </summary>
public sealed class DataProviderFactory : IDataProviderFactory
{
    private readonly IReadOnlyDictionary<string, IDataProvider> _providers;

    public DataProviderFactory(IEnumerable<IDataProvider> providers)
        => _providers = providers.ToDictionary(p => p.Kind, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> RegisteredKinds => [.. _providers.Keys];

    public bool IsRegistered(string kind) => _providers.ContainsKey(kind);

    public IDataProvider Get(string kind)
        => _providers.TryGetValue(kind, out var provider)
            ? provider
            : throw new InvalidOperationException(
                $"No data provider is registered for kind '{kind}'. Registered kinds: {string.Join(", ", RegisteredKinds)}.");
}

