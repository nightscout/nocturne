using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

/// <summary>
/// The sensor starts inference wrote are hidden from every device event read, a public share's
/// included, while the tenant has sensor change detection off, and shown again when it is on; only the
/// inference's own reads and the duplicate groups lift it.
/// </summary>
[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public class InferredSensorSessionVisibilityTests
{
    private readonly V4GoldenFixture _fx;

    public InferredSensorSessionVisibilityTests(V4GoldenFixture fx) => _fx = fx;

    private static readonly DateTime T0 = new(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>What the settings write does for the data quality section: marks or shows the tenant's inferred starts.</summary>
    private Task SetDetectionAsync(Guid tenant, bool? enabled) =>
        _fx.QueryAsync(tenant, ctx => ctx.SetInferredSensorSessionsHiddenAsync(enabled == false));

    private static async Task<(DeviceEvent Inferred, DeviceEvent Recorded)> StartsAsync(IDeviceEventRepository repo)
    {
        var inferred = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0,
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.SensorSessionInference,
            SyncIdentifier = "inferred",
        }, WriteOrigin.Live, CancellationToken.None);
        var recorded = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0.AddHours(5),
            EventType = DeviceEventType.SensorChange,
            DataSource = DataSources.XDrip,
            LegacyId = "recorded",
        }, WriteOrigin.Live, CancellationToken.None);
        return (inferred, recorded);
    }

    private static async Task<List<Guid>> ReadAsync(IDeviceEventRepository repo) =>
        (await repo.GetAsync(T0.AddDays(-1), T0.AddDays(1), null, null, ct: CancellationToken.None)).Select(e => e.Id).ToList();

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task TheInferredStart_IsShownUnlessDetectionIsOff(bool? enabled, bool shown)
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, recorded) = await StartsAsync(repo);
        await SetDetectionAsync(tenant, enabled);

        var read = await ReadAsync(repo);

        read.Should().Contain(recorded.Id);
        read.Contains(inferred.Id).Should().Be(shown);
    }

    [Fact]
    public async Task APublicShare_SeesNoInferredStartWhileDetectionIsOff_AndSeesItAgainWhenItIsOn()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, recorded) = await StartsAsync(repo);
        var read = scope.ServiceProvider.GetRequiredService<ICategoryReadContext>();
        read.MarkShare();
        read.SetVisibleCategories(Scope.DevicesRead);
        read.SetFullHistory(true);

        (await ReadAsync(repo)).Should().Contain([inferred.Id, recorded.Id]);

        await SetDetectionAsync(tenant, false);
        (await ReadAsync(repo)).Should().Equal(recorded.Id);

        await SetDetectionAsync(tenant, true);
        (await ReadAsync(repo)).Should().Contain([inferred.Id, recorded.Id]);
    }

    [Fact]
    public async Task APersonsDeleteWhileDetectionIsOff_LeavesTheHiddenInferredCopyTheSurvivorAndItShowsWhenOn()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var inferred = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0,
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.SensorSessionInference,
            SyncIdentifier = "inferred",
        }, WriteOrigin.Live, CancellationToken.None);
        var persons = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0.AddSeconds(10),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.ManualEntry,
            LegacyId = "persons",
        }, WriteOrigin.Live, CancellationToken.None);
        (await ReadAsync(repo)).Should().Equal(persons.Id);
        await SetDetectionAsync(tenant, false);

        scope.ServiceProvider.GetRequiredService<TestAuditActor>().AttributeToUser(Guid.NewGuid());
        await repo.DeleteAsync(persons.Id, WriteOrigin.Live, CancellationToken.None);
        (await ReadAsync(repo)).Should().BeEmpty("the surviving copy is the hidden inference");

        await SetDetectionAsync(tenant, true);
        (await ReadAsync(repo)).Should().Equal(inferred.Id);
    }

    /// <summary>
    /// One change as inference, the person and an uploader each recorded it: one duplicate group, the
    /// person's entry its primary.
    /// </summary>
    private static async Task<(DeviceEvent Inferred, DeviceEvent Persons)> RecordedThreeWaysAsync(IDeviceEventRepository repo)
    {
        var inferred = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0,
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.SensorSessionInference,
            SyncIdentifier = "inferred",
        }, WriteOrigin.Live, CancellationToken.None);
        var persons = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0.AddSeconds(10),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.ManualEntry,
            LegacyId = "persons",
        }, WriteOrigin.Live, CancellationToken.None);
        await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0.AddSeconds(20),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.XDrip,
            LegacyId = "uploaders",
        }, WriteOrigin.Live, CancellationToken.None);
        return (inferred, persons);
    }

    private Task<DateTime?> DeletedAtAsync(Guid tenant, Guid id) =>
        _fx.QueryAsync(tenant, ctx => ctx.DeviceEvents
            .IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey, NocturneDbContext.SoftDeleteFilterKey])
            .Where(e => e.Id == id).Select(e => e.DeletedAt).SingleAsync());

    [Fact]
    public async Task APersonsDeleteWhileDetectionIsOff_TakesTheHiddenInferredCopyWithTheUploadersCopy()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, persons) = await RecordedThreeWaysAsync(repo);
        (await ReadAsync(repo)).Should().Equal(persons.Id);
        await SetDetectionAsync(tenant, false);

        scope.ServiceProvider.GetRequiredService<TestAuditActor>().AttributeToUser(Guid.NewGuid());
        await repo.DeleteAsync(persons.Id, WriteOrigin.Live, CancellationToken.None);
        (await ReadAsync(repo)).Should().BeEmpty();
        (await DeletedAtAsync(tenant, inferred.Id))
            .Should().NotBeNull("another source recorded the change, so the delete took every copy");

        await SetDetectionAsync(tenant, true);
        (await ReadAsync(repo)).Should().BeEmpty();
    }

    [Fact]
    public async Task RestoringThePersonsDeleteWhileDetectionIsOff_BringsTheHiddenInferredCopyBackToo()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, persons) = await RecordedThreeWaysAsync(repo);
        await SetDetectionAsync(tenant, false);
        scope.ServiceProvider.GetRequiredService<TestAuditActor>().AttributeToUser(Guid.NewGuid());
        await repo.DeleteAsync(persons.Id, WriteOrigin.Live, CancellationToken.None);

        await repo.RestoreAsync(persons.Id, WriteOrigin.Live, CancellationToken.None);

        (await DeletedAtAsync(tenant, inferred.Id)).Should().BeNull("the restore undoes the whole delete");
        await SetDetectionAsync(tenant, true);
        (await ReadAsync(repo)).Should().Equal(persons.Id);
    }

    [Fact]
    public async Task TheCleanupsRepair_MarksOnlyTheInferredStartsAndIsANoOpOnARerun()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, recorded) = await StartsAsync(repo);

        (await repo.SetInferredSessionStartsHiddenAsync(true, CancellationToken.None)).Should().Be(1);
        (await repo.SetInferredSessionStartsHiddenAsync(true, CancellationToken.None)).Should().Be(0);
        (await ReadAsync(repo)).Should().Equal(recorded.Id);

        (await repo.SetInferredSessionStartsHiddenAsync(false, CancellationToken.None)).Should().Be(1);
        (await ReadAsync(repo)).Should().Contain([inferred.Id, recorded.Id]);
    }

    [Fact]
    public async Task TurningDetectionBackOn_ShowsTheSameStartAgain()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, _) = await StartsAsync(repo);

        await SetDetectionAsync(tenant, false);
        (await ReadAsync(repo)).Should().NotContain(inferred.Id);
        await SetDetectionAsync(tenant, true);

        (await ReadAsync(repo)).Should().Contain(inferred.Id);
    }

    [Fact]
    public async Task EveryReaderOfTheRepository_NoLongerSeesTheHiddenStart()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, recorded) = await StartsAsync(repo);
        await SetDetectionAsync(tenant, false);
        DeviceEventType[] types = [DeviceEventType.SensorStart, DeviceEventType.SensorChange];

        (await repo.GetAllCopiesAsync(T0.AddDays(-1), T0.AddDays(1), types, CancellationToken.None))
            .Select(e => e.Id).Should().Equal(recorded.Id);
        (await repo.GetOfTypesAsync(T0.AddDays(-1), T0.AddDays(1), types, 10, CancellationToken.None))
            .Select(e => e.Id).Should().Equal(recorded.Id);
        (await repo.GetLatestByEventTypesAsync([DeviceEventType.SensorStart], null, CancellationToken.None)).Should().BeNull();
        (await repo.CountAsync(T0.AddDays(-1), T0.AddDays(1), null, null, null, types, CancellationToken.None)).Should().Be(1);
        (await repo.CountByEventTypesSinceAsync([DeviceEventType.SensorStart], T0.AddDays(-1), CancellationToken.None)).Should().Be(0);
        inferred.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task TheInferencesOwnRead_StillSeesTheHiddenStartsInRangeOnly()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        var (inferred, _) = await StartsAsync(repo);
        var later = await repo.CreateAsync(new DeviceEvent
        {
            Timestamp = T0.AddDays(3),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.SensorSessionInference,
            SyncIdentifier = "later",
        }, WriteOrigin.Live, CancellationToken.None);
        await SetDetectionAsync(tenant, false);

        var inRange = await repo.GetInferredSessionStartsAsync(T0, T0.AddDays(1), CancellationToken.None);
        var all = await repo.GetInferredSessionStartsAsync(T0.AddMinutes(-1), T0.AddDays(4), CancellationToken.None);

        inRange.Select(e => e.Id).Should().Equal([inferred.Id]);
        all.Select(e => e.Id).Should().Equal(inferred.Id, later.Id);
    }

    [Fact]
    public async Task Withdrawing_ReachesAStartDetectionHides()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
        await StartsAsync(repo);
        await SetDetectionAsync(tenant, false);

        var withdrawn = await repo.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, "inferred", WriteOrigin.Live, CancellationToken.None);

        withdrawn.Should().Be(1);
        await SetDetectionAsync(tenant, true);
        (await repo.GetInferredSessionStartsAsync(T0.AddDays(-1), T0.AddDays(1), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task WarmingUpTimes_AreTheLiveWarmingUpReportsInRange()
    {
        var tenant = Guid.NewGuid();
        using var scope = await _fx.BeginTenantScopeAsync(tenant);
        var reports = new SensorStateReportRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), Mock.Of<IAuditContext>(),
            NullLogger<SensorStateReportRepository>.Instance);
        SensorStateReport Report(DateTime at, SensorState? state) => new()
        {
            CorrelationId = Guid.NewGuid(),
            Timestamp = at,
            State = state,
            DataSource = "xdrip",
            ReportedField = SensorStateReport.XDripJsField,
            ReportedValue = "2",
        };
        await reports.BulkCreateAsync(
            [
                Report(T0.AddHours(2), SensorState.WarmingUp),
                Report(T0, SensorState.WarmingUp),
                Report(T0.AddHours(1), SensorState.Ok),
                Report(T0.AddHours(1.5), null),
                Report(T0.AddHours(3), SensorState.WarmingUp),
                Report(T0.AddHours(-1), SensorState.WarmingUp),
            ],
            WriteOrigin.Live);

        var found = await reports.GetWarmingUpReportsAsync(T0, T0.AddHours(3), CancellationToken.None);

        found.Select(r => r.Timestamp).Should().Equal(T0, T0.AddHours(2));
        found.Should().OnlyContain(r => r.DataSource == "xdrip");
    }
}
