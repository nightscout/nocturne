using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// The tables that carry the <see cref="HistoryPage"/> index are listed in Infrastructure, while the
/// tables the history endpoints page live here, so only the model ties the two together.
/// </summary>
[Trait("Category", "Unit")]
public class HistoryPagedIndexTests
{
    [Fact]
    public void TheHistoryIndexCoversExactlyTheTablesReadBySysUpdatedAt()
    {
        var paged = LegacyTreatmentTables.All
            .Except(LegacyTreatmentTables.StateSpanTables)
            .Select(t => t is LegacyProfileActivationTable
                ? typeof(ProfileActivationEntity)
                : t.GetType().GetGenericArguments()[1])
            .Concat(DeviceStatusHistoryTables)
            .Concat(EntryHistoryTables)
            .Concat(ProfileHistoryTables)
            .Concat(LastModifiedReadTables)
            .ToList();

        paged.Should().HaveCount(22, "an empty set would let the equality below pass vacuously");

        var walked = paged.Concat(BackfillWalkedTables()).Distinct().ToList();

        var indexed = Model().GetEntityTypes()
            .Where(e => e.GetIndexes().Any(IsHistoryIndex))
            .Select(e => e.ClrType)
            .ToList();

        indexed.Should().BeEquivalentTo(walked,
            "every table a history endpoint pages on sys_updated_at, the last-modified read takes the newest stamp of, or the legacy id case backfill walks, needs the index, and no other table does");
    }

    /// <summary>
    /// The projection's state-span tables page <c>state_spans</c> on <c>sys_updated_at</c> within one
    /// category, so their index leads with the category after the tenant.
    /// </summary>
    [Fact]
    public void TheStateSpanHistoryIndexServesTheStateSpanTablesHistoryPages()
    {
        LegacyTreatmentTables.StateSpanTables.Should().NotBeEmpty();

        var indexes = Model().FindEntityType(typeof(StateSpanEntity))!.GetIndexes();

        indexes.Should().ContainSingle(index =>
            index.GetDatabaseName() == "ix_state_spans_tenant_category_sys_updated_at"
            && index.Properties.Select(p => p.Name).SequenceEqual(new[]
            {
                nameof(StateSpanEntity.TenantId),
                nameof(StateSpanEntity.Category),
                nameof(StateSpanEntity.SysUpdatedAt),
                nameof(StateSpanEntity.Id),
            })
            && !index.IsUnique
            && (index.IsDescending == null || !index.IsDescending.Contains(true))
            && index.GetFilter() == null);
    }

    /// <summary>The tables the devicestatus anchor pages for v3 history.</summary>
    private static readonly Type[] DeviceStatusHistoryTables =
    [
        typeof(ApsSnapshotEntity),
        typeof(PumpSnapshotEntity),
        typeof(UploaderSnapshotEntity),
        typeof(DeviceStatusExtrasEntity),
    ];

    /// <summary>The glucose types <c>EntryReadService.GetModifiedSinceAsync</c> merges.</summary>
    private static readonly Type[] EntryHistoryTables =
        [typeof(SensorGlucoseEntity), typeof(MeterGlucoseEntity), typeof(CalibrationEntity)];

    /// <summary>The tables <c>ProfileProjectionService.GetProfilesModifiedSinceAsync</c> pages.</summary>
    private static readonly Type[] ProfileHistoryTables =
    [
        typeof(TherapySettingsEntity),
        typeof(BasalScheduleEntity),
        typeof(CarbRatioScheduleEntity),
        typeof(SensitivityScheduleEntity),
        typeof(TargetRangeScheduleEntity),
    ];

    /// <summary>
    /// Paged by no history endpoint on this index, but the treatments last-modified read takes the
    /// newest <c>sys_updated_at</c> of each.
    /// </summary>
    private static readonly Type[] LastModifiedReadTables = [typeof(BasalInjectionEntity), typeof(StateSpanEntity)];

    /// <summary>The tables <see cref="LegacyIdCaseBackfill"/> walks along <c>(tenant_id, sys_updated_at, id)</c>.</summary>
    private static IEnumerable<Type> BackfillWalkedTables()
    {
        using var ctx = Context();
        return LegacyIdCaseBackfill.Tables(ctx).Select(t => t.Entity).ToList();
    }

    private static bool IsHistoryIndex(IIndex index) =>
        index.GetDatabaseName() == $"ix_{index.DeclaringEntityType.GetTableName()}_tenant_history"
        && index.Properties.Select(p => p.Name).SequenceEqual([
            nameof(ITenantScoped.TenantId),
            nameof(ISystemTimestamped.SysUpdatedAt),
            nameof(IIdentified.Id)])
        && !index.IsUnique
        && !(index.IsDescending ?? []).Contains(true)
        && index.GetFilter() is null;

    /// <summary>
    /// Index sort order lives only on the design-time model. Building it opens no connection.
    /// </summary>
    private static IModel Model()
    {
        using var ctx = Context();
        return ctx.GetService<IDesignTimeModel>().Model;
    }

    private static NocturneDbContext Context() =>
        new(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql("Host=localhost;Database=nocturne;Username=test;Password=test")
            .Options);
}
