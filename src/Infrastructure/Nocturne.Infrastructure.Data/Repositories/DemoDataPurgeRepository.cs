using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    IRecordChangePublisher? changes = null,
    ILogger<DemoDataPurgeRepository>? logger = null) : IDemoDataPurge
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
        var reopened = new HashSet<Guid>();
        try
        {
            var treatments = await RunAsync(written, TreatmentModels, () => DeleteTreatmentsAsync(db, reopened, ct));
            var glucose = await RunAsync(written, GlucoseModels, () => DeleteGlucoseAsync(db, ct));
            var deviceStatus = await RunAsync(
                written, DeviceStatusModels, () => DeleteDeviceStatusAsync(db, overrides.KeepHeldAsync, reopened, ct));
            return new DemoPurgeCounts(glucose, treatments, deviceStatus);
        }
        finally
        {
            await ReportAsync(db, written, reopened, changes);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> HoldsDataAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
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
            await ReportInTenantAsync(db, written, reopened: [], tenant);
        }
    }

    /// <inheritdoc/>
    public async Task<long> PurgeTreatmentsAsync(TenantContext tenant, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenant.TenantId, ct);
        var written = new HashSet<Type>();
        var reopened = new HashSet<Guid>();
        try
        {
            var treatments = await RunAsync(written, TreatmentModels, () => DeleteTreatmentsAsync(db, reopened, ct));
            var deviceStatus = await RunAsync(written, DeviceStatusModels, () => DeleteDeviceStatusAsync(
                db, (opened, leaving, token) => KeepHeldInTenantAsync(opened, leaving, tenant, token), reopened, ct));
            return treatments + deviceStatus;
        }
        finally
        {
            await ReportInTenantAsync(db, written, reopened, tenant);
        }
    }

    private static async Task<long> DeleteAsync(
        NocturneDbContext db, IReadOnlyList<V4RecordTable> tables, ISet<Guid> reopened, CancellationToken ct)
    {
        long deleted = 0;
        foreach (var table in tables)
            deleted += await table.PurgeAsync(db, DataSources.DemoService, reopened, ct);
        return deleted;
    }

    private static Task<long> DeleteGlucoseAsync(NocturneDbContext db, CancellationToken ct) =>
        DeleteAsync(db, GlucoseTables, reopened: new HashSet<Guid>(), ct);

    private async Task<long> DeleteTreatmentsAsync(NocturneDbContext db, ISet<Guid> reopened, CancellationToken ct)
    {
        var deleted = await DeleteAsync(db, TreatmentTables, reopened, ct);
        await DeleteAsync(db, PlacementTables, reopened, ct);
        var demoAcceptedSpanIds = (await db.StateSpans
                .Where(s => s.Source == "compression-low-detection" && s.MetadataJson != null)
                .Select(s => new { s.Id, s.MetadataJson })
                .ToListAsync(ct))
            .Where(span => HasDemoSeedMarker(span.MetadataJson))
            .Select(span => span.Id)
            .ToArray();
        if (demoAcceptedSpanIds.Length > 0)
            deleted += await db.StateSpans.PurgeAsync(s => demoAcceptedSpanIds.Contains(s.Id), reopened, ct);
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
    /// A hard-deleted status no longer names its span, so the spans are moved or deleted before any status is: a purge
    /// that stops partway then finds the rest again by the statuses it left.
    /// </remarks>
    private static async Task<long> DeleteDeviceStatusAsync(
        NocturneDbContext db,
        Func<OpenedStatusOverrides, RecordSelector, CancellationToken, Task<IReadOnlyList<Guid>>> keepHeld,
        ISet<Guid> reopened,
        CancellationToken ct)
    {
        var demo = RecordSelector.ForSource(DataSources.DemoService);
        var opened = await db.OverridesOpenedByAsync(demo, includingDeleted: true, ct);
        IReadOnlyList<Guid> unheld = opened.Live.Spans.Count == 0 ? [] : await keepHeld(opened.Live, demo, ct);
        long deleted = await PurgeSpansAsync(db, [.. opened.Deleted, .. unheld], reopened, ct);
        return deleted + await DeleteAsync(db, DeviceStatusTables, reopened, ct);
    }

    private static async Task<int> PurgeSpansAsync(
        NocturneDbContext db, Guid[] ids, ISet<Guid> reopened, CancellationToken ct) =>
        ids.Length == 0
            ? 0
            : await db.ExecuteInTransactionAsync(async token =>
            {
                await db.PlanForEachArrayAsync(ids.Length, token);
                return await db.StateSpans.PurgeAsync(s => ids.Contains(s.Id), reopened, token);
            }, ct: ct);

    private async Task<IReadOnlyList<Guid>> KeepHeldInTenantAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, TenantContext tenant, CancellationToken ct)
    {
        await using var job = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        return await job.ServiceProvider.GetRequiredService<IStatusOverrideKeeper>().KeepHeldAsync(opened, leaving, ct);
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

    private async Task ReportAsync(
        NocturneDbContext db, HashSet<Type> written, IReadOnlyCollection<Guid> reopened, IRecordChangePublisher? target)
    {
        if (written.Count == 0)
            return;

        await target.PublishWrittenAsync(written);
        await ReopenedSpans.AnnounceAsync(db, reopened, target, logger);
    }

    private async Task ReportInTenantAsync(
        NocturneDbContext db, HashSet<Type> written, IReadOnlyCollection<Guid> reopened, TenantContext tenant)
    {
        if (written.Count == 0)
            return;

        await using var job = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        await ReportAsync(db, written, reopened, job.ServiceProvider.GetRequiredService<IRecordChangePublisher>());
    }
}
