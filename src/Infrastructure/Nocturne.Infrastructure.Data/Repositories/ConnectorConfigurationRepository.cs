using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IConnectorConfigurationRepository"/> over <see cref="NocturneDbContext"/>, one context
/// per call, saving each write.
/// </summary>
/// <remarks>
/// Registered transient, like the factory it holds. Writes are tracked reads and saves, which update
/// only the columns they change, so a health report cannot undo a configuration save. The vendor
/// state, resume state, enabled-flag and configuration writes are the exception on PostgreSQL: each is one
/// jsonb statement, so two writers of different keys on the same row cannot drop each other's key, as
/// a read-modify-write of the whole object could. A dropped crawl mark is stranded history the
/// failure marks exist to prevent, a toggle that re-wrote the configuration it read would undo a
/// configuration saved in between, and a configuration saved from a form that read the flag earlier
/// would undo a toggle. Same-key writes stay last-writer-wins.
/// </remarks>
public class ConnectorConfigurationRepository : IConnectorConfigurationRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly TimeProvider _time;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public ConnectorConfigurationRepository(INocturneDbContextFactory contexts, TimeProvider time)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _time = time;
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorConfigurationRecord?> FindAsync(string connectorName, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        var entity = await db.ConnectorConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ConnectorName == name, ct);
        return entity is null ? null : ToRecord(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<ConnectorConfigurationRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await ListAsync(db, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<ConnectorConfigurationRecord>> ListForTenantAsync(
        Guid tenantId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateForTenantAsync(tenantId, ct);
        return await ListAsync(db, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AnyAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ConnectorConfigurations.AnyAsync(ct);
    }

    /// <inheritdoc/>
    public virtual Task<ConnectorConfigurationRecord> SaveConfigurationAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy, CancellationToken ct) =>
        StoreConfigurationAsync(connectorName, configurationJson, encryptedAddressesJson, secretsJson: null, modifiedBy, ct);

    /// <inheritdoc/>
    public virtual Task<ConnectorConfigurationRecord> SaveConfigurationWithSecretsAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string secretsJson, string? modifiedBy,
        CancellationToken ct) =>
        StoreConfigurationAsync(connectorName, configurationJson, encryptedAddressesJson, secretsJson, modifiedBy, ct);

    /// <summary>Stores the configuration, and the secrets unless <paramref name="secretsJson"/> is null, which keeps them.</summary>
    private async Task<ConnectorConfigurationRecord> StoreConfigurationAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string? secretsJson, string? modifiedBy,
        CancellationToken ct)
    {
        modifiedBy = Fit(modifiedBy);
        await using var db = await _contexts.CreateAsync(ct);
        if (db.Database.IsNpgsql()
            && await SaveConfigurationInPlaceAsync(db, connectorName, configurationJson, encryptedAddressesJson, secretsJson, modifiedBy, readLastModified: null, ct) is { } record)
            return record;

        return await UpsertAsync(db, connectorName, modifiedBy,
            entity => SetConfiguration(entity, configurationJson, encryptedAddressesJson, secretsJson), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorConfigurationRecord?> SaveConfigurationUnchangedAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy,
        DateTimeOffset? readLastModified, CancellationToken ct)
    {
        modifiedBy = Fit(modifiedBy);
        await using var db = await _contexts.CreateAsync(ct);
        if (readLastModified is not null && db.Database.IsNpgsql())
            return await SaveConfigurationInPlaceAsync(
                db, connectorName, configurationJson, encryptedAddressesJson, secretsJson: null, modifiedBy, readLastModified, ct);

        var entity = await FindTrackedAsync(db, connectorName, ct);
        if (entity?.LastModified != readLastModified)
            return null;

        try
        {
            return await WriteAsync(db, entity, connectorName, modifiedBy,
                row => SetConfiguration(row, configurationJson, encryptedAddressesJson, secretsJson: null), ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.IsUniqueViolation())
        {
            return null;
        }
    }

    private static void SetConfiguration(
        ConnectorConfigurationEntity entity, string configurationJson, string? encryptedAddressesJson, string? secretsJson)
    {
        entity.ConfigurationJson = ConnectorEnabledKey.CarryOver(configurationJson, entity.ConfigurationJson);
        entity.EncryptedAddressesJson = encryptedAddressesJson;
        entity.SecretsJson = secretsJson ?? entity.SecretsJson;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SealAddressesAsync(
        string connectorName, string readConfigurationJson, string configurationJson, string encryptedAddressesJson, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        if (db.Database.IsNpgsql())
        {
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE connector_configurations
                SET configuration = {configurationJson}::jsonb,
                    encrypted_addresses = {encryptedAddressesJson}::jsonb,
                    sys_updated_at = {_time.GetUtcNow().UtcDateTime}
                WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                    AND configuration = {readConfigurationJson}::jsonb
                """, ct) > 0;
        }

        var entity = await FindTrackedAsync(db, name, ct);
        if (entity is null || entity.ConfigurationJson != readConfigurationJson)
            return false;

        entity.ConfigurationJson = configurationJson;
        entity.EncryptedAddressesJson = encryptedAddressesJson;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual Task<ConnectorConfigurationRecord> SaveSecretsAsync(
        string connectorName, string secretsJson, string? modifiedBy, CancellationToken ct) =>
        UpsertAsync(connectorName, Fit(modifiedBy), entity => entity.SecretsJson = secretsJson, ct);

    /// <inheritdoc/>
    public virtual async Task<bool> ReplaceSecretsAsync(
        string connectorName, string readSecretsJson, string secretsJson, string? modifiedBy, CancellationToken ct)
    {
        modifiedBy = Fit(modifiedBy);
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        var now = _time.GetUtcNow();
        if (db.Database.IsNpgsql())
        {
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE connector_configurations
                SET secrets = {secretsJson}::jsonb,
                    last_modified = {now},
                    modified_by = {modifiedBy},
                    sys_updated_at = {now.UtcDateTime}
                WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                    AND secrets = {readSecretsJson}::jsonb
                """, ct) > 0;
        }

        var entity = await FindTrackedAsync(db, name, ct);
        if (entity is null || entity.SecretsJson != readSecretsJson)
            return false;

        entity.SecretsJson = secretsJson;
        entity.LastModified = now;
        entity.ModifiedBy = modifiedBy;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorConfigurationRecord> SetActiveAsync(
        string connectorName, bool isActive, string? modifiedBy, CancellationToken ct)
    {
        modifiedBy = Fit(modifiedBy);
        await using var db = await _contexts.CreateAsync(ct);
        if (db.Database.IsNpgsql()
            && await SetEnabledInPlaceAsync(db, connectorName, isActive, modifiedBy, ct) is { } record)
            return record;

        return await UpsertAsync(db, connectorName, modifiedBy,
            entity => entity.ConfigurationJson = ConnectorEnabledKey.With(entity.ConfigurationJson, isActive), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorConfigurationRecord?> DeleteAsync(string connectorName, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await FindTrackedAsync(db, connectorName, ct);
        if (entity is null)
            return null;

        db.ConnectorConfigurations.Remove(entity);
        await db.SaveChangesAsync(ct);
        return ToRecord(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorConfigurationRecord?> RecordHealthAsync(
        string connectorName, ConnectorHealthUpdate update, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await FindTrackedAsync(db, connectorName, ct);
        if (entity is null)
            return null;

        if (update.LastSyncAttempt is { } attempt)
            entity.LastSyncAttempt = attempt;
        if (update.LastSuccessfulSync is { } success)
            entity.LastSuccessfulSync = success;
        if (update.ClearLastErrorMessage)
            entity.LastErrorMessage = null;
        else if (update.LastErrorMessage is { } message)
            entity.LastErrorMessage = FitErrorMessage(message);
        if (update.ClearLastErrorReason || update.LastErrorReason is not null)
        {
            var read = update.ClearLastErrorReason ? null : update.LastErrorRead;
            entity.LastErrorReason = update.ClearLastErrorReason ? null : update.LastErrorReason;
            entity.LastErrorRead = read?.Read;
            entity.LastErrorReadStatus = read?.Status;
        }
        if (update.ClearLastErrorAt)
            entity.LastErrorAt = null;
        else if (update.LastErrorAt is { } errorAt)
            entity.LastErrorAt = errorAt;
        if (update.IsHealthy is { } healthy)
            entity.IsHealthy = healthy;

        await db.SaveChangesAsync(ct);
        return ToRecord(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<JsonNode?> GetVendorStateAsync(string connectorName, string key, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        var json = await db.ConnectorConfigurations
            .Where(c => c.ConnectorName == name)
            .Select(c => c.VendorStateJson)
            .FirstOrDefaultAsync(ct);

        return ReadObject(json)[key]?.DeepClone();
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetVendorStateAsync(
        string connectorName, string key, JsonNode value, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        if (db.Database.IsNpgsql())
        {
            var json = value.ToJsonString();
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE connector_configurations
                SET sync_cursors = jsonb_set(CASE WHEN jsonb_typeof(sync_cursors) = 'object'
                    THEN sync_cursors ELSE jsonb_build_object() END, ARRAY[{key}], {json}::jsonb),
                    sys_updated_at = {_time.GetUtcNow().UtcDateTime}
                WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                """, ct) > 0;
        }

        return await UpdateVendorStateAsync(db, name, state => state[key] = value.DeepClone(), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RemoveVendorStateAsync(string connectorName, string key, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        if (db.Database.IsNpgsql())
        {
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE connector_configurations
                SET sync_cursors = (CASE WHEN jsonb_typeof(sync_cursors) = 'object'
                    THEN sync_cursors ELSE jsonb_build_object() END) - {key},
                    sys_updated_at = {_time.GetUtcNow().UtcDateTime}
                WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                """, ct) > 0;
        }

        return await UpdateVendorStateAsync(db, name, state => state.Remove(key), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<string, DateTime>> GetResumeStateAsync(
        string connectorName, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        var json = await db.ConnectorConfigurations
            .Where(c => c.ConnectorName == name)
            .Select(c => c.ResumeStateJson)
            .FirstOrDefaultAsync(ct);
        return ReadMarks(json);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetResumeStateAsync(
        string connectorName, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var name = ConnectorNames.Canonical(connectorName);
        if (db.Database.IsNpgsql())
        {
            var removed = changes.Where(c => c.Value is null).Select(c => c.Key).ToArray();
            // ISO-8601 UTC ("...Z"), as System.Text.Json writes it, so the read round-trips without
            // a timezone shift.
            var stored = JsonSerializer.Serialize(changes
                .Where(c => c.Value is not null)
                .ToDictionary(c => c.Key, c => c.Value!.Value.ToString("O", CultureInfo.InvariantCulture)));
            return await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE connector_configurations
                 SET backfill_low_water_marks = NULLIF(
                     (coalesce(backfill_low_water_marks, jsonb_build_object()) - {removed}::text[]) || {stored}::jsonb,
                     jsonb_build_object())
                 WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                 """,
                ct) > 0;
        }

        var config = await FindTrackedAsync(db, name, ct);
        if (config is null)
            return false;

        var marks = new Dictionary<string, DateTime>(ReadMarks(config.ResumeStateJson));
        foreach (var (key, mark) in changes)
        {
            if (mark is { } at)
                marks[key] = at;
            else
                marks.Remove(key);
        }

        config.ResumeStateJson = marks.Count == 0 ? null : JsonSerializer.Serialize(marks);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> ClearStateAsync(
        string connectorName, ConnectorStateSlots slots, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var config = await FindTrackedAsync(db, connectorName, ct);
        if (config is null)
            return false;

        if (slots.HasFlag(ConnectorStateSlots.Resume))
            config.ResumeStateJson = null;
        if (slots.HasFlag(ConnectorStateSlots.Vendor))
            config.VendorStateJson = KeptOf(ReadObject(config.VendorStateJson)) is { Count: > 0 } kept ? kept.ToJsonString() : null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>What clearing the vendor state keeps (<see cref="ConnectorVendorStateKeys"/>).</summary>
    private static JsonObject KeptOf(JsonObject state)
    {
        var kept = new JsonObject();
        if (state[ConnectorVendorStateKeys.ProfileZones] is { } zones && ConnectorProfileZone.TryReadList(zones, out _))
            kept[ConnectorVendorStateKeys.ProfileZones] = zones.DeepClone();
        if (state[ConnectorVendorStateKeys.ApprovedAddresses] is { } approved)
            kept[ConnectorVendorStateKeys.ApprovedAddresses] = approved.DeepClone();
        if (state[ConnectorVendorStateKeys.ReadMode] is { } readMode)
            kept[ConnectorVendorStateKeys.ReadMode] = readMode.DeepClone();
        return kept;
    }

    private static IReadOnlyDictionary<string, DateTime> ReadMarks(string? json) =>
        json is null
            ? new Dictionary<string, DateTime>()
            : (JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json) ?? [])
                .ToDictionary(m => m.Key, m => DateTime.SpecifyKind(m.Value, DateTimeKind.Utc));

    /// <summary>
    /// Writes the <c>enabled</c> key alone on PostgreSQL, dropping any spelling of it that differs in
    /// case; null when the connector has no row. A row deleted after the update matched it is not
    /// "no row": the caller must not create it again, so that case throws, as a tracked save of a
    /// vanished row does.
    /// </summary>
    private async Task<ConnectorConfigurationRecord?> SetEnabledInPlaceAsync(
        NocturneDbContext db, string connectorName, bool isActive, string? modifiedBy, CancellationToken ct)
    {
        var name = ConnectorNames.Canonical(connectorName);
        var now = _time.GetUtcNow();
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE connector_configurations
            SET configuration = jsonb_set(
                    coalesce((SELECT jsonb_object_agg(e.key, e.value)
                              FROM jsonb_each(CASE WHEN jsonb_typeof(configuration) = 'object'
                                  THEN configuration ELSE jsonb_build_object() END) AS e
                              WHERE lower(e.key) <> {ConnectorEnabledKey.Name}), jsonb_build_object()),
                    ARRAY[{ConnectorEnabledKey.Name}], to_jsonb({isActive})),
                last_modified = {now},
                modified_by = {modifiedBy},
                sys_updated_at = {now.UtcDateTime}
            WHERE tenant_id = {db.TenantId} AND connector_name = {name}
            """, ct);
        return updated == 0 ? null : await ReadWrittenAsync(db, name);
    }

    /// <summary>
    /// Stores the configuration on PostgreSQL in one statement that keeps the stored <c>enabled</c>
    /// key, whatever the document carries, so a toggle committed first is never undone by a save
    /// that read the configuration before it. A stored row with no key takes the document's, as
    /// <see cref="ConnectorEnabledKey.CarryOver"/> does. Null when the connector has no row, or
    /// <paramref name="readLastModified"/> is given and is not when it was last modified. A row deleted
    /// after the update matched it throws, as in <see cref="SetEnabledInPlaceAsync"/>.
    /// </summary>
    private async Task<ConnectorConfigurationRecord?> SaveConfigurationInPlaceAsync(
        NocturneDbContext db, string connectorName, string configurationJson, string? encryptedAddressesJson, string? secretsJson,
        string? modifiedBy, DateTimeOffset? readLastModified, CancellationToken ct)
    {
        var name = ConnectorNames.Canonical(connectorName);
        var now = _time.GetUtcNow();
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE connector_configurations
            SET configuration = coalesce((SELECT jsonb_object_agg(e.key, e.value)
                                          FROM jsonb_each({configurationJson}::jsonb) AS e
                                          WHERE lower(e.key) <> {ConnectorEnabledKey.Name}), jsonb_build_object())
                    || coalesce((SELECT jsonb_build_object({ConnectorEnabledKey.Name}, s.value)
                                 FROM jsonb_each(CASE WHEN jsonb_typeof(configuration) = 'object'
                                     THEN configuration ELSE jsonb_build_object() END) AS s
                                 WHERE lower(s.key) = {ConnectorEnabledKey.Name}
                                 LIMIT 1),
                             (SELECT jsonb_build_object({ConnectorEnabledKey.Name}, d.value)
                              FROM jsonb_each({configurationJson}::jsonb) AS d
                              WHERE lower(d.key) = {ConnectorEnabledKey.Name}
                              LIMIT 1),
                             jsonb_build_object()),
                encrypted_addresses = {encryptedAddressesJson}::jsonb,
                secrets = coalesce({secretsJson}::jsonb, secrets),
                last_modified = {now},
                modified_by = {modifiedBy},
                sys_updated_at = {now.UtcDateTime}
            WHERE tenant_id = {db.TenantId} AND connector_name = {name}
                AND last_modified = coalesce({readLastModified}::timestamptz, last_modified)
            """, ct);
        return updated == 0 ? null : await ReadWrittenAsync(db, name);
    }

    /// <summary>An account name can be longer than the column.</summary>
    private static string? Fit(string? modifiedBy) =>
        modifiedBy is null ? null : ColumnText.Fit(modifiedBy, ConnectorConfigurationEntity.ModifiedByLength);

    /// <summary>
    /// The row as an in-place write left it. The write is committed, so a caller who leaves now still gets the record,
    /// and does what has to follow the write.
    /// </summary>
    private static async Task<ConnectorConfigurationRecord> ReadWrittenAsync(NocturneDbContext db, string name)
    {
        var entity = await db.ConnectorConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ConnectorName == name, CancellationToken.None);
        return entity is null
            ? throw new DbUpdateConcurrencyException("The connector configuration was deleted while it was written.")
            : ToRecord(entity);
    }

    private async Task<ConnectorConfigurationRecord> UpsertAsync(
        string connectorName,
        string? modifiedBy,
        Action<ConnectorConfigurationEntity> change,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await UpsertAsync(db, connectorName, modifiedBy, change, ct);
    }

    private async Task<ConnectorConfigurationRecord> UpsertAsync(
        NocturneDbContext db,
        string connectorName,
        string? modifiedBy,
        Action<ConnectorConfigurationEntity> change,
        CancellationToken ct)
    {
        var entity = await FindTrackedAsync(db, connectorName, ct);
        return await WriteAsync(db, entity, connectorName, modifiedBy, change, ct);
    }

    private async Task<ConnectorConfigurationRecord> WriteAsync(
        NocturneDbContext db,
        ConnectorConfigurationEntity? entity,
        string connectorName,
        string? modifiedBy,
        Action<ConnectorConfigurationEntity> change,
        CancellationToken ct)
    {
        if (entity is null)
        {
            entity = new ConnectorConfigurationEntity
            {
                ConnectorName = connectorName,
                ConfigurationJson = "{}",
                SecretsJson = "{}",
                ModifiedBy = modifiedBy,
            };
            change(entity);
            db.ConnectorConfigurations.Add(entity);
        }
        else
        {
            change(entity);
            entity.LastModified = _time.GetUtcNow();
            entity.ModifiedBy = modifiedBy;
        }

        await db.SaveChangesAsync(ct);
        return ToRecord(entity);
    }

    private async Task<bool> UpdateVendorStateAsync(
        NocturneDbContext db, string connectorName, Action<JsonObject> update, CancellationToken ct)
    {
        var entity = await FindTrackedAsync(db, connectorName, ct);
        if (entity is null)
            return false;

        var state = ReadObject(entity.VendorStateJson);
        update(state);
        entity.VendorStateJson = state.ToJsonString();

        await db.SaveChangesAsync(ct);
        return true;
    }

    private static Task<ConnectorConfigurationEntity?> FindTrackedAsync(
        NocturneDbContext db, string connectorName, CancellationToken ct)
    {
        var name = ConnectorNames.Canonical(connectorName);
        return db.ConnectorConfigurations.FirstOrDefaultAsync(c => c.ConnectorName == name, ct);
    }

    private static async Task<IReadOnlyList<ConnectorConfigurationRecord>> ListAsync(
        NocturneDbContext db, CancellationToken ct)
    {
        var entities = await db.ConnectorConfigurations.AsNoTracking()
            .OrderBy(c => c.ConnectorName)
            .ToListAsync(ct);
        return entities.Select(ToRecord).ToList();
    }

    private static JsonObject ReadObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new JsonObject();

        try
        {
            // Shared keys include progress snapshots, which are not cursors.
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            // A corrupt blob reads as empty, so it can never wedge a sync.
            return new JsonObject();
        }
    }

    private static string FitErrorMessage(string message)
    {
        const string marker = "... (truncated)";
        const int max = ConnectorConfigurationRecord.LastErrorMessageMaxLength;

        if (message.Length <= max)
            return message;

        return ColumnText.Fit(message, max - marker.Length) + marker;
    }

    private static ConnectorConfigurationRecord ToRecord(ConnectorConfigurationEntity entity) => new(
        entity.TenantId,
        entity.ConnectorName,
        entity.ConfigurationJson,
        entity.SecretsJson,
        entity.EncryptedAddressesJson,
        entity.SchemaVersion,
        entity.LastModified,
        entity.ModifiedBy,
        entity.LastSyncAttempt,
        entity.LastSuccessfulSync,
        entity.LastErrorMessage,
        entity.LastErrorReason,
        // An older version writes a new reason and leaves the read of the one before.
        entity.LastErrorRead is { } read && ConnectorFailedRead.Explains(entity.LastErrorReason)
            ? new ConnectorFailedRead(read, entity.LastErrorReadStatus)
            : null,
        entity.LastErrorAt,
        entity.IsHealthy,
        entity.VendorStateJson,
        entity.ResumeStateJson);
}
