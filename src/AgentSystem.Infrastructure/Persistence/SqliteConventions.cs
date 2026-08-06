using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// Provider-specific model adjustments for SQLite.
///
/// SQLite has no native date/time type: EF stores <see cref="DateTimeOffset"/>
/// as text, and refuses to translate ORDER BY or range comparisons over it.
/// Storing the UTC tick count instead makes both work, and sorts correctly
/// because ticks are monotonic.
///
/// All values in this system are UTC, so discarding the offset is lossless
/// here. Relational providers with a real datetimeoffset type are unaffected.
/// </summary>
internal static class SqliteConventions
{
    private static readonly ValueConverter<DateTimeOffset, long> ToTicks = new(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private static readonly ValueConverter<DateTimeOffset?, long?> ToNullableTicks = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

    public static void StoreDateTimeOffsetsAsTicks(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset))
                {
                    property.SetValueConverter(ToTicks);
                }
                else if (property.ClrType == typeof(DateTimeOffset?))
                {
                    property.SetValueConverter(ToNullableTicks);
                }
            }
        }
    }
}
