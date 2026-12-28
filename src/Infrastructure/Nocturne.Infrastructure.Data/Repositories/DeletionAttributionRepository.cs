using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;
using NpgsqlTypes;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="IDeletionAttribution"/>
public class DeletionAttributionRepository(INocturneDbContextFactory contexts) : IDeletionAttribution
{
    private const int Chunk = 1000;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<Guid, DeletedRow>> AttributeAsync(
        string table, string timeColumn, IReadOnlyCollection<Guid> ids, DateTime? auditedSince, CancellationToken ct)
    {
        var found = new Dictionary<Guid, DeletedRow>();
        if (ids.Count == 0)
            return found;

        await using var db = await contexts.CreateAsync(ct);
        var entity = db.Model.GetEntityTypes().FirstOrDefault(type => type.GetTableName() == table
                && typeof(ISoftDeletable).IsAssignableFrom(type.ClrType))
            ?? throw new ArgumentException($"'{table}' is not a soft-deletable table.", nameof(table));
        if (!entity.GetProperties().Any(property => property.GetColumnName() == timeColumn))
            throw new ArgumentException($"'{timeColumn}' is not a column of '{table}'.", nameof(timeColumn));

        var editedFields = typeof(IPersonEditedEntity).IsAssignableFrom(entity.ClrType) ? "r.edited_fields" : "NULL::text";
        var source = entity.GetProperties().Any(property => property.GetColumnName() == "data_source") ? "r.data_source" : "NULL::text";
        var sql = $"""
            SELECT r.id, r."{timeColumn}",
              r.deleted_by_user OR EXISTS (
                SELECT 1 FROM mutation_audit_log a
                WHERE a.entity_type = @type
                  AND ((a.action = 'delete' AND a.entity_id = r.id)
                    OR (a.action = 'bulk_delete' AND a.entity_id IS NULL
                        AND a.auth_type IS DISTINCT FROM '{SystemAuditContext.SystemAuthType}'
                        AND a.created_at BETWEEN r.deleted_at - interval '1 minute' AND r.deleted_at + interval '1 minute')
                    OR (a.action = 'allow_reimport' AND a.created_at >= r.deleted_at - interval '1 minute'))),
              @since::timestamptz IS NULL OR r.deleted_at >= @since::timestamptz + interval '1 minute',
              r.deleted_at,
              COALESCE('{nameof(V4RecordBase.Timestamp)}' = ANY(string_to_array({editedFields}, ',')), false),
              {source}
            FROM {table} r
            WHERE r.id = ANY(@ids) AND r.deleted_at IS NOT NULL
            """;

        await db.Database.OpenConnectionAsync(ct);
        foreach (var chunk in ids.Chunk(Chunk))
        {
            await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = chunk });
            command.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text)
            {
                Value = MutationAuditInterceptor.EntityName(entity.ClrType),
            });
            command.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz)
            {
                Value = auditedSince is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : DBNull.Value,
            });

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var actor = reader.GetBoolean(2) ? DeletionActor.Person
                    : reader.GetBoolean(3) ? DeletionActor.System
                    : DeletionActor.Unknown;
                found[reader.GetGuid(0)] = new DeletedRow(
                    actor,
                    DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                    DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                    Source: reader.IsDBNull(6) ? null : reader.GetString(6),
                    TimeByPerson: reader.GetBoolean(5));
            }
        }

        return found;
    }
}
