using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// The insulin action time while a profile switch runs, read at one time and from the therapy timeline:
/// a switch recorded in Nocturne leaves the one in force alone, and one an AID uploaded brings its own.
/// </summary>
public sealed class SwitchedInsulinActionTimeTests : IDisposable
{
    private const double ProfileDia = 3;
    private const double PrimaryDia = 5;
    private const double Units = 5;
    private const string Profile = "Rhys";
    private static readonly Guid TenantId = TestTenantCache.DefaultTenantId;
    private static readonly DateTime T0 = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddHours(4);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly IProfileActivationRepository _repository;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly FakeTimeProvider _time = new(T0);
    private readonly NativeProfileSwitches _native;
    private readonly TherapySettingsResolver _point;
    private readonly TherapyTimelineResolver _timeline;

    private readonly Mock<IPatientInsulinRepository> _insulins = new();
    private readonly TherapySettings _settings = new()
    {
        ProfileName = Profile, Timestamp = T0.AddDays(-1), Units = "mg/dl", Dia = ProfileDia, CarbsHr = 30, Timezone = "UTC",
    };
    private IReadOnlyList<ProfileStoreRow> _storeIndex =
        [new ProfileStoreRow("document", true, Profile, T0.AddDays(-1), true)];

    public SwitchedInsulinActionTimeTests()
    {
        _context = _db.CreateContext(TenantId);
        _repository = ProfileActivationTestDeps.Repository(_context);
        var cache = TestTenantCache.Create(_memory);
        var versions = new ProfileVersionCache(cache);

        var therapy = new Mock<ITherapySettingsRepository>();
        therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _storeIndex);
        therapy.Setup(r => r.GetActiveAtAsync(Profile, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(_settings);
        therapy.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        therapy.Setup(r => r.GetByProfileNameAsync(Profile, It.IsAny<CancellationToken>())).ReturnsAsync([_settings]);
        var basal = new Mock<IBasalScheduleRepository>();
        basal.Setup(r => r.GetActiveAtAsync(Profile, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasalSchedule { ProfileName = Profile, Entries = AllDay(0.8) });
        var carbRatio = new Mock<ICarbRatioScheduleRepository>();
        carbRatio.Setup(r => r.GetActiveAtAsync(Profile, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbRatioSchedule { ProfileName = Profile, Entries = AllDay(10) });
        var sensitivity = new Mock<ISensitivityScheduleRepository>();
        sensitivity.Setup(r => r.GetActiveAtAsync(Profile, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensitivitySchedule { ProfileName = Profile, Entries = AllDay(50) });
        var targets = new Mock<ITargetRangeScheduleRepository>();
        targets.Setup(r => r.GetActiveAtAsync(Profile, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeSchedule { ProfileName = Profile, Entries = Targets() });

        var stores = new ProfileStoreTimelineSource(therapy.Object);
        var resolver = new ProfileActivationResolver(_repository, stores, cache);
        var active = new ActiveProfileResolver(resolver, _repository, stores);
        _native = new NativeProfileSwitches(
            _repository, new ProfileActivationWriter(_repository, TempBasalTestDeps.NoReresolution()), resolver, active,
            therapy.Object, basal.Object, carbRatio.Object, sensitivity.Object, targets.Object,
            new TestAuditActor { SubjectName = "Rhys" }, _time);
        _point = new TherapySettingsResolver(
            therapy.Object, _insulins.Object, Mock.Of<IPatientRecordRepository>(), active, versions, _time,
            NullLogger<TherapySettingsResolver>.Instance);
        _timeline = new TherapyTimelineResolver(
            _point, active, therapy.Object, sensitivity.Object, carbRatio.Object, versions,
            NullLogger<TherapyTimelineResolver>.Instance);

        PrimaryInsulin(new PatientInsulin { Name = "Rapid", Dia = PrimaryDia, Role = InsulinRole.Bolus, IsPrimary = true });
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        _memory.Dispose();
    }

    [Fact]
    public async Task ASwitchToTheSameProfileKeepsThePrimaryInsulinsActionTime()
    {
        await ExpectAsync(InsulinActionTimeSource.PrimaryInsulin, PrimaryDia);

        await SwitchAsync();

        await ExpectAsync(InsulinActionTimeSource.PrimaryInsulin, PrimaryDia);
    }

    /// <summary>A switch recorded before the capture left the action time out holds the profile's.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoredSwitchThatHoldsTheProfilesActionTimeKeepsThePrimaryInsulins(bool profileInStore)
    {
        if (!profileInStore)
            _storeIndex = [new ProfileStoreRow("document", true, "Other", T0.AddDays(-1), true)];
        await StoreAsync(new ProfileActivation
        {
            Origin = ProfileActivationOrigin.User,
            DataSource = DataSources.ManualEntry,
            Snapshot = Snapshot(everyKind: profileInStore),
        });

        await ExpectAsync(InsulinActionTimeSource.PrimaryInsulin, PrimaryDia);
    }

    [Fact]
    public async Task WithNoPrimaryInsulinASwitchReadsTheProfilesActionTimeAsItStandsNow()
    {
        PrimaryInsulin(null);
        await SwitchAsync();
        await ExpectAsync(InsulinActionTimeSource.Profile, ProfileDia);

        _settings.Dia = 4;

        await ExpectAsync(InsulinActionTimeSource.Profile, 4);
    }

    [Fact]
    public async Task ASwitchToAProfileAnAidManagesKeepsThatProfilesActionTime()
    {
        _settings.IsExternallyManaged = true;

        await SwitchAsync();

        await ExpectAsync(InsulinActionTimeSource.ExternalProfile, ProfileDia);
    }

    [Fact]
    public async Task ASwitchAnAidUploadedBringsItsOwnActionTime()
    {
        var snapshot = Snapshot(everyKind: true);
        snapshot.Dia = 7;
        await StoreAsync(new ProfileActivation
        {
            Origin = ProfileActivationOrigin.Uploader,
            Phase = ProfileActivationPhase.Effective,
            EnteredBy = "openaps://AndroidAPS",
            LegacyId = "65f000000000000000000001",
            Snapshot = snapshot,
            SnapshotIsCustomized = true,
        });

        await ExpectAsync(InsulinActionTimeSource.ExternalProfile, 7);
    }

    /// <summary>5 U given two and three hours ago, whose record names no insulin.</summary>
    [Theory]
    [InlineData(2, 2.947)]
    [InlineData(3, 1.276)]
    public async Task ASwitchLeavesInsulinOnBoardAsItWas(int hoursAgo, double expected)
    {
        var before = await IobAsync(hoursAgo);
        await SwitchAsync();

        before.Point.Should().BeApproximately(expected, 0.001);
        (await IobAsync(hoursAgo)).Should().Be(before);
    }

    private async Task<(double? Point, double? Timeline)> IobAsync(int hoursAgo)
    {
        var iob = new IobCalculator(
            _point, Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(), Mock.Of<IApsSnapshotRepository>(),
            Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IStateSpanRepository>());
        List<Bolus> boluses = [new() { Timestamp = Now.AddHours(-hoursAgo), Insulin = Units }];
        var snapshot = (await _timeline.BuildAsync(T0.AddHours(1).ToMills(), Now.ToMills() + 1)).SnapshotAt(Now.ToMills());
        return (iob.FromBoluses(boluses, Now.ToMills()).Iob, iob.FromBoluses(boluses, snapshot, Now.ToMills(), Now.ToMills()).Iob);
    }

    private async Task ExpectAsync(InsulinActionTimeSource source, double hours)
    {
        var actionTime = await _point.GetActionTimeAsync(Now.ToMills());
        (actionTime.Source, actionTime.Hours).Should().Be((source, hours));
        var timeline = await _timeline.BuildAsync(T0.AddHours(1).ToMills(), Now.ToMills());
        timeline.Segments.Select(s => s.Snapshot.Dia).Distinct().Should().Equal(hours);
        (await _timeline.GetSnapshotAtAsync(Now.ToMills())).Dia.Should().Be(hours);
    }

    private async Task SwitchAsync()
    {
        (await _native.CreateAsync(new CreateProfileActivationRequest { BaseProfileName = Profile, Percentage = 100 }, default))
            .Outcome.Should().Be(NativeProfileSwitchOutcome.Written);
        ClearCache();
    }

    private async Task StoreAsync(ProfileActivation activation)
    {
        activation.StartTimestamp = T0;
        activation.BaseProfileName = Profile;
        await _repository.CreateAsync(activation, WriteOrigin.Live);
        ClearCache();
    }

    /// <summary>The host clears the cached activations on a write; the repository here is built without that.</summary>
    private void ClearCache() => _memory.Clear();

    private void PrimaryInsulin(PatientInsulin? insulin) =>
        _insulins.Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(insulin);

    private static ProfileActivationSnapshot Snapshot(bool everyKind) => new()
    {
        Basal = AllDay(0.8),
        CarbRatio = AllDay(10),
        Sensitivity = AllDay(50),
        Targets = everyKind ? Targets() : null,
        Dia = ProfileDia,
    };

    private static List<ScheduleEntry> AllDay(double value) => [new() { Time = "00:00", TimeAsSeconds = 0, Value = value }];

    private static List<TargetRangeEntry> Targets() => [new() { Time = "00:00", TimeAsSeconds = 0, Low = 90, High = 110 }];
}
