using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Nocturne.Core.Contracts.Audit;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Opens the array insert for the writes inside it: the insert sites that check <see cref="IsOpen"/> write their new
/// rows with <see cref="ArrayInsertExtensions.InsertByArraysAsync{TEntity}"/> in place of the change tracker's save.
/// Only a sample-data seed opens it, since the array insert writes no mutation audit row.
/// </summary>
public static class ArrayInsertScope
{
    private static readonly AsyncLocal<bool> Current = new();

    internal static bool IsOpen => Current.Value;

    public static IDisposable Open()
    {
        var prior = Current.Value;
        Current.Value = true;
        return new Closer(prior);
    }

    private sealed class Closer(bool prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}

/// <summary>
/// Inserts rows with one <c>INSERT ... SELECT * FROM unnest(...)</c> a chunk, one array a column, where a save sends
/// one statement a row. The rows are stamped by the save's own <see cref="NocturneDbContext.StampForSave"/>, the
/// columns are those the EF model maps for the entity, each value converted as EF converts it, and the statement runs
/// on the context's connection and transaction, so the tenant's row level security checks every row.
/// </summary>
/// <remarks>
/// The mutation audit interceptor does not run, so a writer with a human actor is refused: its save would write an
/// audit row for each insert. A history-clamped writer is refused too, since its save would lift the clamp.
/// </remarks>
internal static partial class ArrayInsertExtensions
{
    internal const int ChunkSize = 2_000;

    private static readonly ConcurrentDictionary<IEntityType, ArrayInsertTable> Tables = new();

    /// <exception cref="InvalidOperationException">
    /// The context has a human audit actor or a history clamp, or the entity has a shape the insert cannot write.
    /// </exception>
    internal static async Task InsertByArraysAsync<TEntity>(
        this NocturneDbContext ctx, IReadOnlyCollection<TEntity> rows, CancellationToken ct)
        where TEntity : class
    {
        if (rows.Count == 0)
            return;
        if (!ctx.AuditContext.IsSystemMutation())
            throw new InvalidOperationException("An array insert writes no audit row, so it is only for a system writer.");
        if (ctx.HistoryClamped)
            throw new InvalidOperationException("An array insert is not for a history-clamped writer.");

        var table = Tables.GetOrAdd(
            ctx.Model.FindEntityType(typeof(TEntity))
                ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not in the model."),
            ArrayInsertTable.For);

        var opened = false;
        if (ctx.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
        {
            await ctx.Database.OpenConnectionAsync(ct);
            opened = true;
        }

        try
        {
            foreach (var chunk in rows.Chunk(ChunkSize))
                await ctx.Database.ExecuteSqlRawAsync(table.Sql, StampedParameters(ctx, table, chunk), ct);
        }
        finally
        {
            if (opened)
                await ctx.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// The parameters of <paramref name="chunk"/>'s rows as a save would send them, read while the rows are tracked;
    /// the rows are left detached.
    /// </summary>
    private static NpgsqlParameter[] StampedParameters<TEntity>(NocturneDbContext ctx, ArrayInsertTable table, TEntity[] chunk)
        where TEntity : class
    {
        var autoDetect = ctx.ChangeTracker.AutoDetectChangesEnabled;
        ctx.ChangeTracker.AutoDetectChangesEnabled = false;
        List<EntityEntry> entries = [];
        try
        {
            ctx.Set<TEntity>().AddRange(chunk);
            entries = [.. chunk.Select(row => (EntityEntry)ctx.Entry(row))];
            if (ctx.ChangeTracker.Entries().Count(e => e.State == EntityState.Added) != entries.Count)
                throw new InvalidOperationException(
                    $"An array insert of {typeof(TEntity).Name} reached rows of another type.");
            ctx.StampForSave(entries);
            return table.Parameters(entries);
        }
        finally
        {
            foreach (var entry in entries)
                entry.State = EntityState.Detached;
            ctx.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    [GeneratedRegex(@"\(\d+(,\s*\d+)?\)")]
    private static partial Regex Facets();

    /// <summary>An entity's table, the columns the model maps for it, and the statement that inserts them.</summary>
    private sealed class ArrayInsertTable
    {
        private readonly List<Column> _columns;

        private ArrayInsertTable(string sql, List<Column> columns)
        {
            Sql = sql;
            _columns = columns;
        }

        public string Sql { get; }

        public static ArrayInsertTable For(IEntityType entityType)
        {
            if (entityType.GetComplexProperties().Any()
                || entityType.GetNavigations().Any(n => n.TargetEntityType.IsOwned())
                || entityType.IsOwned())
            {
                throw new InvalidOperationException(
                    $"{entityType.DisplayName()} maps owned or complex types, which an array insert does not write.");
            }

            var tableName = entityType.GetTableName()
                ?? throw new InvalidOperationException($"{entityType.DisplayName()} maps to no table.");
            var schema = entityType.GetSchema();
            var store = StoreObjectIdentifier.Table(tableName, schema);
            List<Column> columns = [];
            foreach (var property in entityType.GetProperties())
            {
                if (property.GetColumnName(store) is not { } columnName
                    || property.ValueGenerated is ValueGenerated.OnAddOrUpdate or ValueGenerated.OnUpdate
                    || property.GetComputedColumnSql() is not null)
                    continue;

                var columnType = Facets().Replace(property.GetColumnType(store), "").Trim();
                if (columnType.EndsWith("[]", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"{entityType.DisplayName()}.{property.Name} is an array column, which unnest would flatten.");

                var mapping = property.GetRelationalTypeMapping();
                var converter = mapping.Converter;
                var providerType = converter?.ProviderClrType ?? mapping.ClrType;
                providerType = Nullable.GetUnderlyingType(providerType) ?? providerType;
                if (providerType.IsValueType)
                    providerType = typeof(Nullable<>).MakeGenericType(providerType);

                columns.Add(new Column(property, Quoted(columnName), $"{columnType}[]", converter, providerType));
            }

            var target = schema is null ? Quoted(tableName) : $"{Quoted(schema)}.{Quoted(tableName)}";
            var sql = $"INSERT INTO {target} ({string.Join(", ", columns.Select(c => c.Name))}) "
                + $"SELECT * FROM unnest({string.Join(", ", columns.Select((_, i) => $"@a{i}"))})";
            return new ArrayInsertTable(sql, columns);
        }

        /// <summary>A checked name, quoted as EF quotes it, so a name that is a reserved word still parses.</summary>
        private static string Quoted(string name) => $"\"{SqlIdentifier.Require(name, nameof(name))}\"";

        public NpgsqlParameter[] Parameters(IReadOnlyList<EntityEntry> entries)
        {
            var parameters = new NpgsqlParameter[_columns.Count];
            for (var c = 0; c < _columns.Count; c++)
            {
                var column = _columns[c];
                var values = Array.CreateInstance(column.ProviderType, entries.Count);
                for (var r = 0; r < entries.Count; r++)
                    values.SetValue(column.ValueOf(entries[r]), r);
                parameters[c] = new NpgsqlParameter { ParameterName = $"a{c}", DataTypeName = column.ArrayType, Value = values };
            }

            return parameters;
        }
    }

    internal sealed record Column(
        IProperty Property, string Name, string ArrayType, ValueConverter? Converter, Type ProviderType)
    {
        /// <summary>
        /// The value a save sends for the column, or the column's default where the save would leave it out.
        /// </summary>
        /// <remarks>
        /// A save leaves out a value-generated property that equals its sentinel. EF sets the sentinel of a <c>bool</c> with a
        /// default to that default, so a <c>false</c> on a column that defaults to <c>true</c> is not the sentinel and is sent.
        /// </remarks>
        public object? ValueOf(EntityEntry entry)
        {
            var property = entry.Property(Property);
            if (property.IsTemporary)
                throw new InvalidOperationException(
                    $"{Property.DeclaringType.DisplayName()}.{Property.Name} holds a temporary value the store would generate.");

            var value = property.CurrentValue;
            if (Property.ValueGenerated != ValueGenerated.Never && Equals(value, Property.Sentinel))
            {
                if (Property.GetDefaultValueSql() is not null)
                    throw new InvalidOperationException(
                        $"{Property.DeclaringType.DisplayName()}.{Property.Name} is left to its SQL default, which an array insert does not run.");
                if (!Property.TryGetDefaultValue(out var fallback))
                    throw new InvalidOperationException(
                        $"{Property.DeclaringType.DisplayName()}.{Property.Name} is left to a value the store generates, which an array insert does not run.");
                value = fallback;
            }

            return value is null || Converter is null ? value : Converter.ConvertToProvider(value);
        }
    }
}
