using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A connector's recent route leaves out a treatment it has not stored that stores nothing, and reports it as a
/// decomposed batch does, on the first sync that reads it only: the record stays in the window for many syncs.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerRecentSkipTests : IDisposable
{
    private static readonly Guid TenantId = SettableTenantAccessor.DefaultTenantId;
    private const string Connector = "nightscout-connector";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly SkippedTreatmentMemo _memo = new();
    private readonly ListLogger<TreatmentDecomposer> _log = TreatmentDecomposerDoubles.Logger();

    public TreatmentDecomposerRecentSkipTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
    }

    public void Dispose()
    {
        _memo.Dispose();
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A decomposer of its own, as each sync opens one, sharing the process's memo.</summary>
    private TreatmentDecomposer Sync() => TreatmentDecomposerDoubles.Build(
        _context.AsFactory(),
        bolus: EmptyLegacyKeyed.Of<IBolusRepository, Nocturne.Core.Models.V4.Bolus>(),
        tempBasal: EmptyLegacyKeyed.Of<ITempBasalRepository, Nocturne.Core.Models.V4.TempBasal>(),
        carbIntake: EmptyLegacyKeyed.Of<ICarbIntakeRepository, Nocturne.Core.Models.V4.CarbIntake>(),
        bgCheck: EmptyLegacyKeyed.Of<IBGCheckRepository, Nocturne.Core.Models.V4.BGCheck>(),
        note: EmptyLegacyKeyed.Of<INoteRepository, Nocturne.Core.Models.V4.Note>(),
        deviceEvent: EmptyLegacyKeyed.Of<IDeviceEventRepository, Nocturne.Core.Models.V4.DeviceEvent>(),
        bolusCalculation: EmptyLegacyKeyed.Of<IBolusCalculationRepository, Nocturne.Core.Models.V4.BolusCalculation>(),
        audit: new AuditContext { IsSystem = true },
        logger: _log,
        skipped: _memo);

    private static Treatment Upstream(string id, string? eventType, double? insulin = null) => new()
    {
        Id = id,
        EventType = eventType,
        Insulin = insulin,
        Created_at = "2026-03-01T12:00:00.000Z",
        DataSource = Connector,
    };

    private List<IReadOnlyDictionary<string, object?>> Logged(LogLevel level) =>
        [.. _log.Entries.Zip(_log.Properties).Where(e => e.First.Level == level).Select(e => e.Second)];

    [Theory]
    [InlineData("Mystery Event", "Mystery Event")]
    [InlineData(null, "(none)")]
    public async Task An_unsupported_type_is_warned_of_on_the_first_sync_only(string? eventType, string named)
    {
        var first = await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", eventType)]);

        first.Decompose.Should().BeEmpty();
        var warning = _log.WarningEvents.Should().ContainSingle().Subject.Properties;
        warning["EventTypes"].Should().Be(named);
        warning["Count"].Should().Be(1);
        Logged(LogLevel.Information).Should().BeEmpty("an unsupported type is not an empty dose");

        _log.Entries.Clear();
        _log.Properties.Clear();
        await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", eventType)]);

        _log.Entries.Should().BeEmpty("the record was reported on the sync that first read it");
    }

    [Fact]
    public async Task An_empty_dose_is_logged_on_the_first_sync_only()
    {
        using (NightscoutPull.Begin())
            (await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", "Correction Bolus")])).Decompose
                .Should().BeEmpty();

        Logged(LogLevel.Information).Should().ContainSingle().Which["Count"].Should().Be(1);
        _log.WarningEvents.Should().BeEmpty("an empty dose is not an unsupported type");

        _log.Entries.Clear();
        _log.Properties.Clear();
        using (NightscoutPull.Begin())
            await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", "Correction Bolus")]);

        _log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_record_skipped_on_a_sync_is_counted_once_in_its_report()
    {
        await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", "Mystery Event")]);
        _log.Entries.Clear();
        _log.Properties.Clear();

        await Sync().SelectForRepublishAsync(
            Connector, [Upstream("t-1", "Mystery Event"), Upstream("t-2", "Mystery Event"), Upstream("t-3", "Other Event")]);

        var warning = _log.WarningEvents.Should().ContainSingle().Subject.Properties;
        warning["Count"].Should().Be(2, "t-1 was reported on the sync before");
        warning["EventTypes"].Should().Be("Mystery Event, Other Event");
    }

    [Fact]
    public async Task A_record_the_crawl_reported_is_not_reported_again_by_the_recent_route()
    {
        using var pull = NightscoutPull.Begin();
        await Sync().DecomposeBatchAsync([Upstream("t-1", "Mystery Event")], WriteOrigin.Live);
        _log.WarningEvents.Should().ContainSingle();
        _log.Entries.Clear();
        _log.Properties.Clear();

        await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", "Mystery Event")]);

        _log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_treatment_that_stores_something_is_selected_and_not_reported()
    {
        var selected = await Sync().SelectForRepublishAsync(Connector, [Upstream("t-1", "Correction Bolus", insulin: 1)]);

        selected.Decompose.Should().ContainSingle();
        _log.WarningEvents.Should().BeEmpty();
    }
}

[Trait("Category", "Unit")]
public class SkippedTreatmentMemoTests
{
    [Fact]
    public void A_record_is_first_once_per_tenant()
    {
        using var memo = new SkippedTreatmentMemo();
        var tenant = Guid.CreateVersion7();

        memo.IsFirst(tenant, "t-1").Should().BeTrue();
        memo.IsFirst(tenant, "t-1").Should().BeFalse();
        memo.IsFirst(tenant, "t-2").Should().BeTrue("another record is reported apart");
        memo.IsFirst(Guid.CreateVersion7(), "t-1").Should().BeTrue("another tenant's record of the same id is its own");
    }

    [Fact]
    public void A_record_a_full_memo_cannot_take_is_reported_again()
    {
        using var memo = new SkippedTreatmentMemo();
        var tenant = Guid.CreateVersion7();
        for (var i = 0; i < SkippedTreatmentMemo.Capacity; i++)
            memo.IsFirst(tenant, $"t-{i}").Should().BeTrue();

        memo.IsFirst(tenant, "over").Should().BeTrue();
        memo.IsFirst(tenant, "over").Should().BeTrue("the full memo refused it");
    }
}
