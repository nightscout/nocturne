using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles;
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
        ProfileName = Profile,
        Timestamp = T0.AddDays(-1),
        Units = "mg/dl",
        Dia = ProfileDia,
        CarbsHr = 30,
        Timezone = "UTC",
    };
    private TherapySettings? _other;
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
        therapy.Setup(r => r.GetByProfileNameAsync(Profile, It.IsAny<CancellationToken>())).ReturnsAsync(() => _storeIndex.Count == 0 ? [] : [_settings]);
        therapy.Setup(r => r.GetByProfileNameAsync("Other", It.IsAny<CancellationToken>())).ReturnsAsync(() => _other is null ? [] : [_other]);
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
            _repository, ProfileActivationTestDeps.Writer(_repository, TempBasalTestDeps.NoReresolution()), resolver, active,
            therapy.Object, basal.Object, carbRatio.Object, sensitivity.Object, targets.Object,
            Mock.Of<IProfileOrigins>(), new TestAuditActor { SubjectName = "Rhys" }, _time);
        _point = new TherapySettingsResolver(
            therapy.Object, _insulins.Object, Mock.Of<IPatientRecordRepository>(), active, versions, _time,
            NullLogger<TherapySettingsResolver>.Instance);
        _timeline = new TherapyTimelineResolver(
            _point, active, therapy.Object, Mock.Of<IPatientRecordRepository>(), sensitivity.Object, carbRatio.Object, versions,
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

    /// <summary>
    /// A document that drops the profile leaves the switch on its own schedules. The action time then is
    /// still the primary insulin's, else the one the switch copied, and never another profile's.
    /// </summary>
    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, 2.0, true)]
    [InlineData(false, null, false)]
    [InlineData(false, 2.0, false)]
    [InlineData(false, 2.0, true)]
    public async Task ASwitchWhoseProfileLeftTheStoreReadsNoOtherProfilesActionTime(
        bool primary, double? otherDia, bool otherManaged)
    {
        if (!primary)
            PrimaryInsulin(null);
        if (otherDia is { } dia)
            _other = new TherapySettings { ProfileName = "Other", Timestamp = T0.AddDays(-1), Dia = dia, IsExternallyManaged = otherManaged };
        await SwitchAsync();

        _storeIndex = [new ProfileStoreRow("newer", true, "Other", T0.AddMinutes(1), true)];

        await ExpectAsync(
            primary ? InsulinActionTimeSource.PrimaryInsulin : InsulinActionTimeSource.Profile, primary ? PrimaryDia : ProfileDia);
    }

    [Fact]
    public async Task ASwitchWithNoProfileLeftInTheStoreKeepsTheActionTimeItCopied()
    {
        PrimaryInsulin(null);
        await SwitchAsync();

        _storeIndex = [];

        await ExpectAsync(InsulinActionTimeSource.Profile, ProfileDia);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASwitchToAProfileWithNoActionTimeThatLeftTheStoreReadsNoOtherProfiles(bool primary)
    {
        if (!primary)
            PrimaryInsulin(null);
        _settings.Dia = 0;
        _other = new TherapySettings { ProfileName = "Other", Timestamp = T0.AddDays(-1), Dia = 2, IsExternallyManaged = primary };
        await SwitchAsync();

        _storeIndex = [new ProfileStoreRow("newer", true, "Other", T0.AddMinutes(1), true)];

        await ExpectAsync(
            primary ? InsulinActionTimeSource.PrimaryInsulin : InsulinActionTimeSource.Unset, primary ? PrimaryDia : null);
    }

    [Fact]
    public async Task ATimelineAcrossTheProfileLeavingTheStoreReadsEachSideAsTheLookupDoes()
    {
        PrimaryInsulin(null);
        await SwitchAsync();
        _settings.Dia = 4;
        var dropped = T0.AddHours(2);
        _storeIndex =
        [
            new ProfileStoreRow("document", true, Profile, T0.AddDays(-1), false),
            new ProfileStoreRow("newer", true, "Other", dropped, true),
        ];

        var timeline = await _timeline.BuildAsync(T0.AddHours(1).ToMills(), Now.ToMills());

        foreach (var (at, expected) in new[] { (dropped.AddMinutes(-1), 4.0), (dropped, ProfileDia), (dropped.AddHours(1), ProfileDia) })
        {
            timeline.SnapshotAt(at.ToMills()).Dia.Should().Be(expected);
            (await _point.GetDIAAsync(at.ToMills())).Should().Be(expected);
        }
    }

    [Fact]
    public async Task WithNoPrimaryInsulinASwitchReadsTheProfilesActionTimeAsItStandsNow()
    {
        PrimaryInsulin(null);
        await SwitchAsync();
        _settings.Dia = 4;

        await ExpectAsync(InsulinActionTimeSource.Profile, 4);
    }

    [Fact]
    public async Task ASwitchToAProfileAnAidManagesReadsThatProfilesActionTimeAsItStandsNow()
    {
        _settings.IsExternallyManaged = true;
        await SwitchAsync();
        _settings.Dia = 4;

        await ExpectAsync(InsulinActionTimeSource.ExternalProfile, 4);
    }

    /// <summary>An AAPS effective switch, its Profile Switch, and a switch a person entered in an upload.</summary>
    [Theory]
    [InlineData(ProfileActivationOrigin.Uploader, ProfileActivationPhase.Effective, true)]
    [InlineData(ProfileActivationOrigin.Uploader, ProfileActivationPhase.Requested, false)]
    [InlineData(ProfileActivationOrigin.User, ProfileActivationPhase.Requested, false)]
    public async Task AnUploadedSwitchBringsItsOwnActionTime(
        ProfileActivationOrigin origin, ProfileActivationPhase phase, bool customized)
    {
        _storeIndex = [new ProfileStoreRow("document", true, "Other", T0.AddDays(-1), true)];
        var activation = new ProfileActivation
        {
            StartTimestamp = T0,
            BaseProfileName = Profile,
            Origin = origin,
            Phase = phase,
            EnteredBy = origin == ProfileActivationOrigin.User ? "careportal" : "openaps://AndroidAPS",
            LegacyId = "65f000000000000000000001",
            Snapshot = new ProfileActivationSnapshot
            {
                Basal = AllDay(0.8),
                CarbRatio = AllDay(10),
                Sensitivity = AllDay(50),
                Targets = Targets(),
                Dia = 7,
            },
            SnapshotIsCustomized = customized,
        };
        await _repository.CreateAsync(activation, WriteOrigin.Live);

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

    private async Task ExpectAsync(InsulinActionTimeSource source, double? hours)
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

    /// <summary>The host clears the cached activations on a write; the repository here is built without that.</summary>
    private void ClearCache() => _memory.Clear();

    private void PrimaryInsulin(PatientInsulin? insulin) =>
        _insulins.Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(insulin);

    private static List<ScheduleEntry> AllDay(double value) => [new() { Time = "00:00", TimeAsSeconds = 0, Value = value }];

    private static List<TargetRangeEntry> Targets() => [new() { Time = "00:00", TimeAsSeconds = 0, Low = 90, High = 110 }];
}
