using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IDemoDataPurge"/> over <see cref="NocturneDbContext"/>: one table list per group, the
/// one owner of "everything the demo service wrote" for every caller that clears demo data.
/// </summary>
/// <remarks>
/// <see cref="PurgeAsync"/> reads as the scope's tenant. The tenant overloads pin the tenant the caller
/// looked up and report as it in a job scope, since a platform admin's own scope resolves none and
/// the report would clear nothing. The keeper of the override spans runs in such a scope for the same reason.
/// </remarks>
public class DemoDataPurgeRepository(
    INocturneDbContextFactory contexts,
    TimeProvider time,
    IServiceScopeFactory scopes,
    IStatusOverrideKeeper overrides,
    IRecordChangePublisher? changes = null) : IDemoDataPurge
{
    private const string AuditEndpoint = "service:demo-purge";

    private static readonly IReadOnlyList<V4RecordTable> GlucoseTables = V4RecordTables.OfKind(V4RecordKind.Glucose);

    private static readonly IReadOnlyList<V4RecordTable> TreatmentTables =
        V4RecordTables.OfKind(V4RecordKind.Treatment, V4RecordKind.StateSpan);

    private static readonly IReadOnlyList<V4RecordTable> DeviceStatusTables = V4RecordTables.OfKind(V4RecordKind.DeviceStatus);

    /// <summary>Purged with the treatments, and not counted with them: a placement is a part of the treatment that placed it.</summary>
    private static readonly IReadOnlyList<V4RecordTable> PlacementTables = V4RecordTables.OfKind(V4RecordKind.Placement);

    private static readonly IReadOnlyList<V4RecordTable> PurgedTables =
        [.. GlucoseTables, .. TreatmentTables, .. PlacementTables, .. DeviceStatusTables];

    private const string DemoLabResultNote = "Demo lab result";

    private static readonly Type[] GlucoseModels = [.. GlucoseTables.Select(t => t.Model)];

    private static readonly Type[] TreatmentModels =
        [.. TreatmentTables.Select(t => t.Model), .. PlacementTables.Select(t => t.Model), typeof(CompressionLowSuggestion), typeof(LabHbA1cResult)];

    private static readonly Type[] DeviceStatusModels = [.. DeviceStatusTables.Select(t => t.Model), typeof(StateSpan)];

    /// <inheritdoc/>
    public async Task<DemoPurgeCounts> PurgeAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var written = new HashSet<Type>();
        try
        {
            var treatments = await RunAsync(written, TreatmentModels, () => DeleteTreatmentsAsync(db, ct));
            var glucose = await RunAsync(written, GlucoseModels, () => DeleteGlucoseAsync(db, ct));
            var deviceStatus = await RunAsync(written, DeviceStatusModels, () => DeleteDeviceStatusAsync(db, overrides.KeepHeldAsync, ct));
            return new DemoPurgeCounts(glucose, treatments, deviceStatus);
        }
        finally
        {
            await ReportAsync(written, changes);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> HoldsDataAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        foreach (var table in PurgedTables)
        {
            if (await table.HoldsDataSourceAsync(db, DataSources.DemoService, ct))
                return true;
        }

        return await db.CompressionLowSuggestions.AnyAsync(s => s.DataSource == DataSources.DemoService, ct)
            || await db.LabHbA1cResults.AnyAsync(result => result.Note == DemoLabResultNote, ct);
    }

    /// <inheritdoc/>
    public async Task<long> PurgeEntriesAsync(TenantContext tenant, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenant.TenantId, ct);
        var written = new HashSet<Type>();
        try
        {
            return await RunAsync(written, GlucoseModels, () => DeleteGlucoseAsync(db, ct));
        }
        finally
        {
            await ReportInTenantAsync(written, tenant);
        }
    }

    /// <inheritdoc/>
    public async Task<long> PurgeTreatmentsAsync(TenantContext tenant, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenant.TenantId, ct);
        var written = new HashSet<Type>();
        try
        {
            var treatments = await RunAsync(written, TreatmentModels, () => DeleteTreatmentsAsync(db, ct));
            var deviceStatus = await RunAsync(written, DeviceStatusModels, () => DeleteDeviceStatusAsync(
                db, (contested, token) => KeepHeldInTenantAsync(contested, tenant, token), ct));
            return treatments + deviceStatus;
        }
        finally
        {
            await ReportInTenantAsync(written, tenant);
        }
    }

    private static async Task<long> DeleteAsync(
        NocturneDbContext db, IReadOnlyList<V4RecordTable> tables, CancellationToken ct)
    {
        long deleted = 0;
        foreach (var table in tables)
            deleted += await table.PurgeAsync(db, DataSources.DemoService, ct);
        return deleted;
    }

    private static Task<long> DeleteGlucoseAsync(NocturneDbContext db, CancellationToken ct) =>
        DeleteAsync(db, GlucoseTables, ct);

    private async Task<long> DeleteTreatmentsAsync(NocturneDbContext db, CancellationToken ct)
    {
        var deleted = await DeleteAsync(db, TreatmentTables, ct);
        await DeleteAsync(db, PlacementTables, ct);
        var demoAcceptedSpanIds = (await db.StateSpans
                .Where(s => s.Source == "compression-low-detection" && s.MetadataJson != null)
                .Select(s => new { s.Id, s.MetadataJson })
                .ToListAsync(ct))
            .Where(span => HasDemoSeedMarker(span.MetadataJson))
            .Select(span => span.Id)
            .ToArray();
        if (demoAcceptedSpanIds.Length > 0)
            deleted += await db.StateSpans.PurgeAsync(s => demoAcceptedSpanIds.Contains(s.Id), ct);
        deleted += await db.CompressionLowSuggestions.PurgeAsync(
            s => s.DataSource == DataSources.DemoService, ct);
        deleted += await db.LabHbA1cResults
            .Where(result => result.Note == DemoLabResultNote)
            .ExecuteUpdateAsync(update => update.SetProperty(
                result => result.DeletedAt, time.GetUtcNow().UtcDateTime), ct);
        return deleted;
    }

    /// <summary>
    /// Deletes the demo statuses with the override spans they opened (<see cref="StatusOverrideSpans"/>), but the
    /// spans <paramref name="keepHeld"/> keeps.
    /// </summary>
    /// <remarks>
    /// A hard-deleted status no longer names its span, so the spans no other status can carry go first: a purge that
    /// stops partway then finds the rest again by the statuses it left.
    /// </remarks>
    private static async Task<long> DeleteDeviceStatusAsync(
        NocturneDbContext db,
        Func<IReadOnlyCollection<OpenedStatusOverride>, CancellationToken, Task<IReadOnlyList<Guid>>> keepHeld,
        CancellationToken ct)
    {
        var opened = await db.OverridesOpenedByAsync(
            RecordSelector.ForSource(DataSources.DemoService), includingDeleted: true, ct);
        long deleted = await PurgeSpansAsync(db, [.. opened.Where(o => !o.Contested).Select(o => o.Opened.Id)], ct);
        deleted += await DeleteAsync(db, DeviceStatusTables, ct);

        List<OpenedStatusOverride> contested = [.. opened.Where(o => o.Contested).Select(o => o.Opened)];
        if (contested.Count > 0)
            deleted += await PurgeSpansAsync(db, [.. await keepHeld(contested, ct)], ct);
        return deleted;
    }

    private static async Task<int> PurgeSpansAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0
            ? 0
            : await db.ExecuteInTransactionAsync(async token =>
            {
                await db.PlanForEachArrayAsync(ids.Length, token);
                return await db.StateSpans.PurgeAsync(s => ids.Contains(s.Id), token);
            }, ct: ct);

    private async Task<IReadOnlyList<Guid>> KeepHeldInTenantAsync(
        IReadOnlyCollection<OpenedStatusOverride> contested, TenantContext tenant, CancellationToken ct)
    {
        await using var job = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        return await job.ServiceProvider.GetRequiredService<IStatusOverrideKeeper>().KeepHeldAsync(contested, ct);
    }

    private static bool HasDemoSeedMarker(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata))
            return false;

        try
        {
            using var document = JsonDocument.Parse(metadata);
            return document.RootElement.TryGetProperty("DemoSeed", out var marker)
                && marker.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<long> RunAsync(HashSet<Type> written, Type[] models, Func<Task<long>> purge)
    {
        var deleted = 0L;
        var completed = false;
        try
        {
            deleted = await purge();
            completed = true;
            return deleted;
        }
        finally
        {
            if (!completed || deleted > 0)
                written.UnionWith(models);
        }
    }

    private static Task ReportAsync(HashSet<Type> written, IRecordChangePublisher? target) =>
        written.Count == 0
            ? Task.CompletedTask
            : target.PublishWrittenAsync(written);

    private async Task ReportInTenantAsync(HashSet<Type> written, TenantContext tenant)
    {
        if (written.Count == 0)
            return;

        await using var job = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        await ReportAsync(written, job.ServiceProvider.GetRequiredService<IRecordChangePublisher>());
    }
}
