using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     Pins what the route table cannot say of itself: the one publisher member each record type
///     reaches, and that the publish runs under the origin family the table names for it. The
///     members are written out here, apart from the table; the families are read from it.
/// </summary>
public class ConnectorPublishRoutesTests
{
    private sealed class TestConfig : BaseConnectorConfiguration;

    private sealed class UnroutedRecord;

    private sealed class TestConnectorService(IConnectorPublisher? publisher)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<TestConnectorService>.Instance,
            new RecordingRetryDelayStrategy(),
            TimeProvider.System,
            publisher)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> ByRoute<T>(IEnumerable<T> records, TestConfig? config = null) where T : class
            => PublishByRouteAsync(records, config ?? new TestConfig(), CancellationToken.None);

        public Task<int?> Recent<T>(IEnumerable<T> records) where T : class
            => PublishRecentByRouteAsync(records, new TestConfig(), CancellationToken.None);

        public Task<TResult?> ForResult<T, TResult>(IEnumerable<T> records)
            where T : class where TResult : class
            => PublishByRouteForResultAsync<T, TResult>(records, new TestConfig(), CancellationToken.None);

        public Task<bool> Counted<T>(
            SyncResult result, HashSet<SyncDataType> active, List<T> records, SyncDataType? dataType = null,
            WriteOrigin? origin = null)
            where T : class
            => PublishRecordTypeAsync(result, active, records, new TestConfig(), CancellationToken.None,
                dataType: dataType, origin: origin);
    }

    private sealed record Expected(Type RecordType, string Member);

    private static PublishRoute RouteOf(Type recordType) =>
        PublishRoutes.All.Single(r => r.RecordType == recordType);

    private static readonly Expected[] RecentExpectations =
    [
        new(typeof(Entry), "PublishRecentEntriesAsync"),
        new(typeof(Treatment), "PublishRecentTreatmentsAsync"),
        new(typeof(DeviceStatus), "PublishRecentDeviceStatusAsync"),
        new(typeof(Activity), "PublishRecentActivityAsync"),
    ];

    private static readonly Expected[] Expectations =
    [
        new(typeof(Entry), "PublishEntriesAsync"),
        new(typeof(SensorGlucose), "PublishSensorGlucoseAsync"),
        new(typeof(Treatment), "PublishTreatmentsAsync"),
        new(typeof(Bolus), "PublishBolusesAsync"),
        new(typeof(CarbIntake), "PublishCarbIntakesAsync"),
        new(typeof(BGCheck), "PublishBGChecksAsync"),
        new(typeof(BolusCalculation), "PublishBolusCalculationsAsync"),
        new(typeof(TempBasal), "PublishTempBasalsAsync"),
        new(typeof(BasalInjection), "PublishBasalInjectionsAsync"),
        new(typeof(Note), "PublishNotesAsync"),
        new(typeof(DeviceStatus), "PublishDeviceStatusAsync"),
        new(typeof(PatientDevice), "PublishPatientDevicesAsync"),
        new(typeof(DeviceEvent), "PublishDeviceEventsAsync"),
        new(typeof(SystemEvent), "PublishSystemEventsAsync"),
        new(typeof(Profile), "PublishProfilesAsync"),
        new(typeof(Food), "PublishFoodAsync"),
        new(typeof(ConnectorFoodEntryImport), "PublishConnectorFoodEntriesAsync"),
        new(typeof(Activity), "PublishActivityAsync"),
        new(typeof(StateSpan), "PublishStateSpansAsync"),
        new(typeof(ProfileActivation), "PublishProfileActivationsAsync"),
        new(typeof(BodyWeight), "PublishBodyWeightsAsync"),
        new(typeof(StepCount), "PublishStepCountsAsync"),
        new(typeof(HeartRate), "PublishHeartRatesAsync"),
        new(typeof(SleepSession), "PublishSleepSessionsAsync"),
    ];

    /// <summary>Accepts every publish and answers every resume watermark with no prior data.</summary>
    private sealed class RecordingPublisher
    {
        public Mock<IGlucosePublisher> Glucose { get; } = new();
        public Mock<ITreatmentPublisher> Treatments { get; } = new();
        public Mock<IDevicePublisher> Device { get; } = new();
        public Mock<IMetadataPublisher> Metadata { get; } = new();

        public RecordingPublisher()
        {
            Glucose.SetReturnsDefault(Task.FromResult(true));
            Glucose.SetReturnsDefault(Task.FromResult<DateTime?>(null));
            Treatments.SetReturnsDefault(Task.FromResult(true));
            Treatments.SetReturnsDefault(Task.FromResult<DateTime?>(null));
            Device.SetReturnsDefault(Task.FromResult(true));
            Device.SetReturnsDefault(Task.FromResult<DateTime?>(null));
            Metadata.SetReturnsDefault(Task.FromResult(true));
            Metadata.SetReturnsDefault(Task.FromResult<DateTime?>(null));

            Metadata.Setup(m => m.PublishConnectorFoodEntriesAsync(
                    It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<ConnectorFoodEntry>());

            Glucose.SetReturnsDefault(Task.FromResult<int?>(RecentWritten));
            Treatments.SetReturnsDefault(Task.FromResult<int?>(RecentWritten));
            Device.SetReturnsDefault(Task.FromResult<int?>(RecentWritten));
            Metadata.SetReturnsDefault(Task.FromResult<int?>(RecentWritten));

            Root.SetupGet(p => p.IsAvailable).Returns(true);
            Root.SetupGet(p => p.Glucose).Returns(Glucose.Object);
            Root.SetupGet(p => p.Treatments).Returns(Treatments.Object);
            Root.SetupGet(p => p.Device).Returns(Device.Object);
            Root.SetupGet(p => p.Metadata).Returns(Metadata.Object);
        }

        public Mock<IConnectorPublisher> Root { get; } = new();

        public IConnectorPublisher Object => Root.Object;

        public IEnumerable<(string Surface, string Member, object?[] Arguments)> Calls() =>
            new (string, Mock)[]
                {
                    ("Glucose", Glucose), ("Treatments", Treatments), ("Device", Device), ("Metadata", Metadata),
                }
                .SelectMany(pair => pair.Item2.Invocations
                    .Select(i => (pair.Item1, i.Method.Name, i.Arguments.ToArray())));
    }

    private const int RecentWritten = 7;

    private static readonly Dictionary<string, string> WatermarkReaders = new()
    {
        [nameof(PublishOriginFamily.Glucose)] = "Glucose.GetLatestEntryTimestampAsync",
        [nameof(PublishOriginFamily.Treatment)] = "Treatments.GetLatestTreatmentTimestampAsync",
        [nameof(PublishOriginFamily.Device)] = "Device.GetLatestDeviceStatusTimestampAsync",
        [nameof(PublishOriginFamily.Activity)] = "Metadata.GetLatestActivityTimestampAsync",
    };

    private static object? RecentDelegateOf(PublishRoute route) =>
        route.GetType().GetProperty(nameof(PublishRoute<Entry>.PublishRecent))!.GetValue(route);

    private sealed class PreparedRecord
    {
        public string? Stamp { get; set; }
    }

    [Fact]
    public async Task ARoutesPreparationStep_RunsOnTheRecentPathAsOnTheNormalOne()
    {
        var table = (Dictionary<Type, PublishRoute>)typeof(PublishRoutes)
            .GetField("Table", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
        var stampsSeen = new List<string?>();
        table[typeof(PreparedRecord)] = new PublishRoute<PreparedRecord>(
            [], PublishOriginFamily.Live,
            (_, r, _, _, _) =>
            {
                stampsSeen.AddRange(r.Select(x => x.Stamp));
                return Task.FromResult(true);
            },
            prepare: (record, _) => record.Stamp = "prepared",
            publishRecent: (_, r, _, _, _) =>
            {
                stampsSeen.AddRange(r.Select(x => x.Stamp));
                return Task.FromResult<int?>(1);
            });
        try
        {
            var service = new TestConnectorService(new RecordingPublisher().Object);

            await service.ByRoute([new PreparedRecord()]);
            await service.Recent([new PreparedRecord()]);

            stampsSeen.Should().Equal("prepared", "prepared");
        }
        finally
        {
            table.Remove(typeof(PreparedRecord));
        }
    }

    private static object Batch(Type recordType)
    {
        var batch = Array.CreateInstance(recordType, 1);
        batch.SetValue(Activator.CreateInstance(recordType), 0);
        return batch;
    }

    private static Task<bool> PublishByRoute(TestConnectorService service, Type recordType) =>
        (Task<bool>)typeof(TestConnectorService).GetMethod(nameof(TestConnectorService.ByRoute))!
            .MakeGenericMethod(recordType)
            .Invoke(service, [Batch(recordType), null])!;

    [Fact]
    public void TheTableRoutesExactlyTheRecordTypesTheExpectationsName()
    {
        PublishRoutes.All.Select(route => route.RecordType)
            .Should().BeEquivalentTo(Expectations.Select(e => e.RecordType));
    }

    [Fact]
    public void TheRoutesWithARecentMember_AreExactlyTheOnesTheExpectationsName()
    {
        PublishRoutes.All.Where(route => RecentDelegateOf(route) is not null).Select(route => route.RecordType)
            .Should().BeEquivalentTo(RecentExpectations.Select(e => e.RecordType));
    }

    [Fact]
    public async Task EveryRecentMember_IsReachedUnderItsOriginFamilyAndReturnsTheWrittenCount()
    {
        foreach (var expected in RecentExpectations)
        {
            var publisher = new RecordingPublisher();
            var service = new TestConnectorService(publisher.Object);

            var written = await (Task<int?>)typeof(TestConnectorService).GetMethod(nameof(TestConnectorService.Recent))!
                .MakeGenericMethod(expected.RecordType)
                .Invoke(service, [Batch(expected.RecordType)])!;

            var because = $"{expected.RecordType.Name} recent routes to {expected.Member}";
            written.Should().Be(RecentWritten, because);

            var calls = publisher.Calls().ToList();
            var publishes = calls.Where(c => c.Member.StartsWith("Publish")).ToList();
            publishes.Should().ContainSingle(because).Which.Member.Should().Be(expected.Member, because);
            var origin = RouteOf(expected.RecordType).Origin;
            publishes[0].Arguments.OfType<WriteOrigin>().Should().Equal(
                [origin == PublishOriginFamily.Live ? WriteOrigin.Live : WriteOrigin.Backfill], because);

            var watermarkReads = calls.Where(c => c.Member.StartsWith("GetLatest"))
                .Select(c => $"{c.Surface}.{c.Member}").ToList();
            if (origin == PublishOriginFamily.Live)
                watermarkReads.Should().BeEmpty(because);
            else
                watermarkReads.Should().Equal([WatermarkReaders[origin.ToString()]], because);
        }
    }

    [Fact]
    public async Task ARecentPublishThatFails_ReturnsNull()
    {
        var publisher = new RecordingPublisher();
        publisher.Glucose
            .Setup(g => g.PublishRecentEntriesAsync(
                It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int?)null);
        var service = new TestConnectorService(publisher.Object);

        var written = await service.Recent([new Entry()]);

        written.Should().BeNull();
    }

    [Fact]
    public async Task ARecordTypeWithoutARecentMember_FailsLoudlyWhenAskedForOne()
    {
        var publisher = new RecordingPublisher();
        var service = new TestConnectorService(publisher.Object);

        var recent = () => service.Recent([new Bolus()]);

        await recent.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Bolus*");
        publisher.Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task ARecentPublish_WithAnUnavailablePublisher_PublishesNothingAndReportsNull()
    {
        var recording = new RecordingPublisher();
        recording.Root.SetupGet(p => p.IsAvailable).Returns(false);
        var service = new TestConnectorService(recording.Object);

        var written = await service.Recent([new Entry()]);

        written.Should().BeNull();
        recording.Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task TheFoodImportRoute_HandsBackTheImportedEntries()
    {
        IReadOnlyList<ConnectorFoodEntry> imported = [new ConnectorFoodEntry()];
        var publisher = new RecordingPublisher();
        publisher.Metadata
            .Setup(m => m.PublishConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), "test", WriteOrigin.Live,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(imported);
        var service = new TestConnectorService(publisher.Object);

        var result = await service.ForResult<ConnectorFoodEntryImport, IReadOnlyList<ConnectorFoodEntry>>(
            [new ConnectorFoodEntryImport()]);

        result.Should().BeSameAs(imported);
    }

    [Fact]
    public async Task TheFoodImportRoute_ReportsANullResultAsAFailedPublish()
    {
        var publisher = new RecordingPublisher();
        publisher.Metadata
            .Setup(m => m.PublishConnectorFoodEntriesAsync(
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ConnectorFoodEntry>?)null);
        var service = new TestConnectorService(publisher.Object);

        var forResult = await service.ForResult<ConnectorFoodEntryImport, IReadOnlyList<ConnectorFoodEntry>>(
            [new ConnectorFoodEntryImport()]);
        var byBool = await service.ByRoute([new ConnectorFoodEntryImport()]);

        forResult.Should().BeNull();
        byBool.Should().BeFalse();
    }

    [Fact]
    public async Task AResultRequestedFromARouteThatReturnsNone_Throws()
    {
        var service = new TestConnectorService(new RecordingPublisher().Object);

        var wrong = () => service.ForResult<Bolus, List<Bolus>>([new Bolus()]);

        await wrong.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Bolus*");
    }

    [Fact]
    public async Task EveryRoute_ReachesItsPublisherMemberUnderItsOriginFamily()
    {
        foreach (var expected in Expectations)
        {
            // Arrange
            var publisher = new RecordingPublisher();
            var service = new TestConnectorService(publisher.Object);

            // Act
            var published = await PublishByRoute(service, expected.RecordType);

            // Assert
            var because = $"{expected.RecordType.Name} routes to {expected.Member}";
            published.Should().BeTrue(because);

            var origin = RouteOf(expected.RecordType).Origin;

            var calls = publisher.Calls().ToList();
            var publishes = calls.Where(c => c.Member.StartsWith("Publish")).ToList();
            publishes.Should().ContainSingle(because).Which.Member.Should().Be(expected.Member, because);

            var origins = publishes[0].Arguments.OfType<WriteOrigin>().ToList();
            if (expected.Member is "PublishSleepSessionsAsync")
                origins.Should().BeEmpty($"{because}, a member that takes no origin");
            else
                origins.Should().Equal(
                    [origin == PublishOriginFamily.Live ? WriteOrigin.Live : WriteOrigin.Backfill],
                    $"{because}: a family reads its watermark, and no prior data reads as a backfill");

            var watermarkReads = calls.Where(c => c.Member.StartsWith("GetLatest"))
                .Select(c => $"{c.Surface}.{c.Member}").ToList();
            if (origin == PublishOriginFamily.Live)
                watermarkReads.Should().BeEmpty(because);
            else
                watermarkReads.Should().Equal([WatermarkReaders[origin.ToString()]], because);
        }
    }

    [Theory]
    [InlineData(typeof(BodyWeight), SyncDataType.BodyWeight, "PublishBodyWeightsAsync")]
    [InlineData(typeof(StepCount), SyncDataType.Steps, "PublishStepCountsAsync")]
    [InlineData(typeof(HeartRate), SyncDataType.HeartRate, "PublishHeartRatesAsync")]
    public async Task AHealthSeriesBatch_IsPublishedUnderTheOriginTheConnectorGives(
        Type recordType, SyncDataType dataType, string member)
    {
        var publisher = new RecordingPublisher();
        var service = new TestConnectorService(publisher.Object);
        var active = new HashSet<SyncDataType> { dataType };

        await InvokeCountedAsync(service, recordType, active, WriteOrigin.Backfill);
        await InvokeCountedAsync(service, recordType, active, WriteOrigin.Live);

        publisher.Calls().Where(c => c.Member == member)
            .Select(c => c.Arguments.OfType<WriteOrigin>().Single())
            .Should().Equal(WriteOrigin.Backfill, WriteOrigin.Live);
    }

    [Theory]
    [InlineData(typeof(Activity), "PublishActivityAsync", false, WriteOrigin.Backfill)]
    [InlineData(typeof(BodyWeight), "PublishBodyWeightsAsync", false, WriteOrigin.Backfill)]
    [InlineData(typeof(StepCount), "PublishStepCountsAsync", false, WriteOrigin.Backfill)]
    [InlineData(typeof(HeartRate), "PublishHeartRatesAsync", false, WriteOrigin.Backfill)]
    [InlineData(typeof(Activity), "PublishActivityAsync", true, WriteOrigin.Live)]
    [InlineData(typeof(BodyWeight), "PublishBodyWeightsAsync", true, WriteOrigin.Live)]
    [InlineData(typeof(StepCount), "PublishStepCountsAsync", true, WriteOrigin.Live)]
    [InlineData(typeof(HeartRate), "PublishHeartRatesAsync", true, WriteOrigin.Live)]
    public async Task AnActivityFamilyBatch_IsABackfillOnlyWhenTheSourceHasNoActivityYet(
        Type recordType, string member, bool hasActivity, WriteOrigin expected)
    {
        var publisher = new RecordingPublisher();
        if (hasActivity)
            publisher.Metadata.Setup(m => m.GetLatestActivityTimestampAsync(
                    "test", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(DateTime.UtcNow.AddDays(-1));
        var service = new TestConnectorService(publisher.Object);

        await PublishByRoute(service, recordType);

        publisher.Calls().Where(c => c.Member == member)
            .Select(c => c.Arguments.OfType<WriteOrigin>().Single())
            .Should().Equal(expected);
    }

    [Fact]
    public async Task TheActivityOrigin_IsResolvedOncePerRunSoAFirstSyncStaysABackfill()
    {
        var publisher = new RecordingPublisher();
        publisher.Metadata
            .SetupSequence(m => m.GetLatestActivityTimestampAsync(
                "test", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null)
            .ReturnsAsync(DateTime.UtcNow.AddMinutes(-1));
        var service = new TestConnectorService(publisher.Object);

        await PublishByRoute(service, typeof(HeartRate));
        await PublishByRoute(service, typeof(StepCount));

        publisher.Calls().Where(c => c.Member is "PublishHeartRatesAsync" or "PublishStepCountsAsync")
            .Select(c => c.Arguments.OfType<WriteOrigin>().Single())
            .Should().Equal(WriteOrigin.Backfill, WriteOrigin.Backfill);
        publisher.Calls().Count(c => c.Member == "GetLatestActivityTimestampAsync").Should().Be(1);
    }

    private static Task InvokeCountedAsync(
        TestConnectorService service, Type recordType, HashSet<SyncDataType> active, WriteOrigin origin)
    {
        var typed = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(recordType))!;
        typed.Add(Activator.CreateInstance(recordType));
        return (Task)typeof(TestConnectorService).GetMethod(nameof(TestConnectorService.Counted))!
            .MakeGenericMethod(recordType)
            .Invoke(service, [new SyncResult(), active, typed, null, origin])!;
    }

    [Fact]
    public async Task AnUnroutedRecordType_Throws()
    {
        var service = new TestConnectorService(new RecordingPublisher().Object);
        var result = new SyncResult();
        var active = new HashSet<SyncDataType> { SyncDataType.Glucose };

        var counted = () => service.Counted(result, active, [new UnroutedRecord()]);
        var direct = () => service.ByRoute([new UnroutedRecord()]);

        await counted.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UnroutedRecord*");
        await direct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UnroutedRecord*");
        result.ItemsSynced.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnroutedRecordType_ThrowsEvenWithNoPublisher()
    {
        var service = new TestConnectorService(null);

        var direct = () => service.ByRoute([new UnroutedRecord()]);

        await direct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task APublisherThatIsNotAvailable_PublishesNothingAndReportsFalse()
    {
        var recording = new RecordingPublisher();
        recording.Root.SetupGet(p => p.IsAvailable).Returns(false);
        var service = new TestConnectorService(recording.Object);

        var published = await service.ByRoute([new Bolus()]);

        published.Should().BeFalse();
        recording.Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task ARecordTypeThatSeveralSyncDataTypesGovern_CountsUnderTheOneTheCallerNames()
    {
        var service = new TestConnectorService(new RecordingPublisher().Object);
        var active = new HashSet<SyncDataType> { SyncDataType.TempBasals, SyncDataType.StateSpans };

        var byDefault = new SyncResult();
        await service.Counted(byDefault, active, [new TempBasal()]);
        var named = new SyncResult();
        await service.Counted(named, active, [new TempBasal()], SyncDataType.StateSpans);

        byDefault.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.TempBasals] = 1 });
        named.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.StateSpans] = 1 });
    }

    [Fact]
    public async Task ASyncDataTypeTheRouteDoesNotClaim_Throws()
    {
        var service = new TestConnectorService(new RecordingPublisher().Object);
        var active = new HashSet<SyncDataType> { SyncDataType.Boluses };

        var wrong = () => service.Counted(new SyncResult(), active, [new Bolus()], SyncDataType.Glucose);

        await wrong.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ARecordTypeNoSingleSyncDataTypeGoverns_NeedsTheCallerToNameOne()
    {
        var service = new TestConnectorService(new RecordingPublisher().Object);
        var active = new HashSet<SyncDataType> { SyncDataType.Boluses };

        var unnamed = () => service.Counted(new SyncResult(), active, [new Treatment()]);

        await unnamed.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(GlucoseProcessing.Smoothed, GlucoseProcessing.Smoothed, 110.0)]
    [InlineData(GlucoseProcessing.Unsmoothed, GlucoseProcessing.Unsmoothed, null)]
    public async Task SensorGlucose_IsStampedWithTheConfigsProcessingBeforeItIsPublished(
        GlucoseProcessing configured, GlucoseProcessing expected, double? expectedSmoothed)
    {
        var publisher = new RecordingPublisher();
        IReadOnlyList<SensorGlucose>? seen = null;
        publisher.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) =>
                seen = records.Select(r => new SensorGlucose
                {
                    GlucoseProcessing = r.GlucoseProcessing,
                    SmoothedMgdl = r.SmoothedMgdl,
                }).ToList())
            .ReturnsAsync(true);
        var service = new TestConnectorService(publisher.Object);

        await service.ByRoute([new SensorGlucose { Mgdl = 110 }], new TestConfig { GlucoseProcessing = configured });

        seen.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            GlucoseProcessing = expected,
            SmoothedMgdl = expectedSmoothed,
        });
    }

    [Fact]
    public async Task SensorGlucose_KeepsASmoothedValueTheMapperAlreadySet()
    {
        var publisher = new RecordingPublisher();
        double? smoothed = null;
        publisher.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) =>
                smoothed = records.Single().SmoothedMgdl)
            .ReturnsAsync(true);
        var service = new TestConnectorService(publisher.Object);

        await service.ByRoute([new SensorGlucose { Mgdl = 110, SmoothedMgdl = 104 }]);

        smoothed.Should().Be(104);
    }

    [Fact]
    public void SensorGlucoseIsTheRouteWithAPreparationStep()
    {
        PublishRoutes.For<SensorGlucose>().Prepare.Should().NotBeNull();
        PublishRoutes.For<Entry>().Prepare.Should().BeNull();
        PublishRoutes.For<Bolus>().Prepare.Should().BeNull();
        PublishRoutes.For<DeviceStatus>().Prepare.Should().BeNull();
        PublishRoutes.For<Profile>().Prepare.Should().BeNull();
    }
}
