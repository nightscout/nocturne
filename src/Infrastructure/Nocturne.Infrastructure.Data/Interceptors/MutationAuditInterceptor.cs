using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>
/// SaveChanges interceptor that captures mutation diffs for auditable entities
/// and appends <see cref="MutationAuditLogEntity"/> records to the same save
/// transaction. Registered as a singleton; the actor is the <see cref="NocturneDbContext.AuditContext"/>
/// of the context being saved.
/// </summary>
/// <param name="entityIds">Keys the id of an <see cref="AuditHashedEntityIdAttribute"/> entity; a save
/// that audits one without it throws.</param>
public class MutationAuditInterceptor(IAuditEntityIdKey? entityIds = null) : SaveChangesInterceptor
{
    private static readonly ConcurrentDictionary<(Type EntityType, string PropertyName), AuditJsonDiffAttribute>
        JsonDiffCache = new();

    private static readonly ConcurrentDictionary<(Type EntityType, string PropertyName), AuditPropertyBehavior>
        PropertyBehaviorCache = new();

    private static readonly ConcurrentDictionary<(Type EntityType, string PropertyName), bool> UploadedFieldsCache = new();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // A record that holds an infinity can still be corrected or deleted.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>The <c>entity_type</c> an audit row records for <paramref name="entityType"/>.</summary>
    internal static string EntityName(Type entityType) => entityType.Name.Replace("Entity", "");

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not NocturneDbContext context)
            return new ValueTask<InterceptionResult<int>>(result);

        // The DI scope that created the context supplies its actor (TenantReadContext), so a save
        // made in a child scope is attributed by that scope rather than by an enclosing request. A
        // context with no scope has none.
        var auditContext = context.AuditContext;

        var auditEntries = new List<MutationAuditLogEntity>();
        var now = context.NowAtStoredPrecision();

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            // Maintain the dedup flag carried by every soft-deletable row, audited or not: a
            // user-initiated soft-delete blocks connector resync from re-creating the row; a system
            // sweep or a restore does not. A hard delete removes the row, so only soft-delete
            // transitions (Modified state) are read.
            if (entry.State == EntityState.Modified && entry.Entity is ISoftDeletable)
            {
                var deletedAt = entry.Property(nameof(ISoftDeletable.DeletedAt));
                var wasDeleted = deletedAt.OriginalValue is not null;
                var isDeleted = deletedAt.CurrentValue is not null;
                if (!wasDeleted && isDeleted)
                    entry.Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = !auditContext.IsSystemMutation();
                else if (wasDeleted && !isDeleted)
                {
                    entry.Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = false;
                    if (PatientRecordRetention.Covers(entry.Metadata.ClrType))
                        entry.Property(NocturneDbContext.ReleasedDeleteAtProperty).CurrentValue = null;
                }
            }

            if (RowOf(context, entry, entityIds, now) is { } row)
                auditEntries.Add(row);
        }

        if (auditEntries.Count > 0)
            context.Set<MutationAuditLogEntity>().AddRange(auditEntries);

        return new ValueTask<InterceptionResult<int>>(result);
    }

    /// <summary>
    /// The audit row of the change <paramref name="entry"/> holds, or null when it is not one to record: the entity
    /// is not auditable, nothing recorded changed, or no person made it.
    /// </summary>
    internal static MutationAuditLogEntity? RowOf(
        NocturneDbContext context, EntityEntry entry, IAuditEntityIdKey? entityIds, DateTime now)
    {
        if (entry.Entity is not IAuditable)
            return null;

        var (action, changesJson) = DetermineActionAndChanges(entry);

        // Skip if Modified state but no actual field changes
        if (action == "update" && changesJson is null)
            return null;

        // System/connector/background mutations have no human actor. They are high-volume
        // automated data ingestion (CGM readings, temp basals, etc.) whose provenance is
        // already captured on the records themselves (data_source), so they are not recorded
        // here — auditing them grew this table to 36GB / ~1.8M rows-per-day in production.
        // The soft-delete/dedup maintenance of a save still runs for these mutations.
        if (context.AuditContext.IsSystemMutation())
            return null;

        return MutationAuditLogEntity.Create(
            context.TenantId,
            context.AuditContext,
            EntityName(entry.Entity.GetType()),
            AuditedEntityIds.Recorded(entry.Entity.GetType(), GetEntityId(entry), entityIds),
            action,
            changesJson,
            now);
    }

    private static (string Action, string? ChangesJson) DetermineActionAndChanges(EntityEntry entry)
    {
        return entry.State switch
        {
            EntityState.Added => ("create", null),
            EntityState.Deleted => ("delete", BuildDeleteSnapshot(entry)),
            EntityState.Modified => DetermineModifiedAction(entry),
            _ => throw new InvalidOperationException($"Unexpected entity state: {entry.State}")
        };
    }

    private static (string Action, string? ChangesJson) DetermineModifiedAction(EntityEntry entry)
    {
        // Detect soft delete: ISoftDeletable.DeletedAt changed null -> non-null
        if (entry.Entity is ISoftDeletable)
        {
            var deletedAtProp = entry.Property(nameof(ISoftDeletable.DeletedAt));
            var oldValue = deletedAtProp.OriginalValue as DateTime?;
            var newValue = deletedAtProp.CurrentValue as DateTime?;

            if (oldValue is null && newValue is not null)
                return ("delete", BuildDeleteSnapshot(entry));

            if (oldValue is not null && newValue is null)
                return ("restore", BuildRestoreSnapshot(entry));
        }

        var changes = BuildUpdateChanges(entry);
        return ("update", changes);
    }

    private static string? BuildUpdateChanges(EntityEntry entry)
    {
        var changes = new Dictionary<string, object>();

        foreach (var prop in entry.Properties)
        {
            if (prop.Metadata.IsPrimaryKey())
                continue;

            var behavior = GetPropertyBehavior(entry.Entity.GetType(), prop.Metadata.Name);

            if (behavior == AuditPropertyBehavior.Ignored)
                continue;

            if (!prop.IsModified)
                continue;

            var oldValue = Recorded(entry, prop, prop.OriginalValue);
            var newValue = Recorded(entry, prop, prop.CurrentValue);

            if (Equals(oldValue, newValue))
                continue;

            if (behavior == AuditPropertyBehavior.JsonDiff)
            {
                AuditJsonDiff.AddChanges(
                    changes, prop.Metadata.Name, JsonDiffOf(entry, prop), oldValue as string, newValue as string);
            }
            else if (behavior == AuditPropertyBehavior.Redacted)
            {
                changes[prop.Metadata.Name] = new Dictionary<string, object?>
                {
                    ["old"] = "[redacted]",
                    ["new"] = "[redacted]"
                };
            }
            else
            {
                changes[prop.Metadata.Name] = new Dictionary<string, object?>
                {
                    ["old"] = oldValue,
                    ["new"] = newValue
                };
            }
        }

        if (changes.Count == 0)
            return null;

        return JsonSerializer.Serialize(changes, JsonOptions);
    }

    /// <summary>
    /// The audit snapshot of an entity as it was before a delete: every property that is not its key or
    /// <see cref="AuditIgnoredAttribute"/>, a <see cref="AuditRedactedAttribute"/> one as
    /// <c>[redacted]</c>, an <see cref="AuditJsonDiffAttribute"/> one as its values
    /// and an unreadable one as <c>[unreadable]</c>.
    /// </summary>
    internal static string BuildDeleteSnapshot(EntityEntry entry) => BuildSnapshot(entry, prop => prop.OriginalValue);

    private static string BuildRestoreSnapshot(EntityEntry entry) => BuildSnapshot(entry, prop => prop.CurrentValue);

    private static string BuildSnapshot(EntityEntry entry, Func<PropertyEntry, object?> read)
    {
        var snapshot = new Dictionary<string, object?>();

        foreach (var prop in entry.Properties)
        {
            if (prop.Metadata.IsPrimaryKey())
                continue;

            var behavior = GetPropertyBehavior(entry.Entity.GetType(), prop.Metadata.Name);

            if (behavior == AuditPropertyBehavior.Ignored)
                continue;

            if (behavior == AuditPropertyBehavior.JsonDiff)
                AuditJsonDiff.AddSnapshot(snapshot, prop.Metadata.Name, JsonDiffOf(entry, prop), read(prop) as string);
            else
                snapshot[prop.Metadata.Name] = behavior == AuditPropertyBehavior.Redacted
                    ? "[redacted]"
                    : Recorded(entry, prop, read(prop));
        }

        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    /// <summary>Whether the audit log records only that the property changed.</summary>
    internal static bool IsAuditRedacted(Type entityType, string propertyName) =>
        GetPropertyBehavior(entityType, propertyName) == AuditPropertyBehavior.Redacted;

    /// <summary>Whether the property is left out of the audit log and of what counts as a change.</summary>
    internal static bool IsAuditIgnored(Type entityType, string propertyName) =>
        GetPropertyBehavior(entityType, propertyName) == AuditPropertyBehavior.Ignored;

    /// <summary>
    /// The value as recorded: a stored value its converter could not read is not known, so it is
    /// recorded as such rather than as what the converter read it as. A <see cref="HoldsUploadedFieldsAttribute"/>
    /// one is recorded without the credentials an old upload left in it.
    /// </summary>
    private static object? Recorded(EntityEntry entry, PropertyEntry prop, object? value) =>
        prop.Metadata.GetValueConverter() is Converters.IUnreadableValues converter && converter.IsUnreadable(value) ? "[unreadable]"
        : value is string json && HoldsUploadedFields(entry.Entity.GetType(), prop.Metadata.Name) ? HoldsUploadedFieldsAttribute.WithoutCredentials(json)
        : value;

    private static bool HoldsUploadedFields(Type entityType, string propertyName) =>
        UploadedFieldsCache.GetOrAdd((entityType, propertyName), key =>
            key.EntityType.GetProperty(key.PropertyName, BindingFlags.Public | BindingFlags.Instance)?
                .GetCustomAttribute<HoldsUploadedFieldsAttribute>() is not null);

    private static AuditJsonDiffAttribute JsonDiffOf(EntityEntry entry, PropertyEntry prop) =>
        JsonDiffCache.GetOrAdd((entry.Entity.GetType(), prop.Metadata.Name), key =>
            key.EntityType.GetProperty(key.PropertyName, BindingFlags.Public | BindingFlags.Instance)!
                .GetCustomAttribute<AuditJsonDiffAttribute>()!);

    internal static Guid GetEntityId(EntityEntry entry)
    {
        var idProp = entry.Property("Id");
        return (Guid)idProp.CurrentValue!;
    }

    private static AuditPropertyBehavior GetPropertyBehavior(Type entityType, string propertyName)
    {
        return PropertyBehaviorCache.GetOrAdd((entityType, propertyName), key =>
        {
            var property = key.EntityType.GetProperty(key.PropertyName,
                BindingFlags.Public | BindingFlags.Instance);

            if (property is null)
                return AuditPropertyBehavior.Normal;

            if (property.GetCustomAttribute<AuditIgnoredAttribute>() is not null)
                return AuditPropertyBehavior.Ignored;

            if (property.GetCustomAttribute<AuditRedactedAttribute>() is not null
                || key.EntityType.GetCustomAttribute<AuditRedactedInheritedAttribute>()?.Properties.Contains(key.PropertyName) == true)
                return AuditPropertyBehavior.Redacted;

            if (property.GetCustomAttribute<AuditJsonDiffAttribute>() is not null)
                return AuditPropertyBehavior.JsonDiff;

            return AuditPropertyBehavior.Normal;
        });
    }

    private enum AuditPropertyBehavior
    {
        Normal,
        Ignored,
        Redacted,
        JsonDiff
    }
}
