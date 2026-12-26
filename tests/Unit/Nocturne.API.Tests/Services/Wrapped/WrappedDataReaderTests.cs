using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedDataReaderTests
{
    private static readonly WrappedWindow Week = new(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 7));
    private static readonly DateTime From = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(7);
    private static readonly Guid Viewer = Guid.Parse("0190a7e1-0000-7000-8000-000000000002");

    public sealed class Harness
    {
        public Mock<ISensorGlucoseRepository> Glucose { get; } = new();
        public Mock<IBolusRepository> Boluses { get; } = new();
        public Mock<IBasalInjectionRepository> Injections { get; } = new();
        public Mock<IBasalSegmentService> Profile { get; } = new();
        public Mock<IDeviceEventRepository> DeviceEvents { get; } = new();
        public Mock<IStepCountService> Steps { get; } = new();
        public Mock<IHeartRateService> HeartRate { get; } = new();
        public Mock<ISleepSessionRepository> Sleep { get; } = new();
        public Mock<ICompressionLowRepository> CompressionLows { get; } = new();
        public Mock<ITimezoneTimelineService> Timeline { get; } = new();
        public Mock<ITenantMembershipRepository> Members { get; } = new();
        public Mock<ISourceOwnedDataReader> SourceData { get; } = new();
        public Mock<IStateSpanRepository> StateSpans { get; } = new();

        public Harness()
        {
            Injections.Setup(r => r.GetAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<BasalInjection>());
            Profile.Setup(p => p.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns((long from, long to, CancellationToken _) => AsAsync([new BasalSegment(from, to, 1.0, 1.0, "Default")]));
            Members.Setup(m => m.ListMembersAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([Member(Viewer, "Sam"), Member(Guid.NewGuid(), "Alex")]);
            StateSpans.Setup(s => s.GetByCategories(
                    It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>());
            SourceData.Setup(s => s.WriterBucketsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<WriterBucket>());
            SourceData.Setup(s => s.ApsSnapshotDevicesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<ApsDeviceLastSeen>());
        }

        public WrappedDataReader Reader(InsulinDeliveryReader? insulin = null)
        {
            insulin ??= new InsulinDeliveryReader(
                Boluses.Object, Mock.Of<ICarbIntakeRepository>(), Mock.Of<ITempBasalRepository>(), Injections.Object,
                StateSpans.Object, Mock.Of<IPumpSnapshotRepository>(), Profile.Object, Mock.Of<IStatisticsService>(), new CategoryReadContext(),
                new FakeTimeProvider(new DateTimeOffset(To.AddDays(1))));
            return new WrappedDataReader(
                Glucose.Object, insulin, DeviceEvents.Object, Steps.Object, HeartRate.Object, Sleep.Object,
                CompressionLows.Object, Timeline.Object, Members.Object, Mock.Of<ITenantAccessor>(), SourceData.Object,
                Mock.Of<INocturneDbContextFactory>(), NullLogger<WrappedDataReader>.Instance);
        }

        public Task<WrappedSources> ReadAsync(IReadOnlySet<string> scopes, bool hasAccount = true, TimeZoneInfo? zone = null) =>
            Reader().ReadAsync(
                new WrappedReadRequest(From, To, Week, zone ?? TimeZoneInfo.Utc, WrappedAccess.Of(scopes, hasAccount), Viewer), default);
    }

    private static async IAsyncEnumerable<BasalSegment> AsAsync(IEnumerable<BasalSegment> segments)
    {
        foreach (var segment in segments)
            yield return segment;
        await Task.CompletedTask;
    }

    private static TenantMemberRecord Member(Guid subject, string name) =>
        new(Guid.NewGuid(), Guid.NewGuid(), subject, name, name.ToLowerInvariant(), true, false, false, Nocturne.Core.Models.Authorization.SubjectKind.Local, null, false, true,
            [new TenantMemberRoleRecord(Guid.NewGuid(), "caregiver", "caregiver", [])], null, null, null, false, null, null, null,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), []);

    private static HashSet<string> Scopes(params string[] scopes) => [Scope.ReportsRead, .. scopes];

    [Fact]
    public async Task WithOnlyGlucoseNoOtherSourceIsRead()
    {
        var harness = new Harness();

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead));

        harness.Boluses.Invocations.Should().BeEmpty();
        harness.Injections.Invocations.Should().BeEmpty();
        harness.Profile.Invocations.Should().BeEmpty();
        harness.DeviceEvents.Invocations.Should().BeEmpty();
        harness.Steps.Invocations.Should().BeEmpty();
        harness.HeartRate.Invocations.Should().BeEmpty();
        harness.Sleep.Invocations.Should().BeEmpty();
        harness.Timeline.Invocations.Should().BeEmpty();
        harness.Members.Invocations.Should().BeEmpty();
        harness.SourceData.Invocations.Should().BeEmpty();
        harness.Glucose.Invocations.Should().NotBeEmpty();
        harness.CompressionLows.Invocations.Should().NotBeEmpty();
        sources.Insulin.Should().BeNull();
        sources.Steps.Should().BeNull();
        sources.Acknowledgements.Should().BeNull();
    }

    public static TheoryData<string, Func<Harness, Mock>> SourcesByScope => new()
    {
        { Scope.TreatmentsRead, h => h.Boluses },
        { Scope.DevicesRead, h => h.DeviceEvents },
        { Scope.DevicesRead, h => h.SourceData },
        { Scope.StepCountRead, h => h.Steps },
        { Scope.HeartRateRead, h => h.HeartRate },
        { Scope.SleepRead, h => h.Sleep },
        { Scope.TherapyRead, h => h.Timeline },
        { Scope.MembersInvite, h => h.Members },
    };

    [Theory]
    [MemberData(nameof(SourcesByScope))]
    public async Task EachSourceIsReadUnderItsOwnScope(string scope, Func<Harness, Mock> source)
    {
        var harness = new Harness();

        await harness.ReadAsync(Scopes(Scope.GlucoseRead, scope));

        source(harness).Invocations.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ADayTotalOfStepsIsKeptAndSaysItHasNoTime()
    {
        var harness = new Harness();
        var midnight = From.AddHours(-1);
        harness.Steps
            .Setup(s => s.GetStepCountsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new StepCount { Timestamp = midnight, Metric = 9_000 },
                new StepCount { Timestamp = midnight.AddDays(1), Metric = 40 },
                new StepCount { Timestamp = midnight.AddDays(1).AddHours(9), Metric = 700 },
                new StepCount { Timestamp = midnight.AddDays(2), Metric = 0 },
                new StepCount
                {
                    Timestamp = midnight.AddDays(3), Metric = 9_999,
                    Source = StepCount.PossibleRunningTotalFlag, Type = StepCount.XDripStepsTotalType,
                },
            ]);

        var sources = await harness.ReadAsync(
            Scopes(Scope.GlucoseRead, Scope.StepCountRead), zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));

        sources.Steps!.Select(s => (s.Steps, s.IsDayTotal)).Should().Equal((9_000, true), (40, false), (700, false));
    }

    [Fact]
    public async Task TheKitReadAsksForTheSensorAndSiteRenewalsOnly()
    {
        var harness = new Harness();
        IReadOnlyCollection<DeviceEventType>? asked = null;
        harness.DeviceEvents
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .Callback<DateTime?, DateTime?, string?, string?, int, int, bool, Guid?, IReadOnlyCollection<DeviceEventType>?, CancellationToken>(
                (_, _, _, _, _, _, _, _, types, _) => asked = types)
            .ReturnsAsync([]);

        await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.DevicesRead));

        asked.Should().BeEquivalentTo(
        [
            DeviceEventType.SensorStart, DeviceEventType.SensorChange,
            DeviceEventType.SiteChange, DeviceEventType.CannulaChange, DeviceEventType.PodChange, DeviceEventType.PodActivated,
        ]);
    }

    [Fact]
    public async Task AMemberWhoMayNotListMembersGetsNoCrew()
    {
        var harness = new Harness();

        var sources = await harness.ReadAsync(Scopes(
            Scope.GlucoseRead, Scope.TreatmentsRead, Scope.AlertsRead, Scope.DevicesRead, Scope.TherapyRead));

        harness.Members.Invocations.Should().BeEmpty();
        sources.Members.Should().BeEmpty();
        sources.Acknowledgements.Should().BeNull();
    }

    [Fact]
    public async Task ACallerWithoutAnAccountGetsNoCrewWhateverItsScopes()
    {
        var harness = new Harness();

        await harness.ReadAsync(new HashSet<string> { Scope.FullAccess }, hasAccount: false);

        harness.Members.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task TheViewerIsNeverInTheirOwnCrew()
    {
        var harness = new Harness();

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.MembersManage));

        sources.Members.Select(m => m.SubjectName).Should().Equal("Alex");
    }

    [Fact]
    public async Task LongActingInjectionsAreTheBasalSoTheScheduleIsNotAdded()
    {
        var harness = new Harness();
        harness.Injections.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 8)
                .Select(day => new BasalInjection { Timestamp = From.AddHours(-2).AddDays(day), Units = 20 }).ToList());

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().NotBeNull().And.BeEmpty();
        harness.Profile.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ADoseMissedForLongerThanAnInjectionLastsLeavesTheBasalUnknown()
    {
        var harness = new Harness();
        harness.Injections.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalInjection { Timestamp = From.AddHours(-2), Units = 20 }]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().BeNull();
    }

    [Fact]
    public async Task PensThenAPumpLeaveTheBasalUnknown()
    {
        var harness = new Harness();
        harness.Injections.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalInjection { Timestamp = From.AddHours(8), Units = 20 }]);
        harness.Boluses.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), BolusKind.Algorithm,
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus { Timestamp = From.AddDays(4), Insulin = 0.4, Automatic = true, Kind = BolusKind.Algorithm }]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().BeNull("neither the injections nor the pump's schedule covers the whole window");
    }

    [Fact]
    public async Task ABolusStillExtendingAtTheStartOfTheWindowIsRead()
    {
        var harness = new Harness();
        var stillRunning = new Bolus
        {
            Timestamp = From - Bolus.MaxExtendedDuration + TimeSpan.FromHours(1),
            Insulin = 6,
            Kind = BolusKind.Manual,
            BolusType = BolusType.Square,
            Duration = Bolus.MaxExtendedDuration.TotalMinutes,
        };
        harness.Boluses.Setup(r => r.GetAsync(
                It.Is<DateTime?>(from => from <= stillRunning.Timestamp), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), BolusKind.Manual,
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stillRunning]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead));

        sources.Insulin!.Insulin.ManualBoluses.Should().Equal(stillRunning);
    }

    [Fact]
    public async Task ALoopStartedDuringTheWindowLeavesTheBasalUnknown()
    {
        var harness = new Harness();
        harness.Boluses.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), BolusKind.Algorithm,
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus { Timestamp = From.AddDays(4), Insulin = 0.4, Automatic = true, Kind = BolusKind.Algorithm }]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().BeNull("no record tells the basal before the loop's first one");
    }

    [Fact]
    public async Task TheSourcesAreTheStreamsWithRecordsInTheWindowByKindOfRecord()
    {
        var harness = new Harness();
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new WriterBucket(SourceDataTypes.Glucose, null, null, "mums-iphone", 1_000, 200, To.AddDays(2), From),
                new WriterBucket(SourceDataTypes.Glucose, Guid.NewGuid(), null, "mums-iphone", 100, 0, To.AddDays(-1), From),
                new WriterBucket(SourceDataTypes.Boluses, null, null, "mums-iphone", 50, 0, To.AddDays(-1), From.AddDays(1)),
                new WriterBucket(SourceDataTypes.Glucose, null, null, "new-phone", 30, 30, To.AddDays(3), To.AddDays(1)),
            ]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.DevicesRead));

        sources.Sources.Should().BeEquivalentTo(
            [
                new WrappedOtherFacts.SourceSeen("Mums Iphone", "unknown", SourceDataTypes.Glucose, 900),
                new WrappedOtherFacts.SourceSeen("Mums Iphone", "unknown", SourceDataTypes.Boluses, 50),
            ],
            "the rows from the window's end on are not the window's, and a stream with none in it is left out");
    }

    [Fact]
    public async Task TheSourcesCountNoRecordDeduplicationMarkedACopy()
    {
        var harness = new Harness();
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriterBucket(SourceDataTypes.Glucose, null, "dexcom-connector", null, 2_000, 0, To, From)]);
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriterBucket(SourceDataTypes.Glucose, null, "dexcom-connector", null, 1_000, 0, To, From)]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.DevicesRead));

        sources.Sources.Should().ContainSingle().Which.Records.Should().Be(1_000);
    }

    [Fact]
    public async Task ADeviceWhoseReadingsARelayAlsoHoldsIsInTheLineupAsTheDeviceThatSentThem()
    {
        var harness = new Harness();
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new WriterBucket(SourceDataTypes.Glucose, null, DataSources.GlookoConnector, null, 10_000, 0, To, From),
                new WriterBucket(SourceDataTypes.Glucose, null, DataSources.DexcomConnector, null, 9_900, 0, To, From),
            ]);
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new WriterBucket(SourceDataTypes.Glucose, null, DataSources.GlookoConnector, null, 100, 0, To, From),
                new WriterBucket(SourceDataTypes.Glucose, null, DataSources.DexcomConnector, null, 9_900, 0, To, From),
            ]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.DevicesRead));

        WrappedOtherFacts.Lineup(sources.Sources, null)!.Devices.Select(d => d.Name).Should().Equal(
            ["Dexcom"], "the device's reading leads each group the relay also holds, however much earlier the relay's copy arrived");
    }

    [Fact]
    public async Task TheFirstReadingIsTheFirstOneTheCanonicalReadShows()
    {
        var harness = new Harness();
        var first = new DateTime(2023, 5, 6, 7, 8, 0, DateTimeKind.Utc);
        harness.Glucose.Setup(g => g.GetTrustedAsync(
                null, null, 1, 0, false, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync([new SensorGlucose { Timestamp = first, Mgdl = 100 }]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead));

        sources.FirstReadingUtc.Should().Be(first);
    }

    [Fact]
    public async Task AStreamARelayConnectorCopiedWithNoDeviceOfItsOwnIsARelay()
    {
        var harness = new Harness();
        WriterBucket Bucket(string dataSource, string? device = null) => new(SourceDataTypes.Glucose, null, dataSource, device, 100, 0, To, From);
        harness.SourceData.Setup(s => s.WriterBucketsAsync(From, To, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Bucket(DataSources.NocturneRemoteConnector),
                Bucket(DataSources.NightscoutConnector),
                Bucket(DataSources.TidepoolConnector),
                Bucket(DataSources.GlookoConnector),
                Bucket(DataSources.NocturneRemoteConnector, "xDrip-DexcomG6"),
                Bucket(DataSources.DexcomConnector),
                Bucket(DataSources.OuraConnector),
            ]);

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.DevicesRead));

        sources.Sources.Where(s => !s.Relay).Select(s => s.Name).Should().BeEquivalentTo(
            ["xDrip+", "Dexcom", "Oura"],
            "a relayed record that names its device still shows that device, and other connectors are the person's kit");
        sources.Sources.Should().HaveCount(7, "a relay's records are still the window's records of their kind");
    }

    [Fact]
    public async Task APumpWithoutTempsRunsItsSchedule()
    {
        var harness = new Harness();

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().NotBeNullOrEmpty();
        sources.ScheduledFill!.Sum(p => p.Rate!.Value * (p.EndMills!.Value - p.StartMills) / 3_600_000.0)
            .Should().BeApproximately(7 * 24, 0.001);
    }

    [Fact]
    public async Task WithoutTherapyTheBasalIsNotKnown()
    {
        var harness = new Harness();

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead));

        sources.Insulin.Should().NotBeNull();
        sources.ScheduledFill.Should().BeNull();
        harness.Profile.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task AScheduleWithAHoleLeavesTheBasalUnknown()
    {
        var harness = new Harness();
        harness.Profile.Setup(p => p.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(AsAsync([new BasalSegment(From.AddDays(2).ToMills(), To.ToMills(), 1.0, 1.0, "Default")]));

        var sources = await harness.ReadAsync(Scopes(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        sources.ScheduledFill.Should().BeNull();
    }
}
