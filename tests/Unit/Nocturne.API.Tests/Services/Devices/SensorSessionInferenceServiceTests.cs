using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Npgsql;

namespace Nocturne.API.Tests.Services.Devices;

public class SensorSessionInferenceServiceTests
{
    private static readonly DateTime Now = new(2026, 10, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now.AddHours(-48);
    private static readonly DateTime OldSensorEnds = Now.AddHours(-30);
    private static readonly DateTime NewSensorBegins = OldSensorEnds.AddMinutes(40);

    private static readonly PatientDevice G7 = new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        DeviceId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        DeviceCategory = DeviceCategory.CGM,
        CatalogId = "dexcom-g7",
        IsCurrent = true,
    };

    private static readonly Guid OtherDevice = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly Mock<IPatientDeviceRepository> _patientDevices = new();
    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IDeviceEventRepository> _events = new();
    private readonly Mock<IDeviceEventReactor> _reactor = new();
    private readonly Mock<IDuplicateGroupReader> _duplicates = new();
    private readonly Mock<ISensorStateReportRepository> _sensorStates = new();
    private readonly Mock<IUISettingsService> _settings = new();
    private readonly List<WarmingUpReport> _warmingUp = [];
    private readonly UISettingsConfiguration _uiSettings = new();

    /// <summary>The tracker step the settings row holds owed, as <see cref="IUISettingsService"/> keeps it.</summary>
    private Guid? _owedStep;

    /// <summary>The other records of a duplicate group, by its survivor. Every record not in one is unlinked.</summary>
    private readonly Dictionary<Guid, Guid[]> _groups = [];
    private readonly List<DeviceEvent> _storedEvents = [];
    private readonly List<DeviceEvent> _deleted = [];
    private List<PatientDevice> _devices = [G7];
    private List<SensorGlucose> _readings = [.. Run(Now.AddHours(-40), OldSensorEnds), .. Run(NewSensorBegins, Now)];
    private readonly SensorSessionInferenceService _service;

    public SensorSessionInferenceServiceTests()
    {
        _patientDevices
            .Setup(p => p.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _devices);

        _glucose
            .Setup(g => g.GetAttributedReadingTimesAsync(G7.Id, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DateTime from, DateTime to, CancellationToken _) =>
                _readings.Where(r => r.Timestamp >= from && r.Timestamp <= to).ToList());

        _events
            .Setup(e => e.GetAllCopiesAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> types, CancellationToken _) =>
                _storedEvents.Where(e => types.Contains(e.EventType) && e.Timestamp >= from && e.Timestamp < to).ToList());
        _events
            .Setup(e => e.GetUserDeletedAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> types, CancellationToken _) =>
                _deleted.Where(e => types.Contains(e.EventType) && e.Timestamp >= from && e.Timestamp < to).ToList());
        _events
            .Setup(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DeviceEvent e, WriteOrigin _, CancellationToken _) => e);
        // Every withdrawn start began a tracker run still going, unless a test says otherwise.
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.ToHashSet());

        _duplicates
            .Setup(d => d.GetSurvivorsAsync(RecordType.DeviceEvent, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RecordType _, IReadOnlyCollection<Guid> ids, CancellationToken _) =>
                ids.Where(id => !_groups.Values.Any(copies => copies.Contains(id)))
                    .ToDictionary(id => id, id => (IReadOnlyList<Guid>)(_groups.GetValueOrDefault(id) ?? [])));

        _events
            .Setup(e => e.GetInferredSessionStartsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) =>
                _storedEvents.Where(e => e.DataSource == DataSources.SensorSessionInference && e.Timestamp >= from && e.Timestamp < to).ToList());
        _patientDevices
            .Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _devices);
        _sensorStates
            .Setup(s => s.GetWarmingUpReportsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) => _warmingUp.Where(r => r.Timestamp >= from && r.Timestamp < to).ToList());
        _settings
            .Setup(s => s.GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _uiSettings.DataQuality);
        _settings
            .Setup(s => s.GetPendingSensorDetectionStepAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _owedStep);
        _settings
            .Setup(s => s.ClearPendingSensorDetectionStepAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((Guid step, CancellationToken _) => _owedStep = _owedStep == step ? null : _owedStep);
        _settings
            .Setup(s => s.PendSensorDetectionStepIfOnAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _owedStep = _uiSettings.DataQuality.SensorChangeDetection.Enabled ? Guid.CreateVersion7() : _owedStep);

        _service = NewService(_reactor.Object);
    }

    private SensorSessionInferenceService NewService(IDeviceEventReactor reactor) => new(
        _patientDevices.Object, _glucose.Object, _events.Object, reactor, _duplicates.Object,
        _sensorStates.Object, _settings.Object, new FakeTimeProvider(Now),
        NullLogger<SensorSessionInferenceService>.Instance);

    private static IEnumerable<SensorGlucose> Run(DateTime from, DateTime to, double mgdl = 120)
    {
        for (var t = from; t <= to; t = t.AddMinutes(5))
            yield return new SensorGlucose { Timestamp = t, UtcOffset = 600, Mgdl = mgdl };
    }

    private static string SyncIdentifierOfTheChange =>
        $"{G7.Id:N}:{new DateTimeOffset(NewSensorBegins, TimeSpan.Zero).ToUnixTimeMilliseconds()}";

    /// <summary>The sync key of a G7 start inferred at <paramref name="startedAt"/>: its first reading follows a warm-up later.</summary>
    private static string KeyFor(DateTime startedAt) =>
        $"{G7.Id:N}:{new DateTimeOffset(startedAt.AddMinutes(30), TimeSpan.Zero).ToUnixTimeMilliseconds()}";

    private DeviceEvent Inferred(string syncIdentifier, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        EventType = DeviceEventType.SensorStart,
        PatientDeviceId = G7.Id,
        DataSource = DataSources.SensorSessionInference,
        SyncIdentifier = syncIdentifier,
    };

    private void VerifyNothingWritten()
    {
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AWarmupGap_WritesALiveInferredSensorStartForTheDevice()
    {
        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d =>
                d.Timestamp == NewSensorBegins.AddMinutes(-30)
                && d.UtcOffset == 600
                && d.EventType == DeviceEventType.SensorStart
                && d.PatientDeviceId == G7.Id
                && d.DeviceId == G7.DeviceId
                && d.DataSource == DataSources.SensorSessionInference
                && d.SyncIdentifier == SyncIdentifierOfTheChange),
            WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWarmupGapFilledWithReadingsWithoutAValue_WritesTheSameStart()
    {
        _readings.AddRange(Run(OldSensorEnds.AddMinutes(1), NewSensorBegins.AddMinutes(-1), mgdl: 0));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.Timestamp == NewSensorBegins.AddMinutes(-30) && d.SyncIdentifier == SyncIdentifierOfTheChange),
            WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACleanup_KeepsTheStartOfAWarmupGapFilledWithReadingsWithoutAValue()
    {
        _readings.AddRange(Run(OldSensorEnds.AddMinutes(1), NewSensorBegins.AddMinutes(-1), mgdl: 0));
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));

        await _service.CleanUpAsync();

        VerifyNothingWritten();
    }

    [Fact]
    public async Task AStartAlreadyInferred_IsNotWrittenAgain()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    [Fact]
    public async Task AStartTheUserDeleted_IsLeftDeleted()
    {
        _events
            .Setup(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(RecreationBlockedException.ForSyncKey(nameof(DeviceEvent), DataSources.SensorSessionInference, SyncIdentifierOfTheChange));

        var infer = () => _service.InferAsync(From, Now);

        await infer.Should().NotThrowAsync();
    }

    [Fact]
    public async Task AnInferredStartWhoseGapHasFilledIn_IsWithdrawn()
    {
        var staleIdentifier = KeyFor(Now.AddHours(-36));
        _storedEvents.Add(Inferred(staleIdentifier, Now.AddHours(-36)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, staleIdentifier, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnInferredStartOutsideTheWindow_IsLeftAlone()
    {
        _storedEvents.Add(Inferred(KeyFor(From.AddMinutes(-1)), From.AddMinutes(-1)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARecordedChangeArrivingAfterTheInference_WithdrawsIt()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        _storedEvents.Add(new DeviceEvent
        {
            Timestamp = OldSensorEnds.AddMinutes(10),
            EventType = DeviceEventType.SensorChange,
            PatientDeviceId = G7.Id,
            DataSource = DataSources.XDrip,
        });

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, SyncIdentifierOfTheChange, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnattributedRecordedStart_AccountsForTheGap()
    {
        _storedEvents.Add(new DeviceEvent
        {
            Timestamp = OldSensorEnds.AddMinutes(10),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.XDrip,
        });

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    [Fact]
    public async Task AnotherDevicesRecordedStart_DoesNotAccountForTheGap()
    {
        _storedEvents.Add(new DeviceEvent
        {
            Timestamp = OldSensorEnds.AddMinutes(10),
            EventType = DeviceEventType.SensorStart,
            PatientDeviceId = OtherDevice,
            DataSource = DataSources.XDrip,
        });

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ADifferentKindOfDeviceEvent_DoesNotAccountForTheGap()
    {
        _storedEvents.Add(new DeviceEvent
        {
            Timestamp = OldSensorEnds.AddMinutes(10),
            EventType = DeviceEventType.SiteChange,
            DataSource = DataSources.XDrip,
        });

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(DeviceCategory.InsulinPump, "dexcom-g7")]
    [InlineData(DeviceCategory.CGM, null)]
    [InlineData(DeviceCategory.CGM, "no-such-cgm")]
    [InlineData(DeviceCategory.CGM, "eversense-365")]
    [InlineData(DeviceCategory.CGM, "eversense-e3")]
    public async Task ADeviceThatIsNotACgmInferenceCovers_IsSkipped(DeviceCategory category, string? catalogId)
    {
        _devices = [new PatientDevice { Id = G7.Id, DeviceCategory = category, CatalogId = catalogId }];

        await _service.InferAsync(From, Now);

        _glucose.VerifyNoOtherCalls();
        VerifyNothingWritten();
    }

    [Theory]
    [InlineData("eversense-365")]
    [InlineData("eversense-e3")]
    public async Task AnImplantedSensorsDayLongGap_InfersNoStart(string catalogId)
    {
        _devices = [new PatientDevice { Id = G7.Id, DeviceId = G7.DeviceId, DeviceCategory = DeviceCategory.CGM, CatalogId = catalogId, IsCurrent = true }];
        _readings = [.. Run(Now.AddHours(-40), OldSensorEnds), .. Run(OldSensorEnds.AddHours(24), Now)];

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    /// <summary>
    /// Backfill landing in a dismissed dropout leaves a shorter gap that can sit anywhere inside it,
    /// with a new first reading, a new sync key and nothing in common with the deleted start's time.
    /// </summary>
    [Fact]
    public async Task AStartTheUserDismissed_StaysDismissedWhenBackfillShrinksItsGap()
    {
        _deleted.Add(Inferred($"{G7.Id:N}:1", OldSensorEnds.AddHours(2.5)));
        _readings = [.. Run(Now.AddHours(-40), OldSensorEnds), .. Run(OldSensorEnds.AddHours(1), Now)];

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    [Fact]
    public async Task ARecordedStartTheUserDeleted_DismissesTheGapItAccountedFor()
    {
        _deleted.Add(new DeviceEvent
        {
            Timestamp = OldSensorEnds.AddMinutes(10),
            EventType = DeviceEventType.SensorStart,
            PatientDeviceId = G7.Id,
            DataSource = DataSources.XDrip,
        });

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    /// <summary>Deleting a device registration leaves its events unattributed.</summary>
    [Fact]
    public async Task AnUnattributedDismissal_DismissesTheGap()
    {
        var dismissal = Inferred($"{OtherDevice:N}:1", NewSensorBegins.AddMinutes(-30));
        dismissal.PatientDeviceId = null;
        _deleted.Add(dismissal);

        await _service.InferAsync(From, Now);

        VerifyNothingWritten();
    }

    [Fact]
    public async Task AnotherDevicesDismissal_DoesNotDismissTheGap()
    {
        var dismissal = Inferred($"{OtherDevice:N}:1", NewSensorBegins.AddMinutes(-30));
        dismissal.PatientDeviceId = OtherDevice;
        _deleted.Add(dismissal);

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(-61)]
    [InlineData(40 + 6 * 60 + 1)]
    public async Task ADismissedStartWhoseLongestGapCannotReachThisOne_DoesNotDismissIt(int minutesAfterTheOldSensorEnds)
    {
        _deleted.Add(Inferred($"{G7.Id:N}:1", OldSensorEnds.AddMinutes(minutesAfterTheOldSensorEnds)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private DeviceEvent Recorded(DateTime at, string dataSource = DataSources.XDrip) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        EventType = DeviceEventType.SensorChange,
        PatientDeviceId = G7.Id,
        DataSource = dataSource,
    };

    /// <summary>
    /// A recorded change dated before the inferred start was passed over as history when it arrived,
    /// so once the inferred start is withdrawn it has to be put to the trackers again.
    /// </summary>
    [Fact]
    public async Task WithdrawingAStartARecordedChangeAccountsFor_ReplaysTheRecordedChange()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        var recorded = Recorded(OldSensorEnds.AddMinutes(-60));
        _storedEvents.Add(recorded);

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == recorded.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Replaying_SendsOnlyTheFirstOfTwoSourcesCopies()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        var first = Recorded(OldSensorEnds.AddMinutes(5));
        _storedEvents.Add(first);
        _storedEvents.Add(Recorded(OldSensorEnds.AddMinutes(12), DataSources.AndroidAps));

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == first.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A connector's copy dated before a person's upload of the same change is outranked by it, so the
    /// upload is what a tracker follows and what is replayed.
    /// </summary>
    [Fact]
    public async Task Replaying_SendsTheSurvivorOfAChange_NotItsEarliestCopy()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        var connector = Recorded(OldSensorEnds.AddMinutes(5), DataSources.DexcomConnector);
        var upload = Recorded(OldSensorEnds.AddMinutes(5).AddSeconds(5), DataSources.ManualEntry);
        _storedEvents.Add(connector);
        _storedEvents.Add(upload);
        _groups[upload.Id] = [connector.Id];

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == upload.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Copies landing in a chain, each within the spread of the one before, are one change.</summary>
    [Fact]
    public async Task Replaying_TreatsAChainOfCopiesAsOneChange()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        var first = Recorded(OldSensorEnds.AddMinutes(-60));
        _storedEvents.Add(first);
        _storedEvents.Add(Recorded(OldSensorEnds.AddMinutes(-52), DataSources.AndroidAps));
        _storedEvents.Add(Recorded(OldSensorEnds.AddMinutes(-44), DataSources.Loop));

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == first.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithdrawingAStartWhoseGapFilledIn_ReplaysNothing()
    {
        _storedEvents.Add(Inferred(KeyFor(Now.AddHours(-36)), Now.AddHours(-36)));

        await _service.InferAsync(From, Now);

        VerifyNothingReplayed();
    }

    [Fact]
    public async Task WithoutAWithdrawal_NothingIsReplayed()
    {
        _storedEvents.Add(Recorded(Now.AddHours(-20)));

        await _service.InferAsync(From, Now);

        VerifyNothingReplayed();
    }

    [Fact]
    public async Task AFailedReplay_DoesNotStopThePass()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        _storedEvents.Add(Recorded(OldSensorEnds.AddMinutes(-60)));
        _reactor
            .Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("tracker repository unavailable"));

        var infer = () => _service.InferAsync(From, Now);

        await infer.Should().NotThrowAsync();
    }

    private static readonly DateTime OldGapEnds = Now.AddDays(-10);

    /// <summary>Twelve days of readings with a sensor change ten days ago and another thirty hours ago.</summary>
    private void GivenHistoryWithAnOldAndARecentChange() =>
        _readings =
        [
            .. Run(Now.AddDays(-12), OldGapEnds.AddMinutes(-40)),
            .. Run(OldGapEnds, OldSensorEnds),
            .. Run(NewSensorBegins, Now),
        ];

    [Fact]
    public async Task History_WritesOldStartsAsBackfillAndRecentOnesLive()
    {
        GivenHistoryWithAnOldAndARecentChange();

        await _service.InferHistoryAsync(G7);

        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.Timestamp == OldGapEnds.AddMinutes(-30)), WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.Timestamp == NewSensorBegins.AddMinutes(-30)), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>History older than the depth kept is never read.</summary>
    [Fact]
    public async Task History_ReadsNothingOlderThanItsDepth()
    {
        var reads = new List<DateTime>();
        _glucose
            .Setup(g => g.GetAttributedReadingTimesAsync(G7.Id, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, DateTime from, DateTime _, CancellationToken _) => reads.Add(from))
            .ReturnsAsync([]);

        await _service.InferHistoryAsync(G7);

        reads.Should().NotBeEmpty();
        reads.Min().Should().Be(Now - SensorSessionInferenceService.HistoryDepth - TimeSpan.FromHours(8));
    }

    /// <summary>Readings with one gap, and so one start, whose first reading resumes at <paramref name="resumes"/>.</summary>
    private void GivenOneChangeResumingAt(DateTime resumes) =>
        _readings = [.. Run(resumes.AddDays(-1), resumes.AddMinutes(-40)), .. Run(resumes, resumes.AddDays(1))];

    private static PatientDevice G7Registered(DateOnly? startDate = null, DateOnly? endDate = null) => new()
    {
        Id = G7.Id,
        DeviceId = G7.DeviceId,
        DeviceCategory = DeviceCategory.CGM,
        CatalogId = "dexcom-g7",
        StartDate = startDate,
        EndDate = endDate,
    };

    private void VerifyStartWritten(DateTime at, WriteOrigin origin) =>
        _events.Verify(e => e.CreateAsync(It.Is<DeviceEvent>(d => d.Timestamp == at), origin, It.IsAny<CancellationToken>()), Times.Once);

    private void VerifyStartsWritten(int count) =>
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(count));

    /// <summary>A gap whose old sensor ends in one window of history and whose start lands in the next.</summary>
    [Fact]
    public async Task History_InfersAStartWhoseGapStraddlesAWindowBoundary()
    {
        var boundary = Now - SensorSessionInferenceService.HistoryDepth + TimeSpan.FromDays(30);
        GivenOneChangeResumingAt(boundary.AddMinutes(40));

        await _service.InferHistoryAsync(G7);

        VerifyStartWritten(boundary.AddMinutes(10), WriteOrigin.Backfill);
        VerifyStartsWritten(1);
    }

    [Fact]
    public async Task History_WritesAStartAtTheStartOfTheLiveWindowLive()
    {
        var liveFrom = Now - SensorSessionInferenceService.LiveWindow;
        GivenOneChangeResumingAt(liveFrom.AddMinutes(30));

        await _service.InferHistoryAsync(G7);

        VerifyStartWritten(liveFrom, WriteOrigin.Live);
        VerifyStartsWritten(1);
    }

    /// <summary>Registered dates are local, so the day before the start date may hold the device's readings.</summary>
    [Theory]
    [InlineData(-12, true)]
    [InlineData(-25, false)]
    public async Task History_ReachesADayBeforeTheRegisteredStartDate(int hoursFromStartDate, bool inferred)
    {
        var startDate = DateOnly.FromDateTime(Now.AddDays(-20));
        var startOfStartDate = startDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        GivenOneChangeResumingAt(startOfStartDate.AddHours(hoursFromStartDate).AddMinutes(30));

        await _service.InferHistoryAsync(G7Registered(startDate: startDate));

        VerifyStartsWritten(inferred ? 1 : 0);
    }

    [Theory]
    [InlineData(12, true)]
    [InlineData(25, false)]
    public async Task History_ReachesADayAfterTheRegisteredEndDate(int hoursAfterEndDate, bool inferred)
    {
        var endDate = DateOnly.FromDateTime(Now.AddDays(-20));
        var endOfEndDate = endDate.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        GivenOneChangeResumingAt(endOfEndDate.AddHours(hoursAfterEndDate).AddMinutes(30));

        await _service.InferHistoryAsync(G7Registered(endDate: endDate));

        VerifyStartsWritten(inferred ? 1 : 0);
    }

    /// <summary>
    /// A start the background pass wrote live may have begun a tracker run still going, so its
    /// withdrawal in history is live too, and the recorded change that replaces it is replayed.
    /// </summary>
    [Fact]
    public async Task HistoryWithdrawals_AreLiveAndReplayTheRecordedChange()
    {
        GivenHistoryWithAnOldAndARecentChange();
        var stale = KeyFor(Now.AddDays(-20));
        _storedEvents.Add(Inferred(stale, Now.AddDays(-20)));
        var recorded = Recorded(Now.AddDays(-20).AddMinutes(-30));
        _storedEvents.Add(recorded);

        await _service.InferHistoryAsync(G7);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, stale, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Any(e => e.Id == recorded.Id)), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An edit that moves the start date later leaves the starts before it unexplained.</summary>
    [Fact]
    public async Task History_WithdrawsStartsBeforeTheRegisteredDates()
    {
        var resumes = Now.AddDays(-5);
        GivenOneChangeResumingAt(resumes);
        var kept = $"{G7.Id:N}:{new DateTimeOffset(resumes, TimeSpan.Zero).ToUnixTimeMilliseconds()}";
        _storedEvents.Add(Inferred($"{G7.Id:N}:early", Now.AddDays(-30)));
        _storedEvents.Add(Inferred(kept, resumes.AddMinutes(-30)));

        await _service.InferHistoryAsync(G7Registered(startDate: DateOnly.FromDateTime(Now.AddDays(-10))));

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, $"{G7.Id:N}:early", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, kept, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task History_OfADeviceNoLongerACgm_WithdrawsItsInferredStarts()
    {
        _storedEvents.Add(Inferred($"{G7.Id:N}:1", Now.AddDays(-5)));

        await _service.InferHistoryAsync(new PatientDevice { Id = G7.Id, DeviceCategory = DeviceCategory.InsulinPump, CatalogId = "dexcom-g7" });

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, $"{G7.Id:N}:1", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _glucose.VerifyNoOtherCalls();
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Another pass over the same device wrote the start between this one reading and writing it.</summary>
    [Fact]
    public async Task AStartAnotherPassWroteFirst_DoesNotStopThePass()
    {
        GivenHistoryWithAnOldAndARecentChange();
        _events
            .Setup(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("duplicate", new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)));

        var infer = () => _service.InferHistoryAsync(G7);

        await infer.Should().NotThrowAsync();
        VerifyStartsWritten(2);
    }

    private void VerifyNothingReplayed() =>
        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);

    private void GivenNothingFollowed() =>
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());

    /// <summary>
    /// A withdrawn start no tracker run followed, a backfill from history say, undid nothing, so
    /// the recorded change beside it is not put to the trackers on its account.
    /// </summary>
    [Fact]
    public async Task WithdrawingAStartNoRunFollowed_ReplaysNothing()
    {
        GivenNothingFollowed();
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        _storedEvents.Add(Recorded(OldSensorEnds.AddMinutes(-60)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, SyncIdentifierOfTheChange, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingReplayed();
    }

    /// <summary>
    /// A start the user corrected to a time outside the window is still the window's start: it is
    /// judged by its gap, not by where the user moved it.
    /// </summary>
    [Fact]
    public async Task AStartTheUserMovedOutOfTheWindow_IsNotWithdrawnForIt()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, From.AddHours(-3)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A start the user moved into the window from elsewhere belongs to the window its gap is in, so
    /// this window does not take it for a stale one of its own.
    /// </summary>
    [Fact]
    public async Task AStartTheUserMovedIntoTheWindow_IsLeftToItsOwnWindow()
    {
        var elsewhere = $"{G7.Id:N}:{new DateTimeOffset(From.AddDays(-5), TimeSpan.Zero).ToUnixTimeMilliseconds()}";
        _storedEvents.Add(Inferred(elsewhere, Now.AddHours(-10)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, elsewhere, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Readings stay stamped to a device whose start date an edit moved later, so the background pass
    /// keeps to its registered dates or it would infer back what the edit withdrew.
    /// </summary>
    [Fact]
    public async Task TheBackgroundPass_InfersNothingBeforeTheDevicesRegisteredStart()
    {
        _devices = [G7Registered(startDate: DateOnly.FromDateTime(Now.AddDays(1)))];

        await _service.InferAsync(From, Now);

        VerifyStartsWritten(0);
    }

    [Fact]
    public async Task ForgettingADevice_WithdrawsAllItsInferredStarts()
    {
        _storedEvents.Add(Inferred($"{G7.Id:N}:1", Now.AddDays(-5)));
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));

        await _service.ForgetDeviceAsync(G7);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, It.IsAny<string>(), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Exactly(2));
        VerifyStartsWritten(0);
    }

    /// <summary>
    /// A start withdrawn because an edit narrowed the dates may have begun a run, and the recorded
    /// change beside it takes that run's place.
    /// </summary>
    [Fact]
    public async Task AStartOutsideNarrowedDates_ReplaysTheRecordedChangeBesideIt()
    {
        var early = Now.AddDays(-30);
        _storedEvents.Add(Inferred($"{G7.Id:N}:{new DateTimeOffset(early.AddMinutes(30), TimeSpan.Zero).ToUnixTimeMilliseconds()}", early));
        var recorded = Recorded(early.AddMinutes(-20));
        _storedEvents.Add(recorded);

        await _service.InferHistoryAsync(G7Registered(startDate: DateOnly.FromDateTime(Now.AddDays(-10))));

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Any(e => e.Id == recorded.Id)), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void VerifyNoStartWritten() =>
        _events.Verify(e => e.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public async Task ARecordedChangeInTheLast30Days_DefersInferenceToIt(int daysAgo, bool defers)
    {
        _storedEvents.Add(Recorded(Now.AddDays(-daysAgo)));

        await _service.InferAsync(From, Now);

        if (defers)
            VerifyNoStartWritten();
        else
            VerifyStartsWritten(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.ManualEntry)]
    public async Task APersonsRecordedChange_DefersInferenceToo(string? dataSource)
    {
        _storedEvents.Add(Recorded(Now.AddDays(-3), dataSource!));

        await _service.InferAsync(From, Now);

        VerifyNoStartWritten();
    }

    [Fact]
    public async Task AnotherDevicesRecentChange_DoesNotDeferInference()
    {
        var other = Recorded(Now.AddDays(-3));
        other.PatientDeviceId = OtherDevice;
        _storedEvents.Add(other);

        await _service.InferAsync(From, Now);

        VerifyStartsWritten(1);
    }

    [Fact]
    public async Task AnInferredStartAlone_DoesNotDeferInference()
    {
        _storedEvents.Add(Inferred($"{G7.Id:N}:1", Now.AddDays(-3)));

        await _service.InferAsync(From, Now);

        VerifyStartsWritten(1);
    }

    [Fact]
    public async Task WhileDeferring_AStartWhoseGapFilledInIsStillWithdrawn()
    {
        var stale = KeyFor(Now.AddHours(-36));
        _storedEvents.Add(Inferred(stale, Now.AddHours(-36)));
        _storedEvents.Add(Recorded(Now.AddDays(-3)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, stale, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithDetectionOff_NoPassInfersAnything()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _storedEvents.Add(Inferred(KeyFor(Now.AddHours(-36)), Now.AddHours(-36)));

        await _service.InferAsync(From, Now);
        await _service.InferHistoryAsync(G7);

        VerifyNoStartWritten();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task WithDetectionOff_ADeviceEditStillWithdrawsAStartOutsideItsDates()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var ended = new PatientDevice
        {
            Id = G7.Id,
            DeviceId = G7.DeviceId,
            DeviceCategory = DeviceCategory.CGM,
            CatalogId = "dexcom-g7",
            EndDate = DateOnly.FromDateTime(Now.AddDays(-10)),
        };
        var key = KeyFor(Now.AddDays(-2));
        _storedEvents.Add(Inferred(key, Now.AddDays(-2)));

        await _service.InferHistoryAsync(ended);

        VerifyWithdrawn(key);
        VerifyNoStartWritten();
    }

    [Fact]
    public async Task WithTheSectionUnknown_NoPassWritesAStart()
    {
        _settings
            .Setup(s => s.GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DataQualitySettings?)null);

        var infer = () => _service.InferAsync(From, Now);

        await infer.Should().ThrowAsync<InvalidOperationException>().WithMessage("*data quality section*");
        VerifyNoStartWritten();
    }

    [Fact]
    public async Task TurningDetectionBackOn_ResumesInference()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        await _service.InferAsync(From, Now);
        VerifyNoStartWritten();

        _uiSettings.DataQuality.SensorChangeDetection.Enabled = true;
        await _service.InferAsync(From, Now);

        VerifyStartsWritten(1);
    }

    [Fact]
    public async Task WithDetectionOff_ForgettingADeviceStillWithdrawsItsHiddenStarts()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));

        await _service.ForgetDeviceAsync(G7);

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, SyncIdentifierOfTheChange, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>G7 warms up for 30 minutes and its change is taken to add at most 30 more.</summary>
    [Fact]
    public async Task AGapLongerThanTheWarmupWithNoWarmingUpReport_IsNotInferred()
    {
        _readings = [.. Run(Now.AddHours(-40), OldSensorEnds), .. Run(OldSensorEnds.AddHours(2), Now)];

        await _service.InferAsync(From, Now);

        VerifyNoStartWritten();
    }

    [Fact]
    public async Task AGapLongerThanTheWarmupWithAWarmingUpReportInIt_IsInferred()
    {
        _readings = [.. Run(Now.AddHours(-40), OldSensorEnds), .. Run(OldSensorEnds.AddHours(2), Now)];
        _warmingUp.Add(new WarmingUpReport(OldSensorEnds.AddHours(1.5), null));

        await _service.InferAsync(From, Now);

        VerifyStartsWritten(1);
    }

    private void WithdrawalRemovesTheStoredStart() =>
        _events
            .Setup(e => e.WithdrawBySyncIdentifierAsync(
                DataSources.SensorSessionInference, It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string key, WriteOrigin _, CancellationToken _) =>
                _storedEvents.RemoveAll(e => e.DataSource == DataSources.SensorSessionInference && e.SyncIdentifier == key));

    private void VerifyWithdrawn(string key, int times = 1) =>
        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, key, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Theory]
    [InlineData(23, 0, true)]
    [InlineData(24, 0, true)]
    [InlineData(24, 1, false)]
    [InlineData(-24, 0, true)]
    [InlineData(-24, -1, false)]
    public async Task CleaningUp_WithdrawsAStartWithin24HoursOfARecordedChangeAndNoOther(int hoursAway, int extraTicks, bool withdrawn)
    {
        var started = NewSensorBegins.AddMinutes(-30);
        var start = Inferred(SyncIdentifierOfTheChange, started);
        _storedEvents.Add(start);
        _storedEvents.Add(Recorded(started.AddHours(hoursAway).AddTicks(extraTicks)));

        var result = await _service.CleanUpAsync();

        VerifyWithdrawn(SyncIdentifierOfTheChange, withdrawn ? 1 : 0);
        result.NearRecorded.Should().Be(withdrawn ? 1 : 0);
    }

    [Fact]
    public async Task CleaningUp_CountsARecordedChangeBeforeTheStartToo()
    {
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, started));
        _storedEvents.Add(Recorded(started.AddHours(-23)));

        var result = await _service.CleanUpAsync();

        result.NearRecorded.Should().Be(1);
    }

    [Fact]
    public async Task CleaningUp_KeepsAStartThePersonMoved()
    {
        var moved = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30).AddMinutes(7));
        _storedEvents.Add(moved);
        _storedEvents.Add(Recorded(moved.Timestamp));

        var result = await _service.CleanUpAsync();

        result.Should().Be(new SensorSessionCleanup(0, 0));
        VerifyNothingWritten();
    }

    [Fact]
    public async Task CleaningUp_WithdrawsAStartThatRestsOnAGapAlone()
    {
        var started = Now.AddDays(-4);
        var longGap = started.AddHours(-2);
        _readings = [.. Run(Now.AddDays(-5), longGap), .. Run(started.AddMinutes(30), Now)];
        var key = KeyFor(started);
        _storedEvents.Add(Inferred(key, started));

        var result = await _service.CleanUpAsync();

        VerifyWithdrawn(key);
        result.Should().Be(new SensorSessionCleanup(0, 1));
    }

    [Fact]
    public async Task CleaningUp_KeepsAStartWhoseGapIsAWarmupOrIsBackedByAWarmingUpReport()
    {
        var warm = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, warm));

        var longStart = Now.AddDays(-4);
        _readings = [.. _readings, .. Run(Now.AddDays(-5), longStart.AddHours(-2)), .. Run(longStart.AddMinutes(30), Now.AddDays(-3))];
        var longKey = KeyFor(longStart);
        _storedEvents.Add(Inferred(longKey, longStart));
        _warmingUp.Add(new WarmingUpReport(longStart.AddHours(-1), null));

        var result = await _service.CleanUpAsync();

        result.OnlyGap.Should().Be(0);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task CleaningUp_IsIdempotent()
    {
        WithdrawalRemovesTheStoredStart();
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, started));
        _storedEvents.Add(Recorded(started.AddHours(2)));

        var first = await _service.CleanUpAsync();
        var second = await _service.CleanUpAsync();

        first.Should().Be(new SensorSessionCleanup(1, 0));
        second.Should().Be(new SensorSessionCleanup(0, 0));
        VerifyWithdrawn(SyncIdentifierOfTheChange);
    }

    [Fact]
    public async Task CleaningUp_PutsTheRecordedChangeToTheTrackersWhenTheWithdrawnStartWasFollowed()
    {
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, started));
        var recorded = Recorded(started.AddHours(2));
        _storedEvents.Add(recorded);

        await _service.CleanUpAsync();

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == recorded.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CleaningUp_ReplaysNothingForAStartNoTrackerFollowed()
    {
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, started));
        _storedEvents.Add(Recorded(started.AddHours(2)));

        await _service.CleanUpAsync();

        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleaningUp_WithDetectionOff_StillWithdrawsWhatTheRulingNames()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, started));
        _storedEvents.Add(Recorded(started.AddHours(2)));

        var result = await _service.CleanUpAsync();

        result.NearRecorded.Should().Be(1);
    }

    /// <summary>A device that is gone or no longer a CGM keeps no start, and one kept for years has older ones.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeviceThatKeepsNoStarts_LosesThoseOlderThanTheHistoryDepth(bool deleted)
    {
        var old = Now - 3 * SensorSessionInferenceService.HistoryDepth;
        var key = $"{G7.Id:N}:{new DateTimeOffset(old.AddMinutes(30), TimeSpan.Zero).ToUnixTimeMilliseconds()}";
        _storedEvents.Add(Inferred(key, old));

        if (deleted)
            await _service.ForgetDeviceAsync(G7);
        else
            await _service.InferHistoryAsync(new PatientDevice { Id = G7.Id, DeviceCategory = DeviceCategory.GlucoseMeter });

        _events.Verify(e => e.WithdrawBySyncIdentifierAsync(
            DataSources.SensorSessionInference, key, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The next run finds only the start that is left, and the recorded change beside the first would never be offered.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawalThatEndsEarly_IsWholeForEachStart_AndReplaysTheRecordedChangeBesideTheOnesItTook(bool canceled)
    {
        using var request = new CancellationTokenSource();
        var early = Now.AddDays(-30);
        var (first, second) = ($"{G7.Id:N}:1", $"{G7.Id:N}:2");
        _storedEvents.AddRange([Inferred(first, early), Inferred(second, Now.AddDays(-5))]);
        var recorded = Recorded(early.AddMinutes(-20));
        _storedEvents.Add(recorded);
        List<string> withdrawn = [];
        _events
            .Setup(e => e.WithdrawBySyncIdentifierAsync(
                DataSources.SensorSessionInference, It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string key, WriteOrigin _, CancellationToken ct) =>
            {
                if (canceled)
                    await request.CancelAsync();
                else if (key == second)
                    throw new InvalidOperationException("down");
                ct.ThrowIfCancellationRequested();
                withdrawn.Add(key);
                return 1;
            });

        var forget = () => _service.ForgetDeviceAsync(G7, request.Token);

        if (canceled)
            await forget.Should().ThrowAsync<OperationCanceledException>();
        else
            await forget.Should().ThrowAsync<InvalidOperationException>();
        withdrawn.Should().Equal(first);
        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Any(e => e.Id == recorded.Id)),
            It.Is<CancellationToken>(ct => !ct.IsCancellationRequested)), Times.Once);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("dexcom-connector", true)]
    [InlineData("libre-connector", false)]
    public async Task AGapLongerThanTheWarmup_CountsOnlyAWarmingUpReportOfItsOwnSourceOrOfNone(string? source, bool inferred)
    {
        _readings =
        [
            .. Run(Now.AddHours(-40), OldSensorEnds),
            .. Run(OldSensorEnds.AddHours(2), Now),
        ];
        foreach (var reading in _readings)
            reading.DataSource = "dexcom-connector";
        _warmingUp.Add(new WarmingUpReport(OldSensorEnds.AddHours(1.5), source));

        await _service.InferAsync(From, Now);

        if (inferred)
            VerifyStartsWritten(1);
        else
            VerifyNoStartWritten();
    }

    /// <summary>A pass that starts or ends close to the gap still reads the report in it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWarmingUpReportInAGapAtTheEdgeOfThePass_Counts(bool gapAtTheStart)
    {
        var resumed = gapAtTheStart ? OldSensorEnds.AddHours(2) : Now - SensorSessionInference.SettleTime - TimeSpan.FromHours(1);
        var stopped = resumed.AddHours(-2);
        _readings = [.. Run(Now.AddHours(-40), stopped), .. Run(resumed, Now)];
        _warmingUp.Add(new WarmingUpReport(resumed.AddMinutes(-30), null));

        await _service.InferAsync(gapAtTheStart ? stopped : From, Now);

        VerifyStartsWritten(1);
    }

    [Fact]
    public async Task WithTwoCgmsOnDifferentSources_AWarmingUpReportCountsOnlyForTheCgmOfItsSource()
    {
        var libre = new PatientDevice
        {
            Id = OtherDevice,
            DeviceId = Guid.NewGuid(),
            DeviceCategory = DeviceCategory.CGM,
            CatalogId = "libre-3",
            IsCurrent = true,
        };
        _devices = [G7, libre];
        List<SensorGlucose> OnSource(string source)
        {
            var readings = Run(Now.AddHours(-40), OldSensorEnds).Concat(Run(OldSensorEnds.AddHours(2), Now)).ToList();
            foreach (var reading in readings)
                reading.DataSource = source;
            return readings;
        }
        _readings = OnSource("dexcom-connector");
        var libreReadings = OnSource("librelinkup-connector");
        _glucose
            .Setup(g => g.GetAttributedReadingTimesAsync(OtherDevice, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DateTime from, DateTime to, CancellationToken _) =>
                libreReadings.Where(r => r.Timestamp >= from && r.Timestamp <= to).ToList());
        _warmingUp.Add(new WarmingUpReport(OldSensorEnds.AddHours(1.5), "dexcom-connector"));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.PatientDeviceId == G7.Id), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.PatientDeviceId == OtherDevice), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyingDetectionOff_UndoesTheRunAHiddenStartBeganAndOffersTheRecordedChangeAgain()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var started = NewSensorBegins.AddMinutes(-30);
        var start = Inferred(SyncIdentifierOfTheChange, started);
        var recorded = Recorded(started.AddHours(2));
        _storedEvents.AddRange([start, recorded]);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnDeletedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == recorded.Id), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task ApplyingDetectionOff_ReachesAFollowedStartJustOlderThanTheHistoryDepth()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var old = Now - SensorSessionInferenceService.HistoryDepth - TimeSpan.FromHours(1);
        var start = Inferred($"{G7.Id:N}:{new DateTimeOffset(old.AddMinutes(30), TimeSpan.Zero).ToUnixTimeMilliseconds()}", old);
        _storedEvents.Add(start);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnDeletedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ApplyingDetectionOn_PassesOverADeviceWithNoInferredStart()
    {
        _devices = [G7, new PatientDevice { Id = OtherDevice, DeviceCategory = DeviceCategory.CGM, CatalogId = "libre-3" }];
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ApplyingDetectionOff_LeavesTheTrackersAloneForAStartNoRunFollowed()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var started = NewSensorBegins.AddMinutes(-30);
        _storedEvents.AddRange([Inferred(SyncIdentifierOfTheChange, started), Recorded(started.AddHours(2))]);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyingDetectionOn_OffersEachDevicesNewestStartToTheTrackersAgain()
    {
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var older = Inferred(KeyFor(Now.AddHours(-36)), Now.AddHours(-36));
        var newest = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.AddRange([older, newest]);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == newest.Id), It.IsAny<CancellationToken>()), Times.Once);
        _reactor.Verify(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyingDetectionOn_LeavesAStartARunFollowsAlone()
    {
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyingDetectionOn_LeavesAStartAnotherRecordOutranksAlone()
    {
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var started = NewSensorBegins.AddMinutes(-30);
        var start = Inferred(SyncIdentifierOfTheChange, started);
        var survivor = Recorded(started);
        _storedEvents.AddRange([start, survivor]);
        _groups[survivor.Id] = [start.Id];

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleaningUp_MarksTheStartsHiddenExactlyWhenDetectionIsOff(bool detectionOn)
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = detectionOn;

        await _service.CleanUpAsync();

        _events.Verify(e => e.SetInferredSessionStartsHiddenAsync(!detectionOn, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CleaningUp_PutsTheTrackersInStepWhenItHadToRepairTheMark()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _events.Setup(e => e.SetInferredSessionStartsHiddenAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);

        await _service.CleanUpAsync();

        _reactor.Verify(r => r.OnDeletedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ApplyingDetectionOff_UndoesAChainOfInferredRunsBackToTheRecordedChanges()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var recorded = Recorded(Now.AddDays(-20));
        var older = Inferred(KeyFor(Now.AddDays(-12)), Now.AddDays(-12));
        var newer = Inferred(KeyFor(Now.AddDays(-3)), Now.AddDays(-3));
        var passedOver = Recorded(Now.AddDays(-6));
        _storedEvents.AddRange([recorded, older, newer, passedOver]);
        var tracker = new ChainedTracker(recorded, older, newer);

        await NewService(tracker).ApplyDetectionSettingAsync();

        tracker.Runs.Should().Equal(recorded.Id, passedOver.Id);
    }

    [Fact]
    public async Task ApplyingDetectionOff_LeavesTheRecordedChangeAChainReplacedRunning()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var recorded = Recorded(Now.AddDays(-20));
        var older = Inferred(KeyFor(Now.AddDays(-12)), Now.AddDays(-12));
        var newer = Inferred(KeyFor(Now.AddDays(-3)), Now.AddDays(-3));
        _storedEvents.AddRange([recorded, older, newer]);
        var tracker = new ChainedTracker(recorded, older, newer);

        await NewService(tracker).ApplyDetectionSettingAsync();

        tracker.Runs.Should().Equal(recorded.Id);
    }

    [Fact]
    public async Task ALivePassWithDetectionOff_HidesAStartStoredUnmarkedAndUndoesItsRun()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _events.Setup(e => e.SetInferredSessionStartsHiddenAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.SetInferredSessionStartsHiddenAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        _reactor.Verify(r => r.OnDeletedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoStartWritten();
    }

    /// <summary>
    /// A pass that raced the settings write can start a run from a start the write had already marked,
    /// so with detection off every pass undoes what a run still follows, and reads no more when none does.
    /// </summary>
    [Fact]
    public async Task EveryLivePassWithDetectionOff_UndoesARunAHiddenStartLeads()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);
        var following = new HashSet<Guid> { start.Id };
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Where(following.Contains).ToHashSet());
        _reactor
            .Setup(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DeviceEvent> deleted, CancellationToken _) => following.ExceptWith(deleted.Select(e => e.Id)));

        await _service.InferAsync(From, Now);
        await _service.InferAsync(From, Now);
        following.Add(start.Id);
        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _events.Verify(e => e.GetAllCopiesAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        VerifyNoStartWritten();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyingDetection_WithNoInferredStart_ReadsNoRunAndNoOtherEvent(bool enabled)
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = enabled;
        _storedEvents.Add(Recorded(NewSensorBegins));

        await _service.ApplyDetectionSettingAsync();

        _reactor.Verify(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.GetAllCopiesAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ALivePassWithDetectionOn_OffersTheNewestStartAgainOnlyWhenItHadToShowTheStarts(int shown, bool offered)
    {
        GivenNothingFollowed();
        _events.Setup(e => e.SetInferredSessionStartsHiddenAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(shown);
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()),
            offered ? Times.Once() : Times.Never());
    }

    /// <summary>
    /// The write that turned detection on already showed the starts, so the pass changes no mark; the
    /// step the write still owes, lost after its commit or to a replay of it, is what the pass runs.
    /// </summary>
    [Fact]
    public async Task ALivePassWithDetectionOnAndAStepOwed_OffersTheNewestStartAndSettlesTheStep()
    {
        GivenNothingFollowed();
        var older = Inferred(KeyFor(Now.AddDays(-12)), Now.AddDays(-12));
        var newest = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.AddRange([older, newest]);
        _owedStep = Guid.CreateVersion7();

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == newest.Id), It.IsAny<CancellationToken>()), Times.Once);
        _owedStep.Should().BeNull();
    }

    [Fact]
    public async Task ALivePassWithDetectionOnAndNoStepOwed_ReadsNoInferredStart()
    {
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));

        await _service.InferAsync(From, Now);

        _events.Verify(e => e.GetInferredSessionStartsAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AStepThatFails_LeavesTheStepOwedForTheNextPass()
    {
        GivenNothingFollowed();
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);
        var owed = Guid.CreateVersion7();
        _owedStep = owed;
        _duplicates
            .SetupSequence(d => d.GetSurvivorsAsync(RecordType.DeviceEvent, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException())
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<Guid>> { [start.Id] = [] });

        var step = () => _service.ApplyDetectionSettingAsync();
        await step.Should().ThrowAsync<TimeoutException>();
        _owedStep.Should().Be(owed);

        await _service.InferAsync(From, Now);

        _reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == start.Id), It.IsAny<CancellationToken>()), Times.Once);
        _owedStep.Should().BeNull();
    }

    [Fact]
    public async Task AnOwedStepThatKeepsFailing_HoldsUpNoDetectionAndStaysOwed()
    {
        _storedEvents.Add(Inferred(KeyFor(Now.AddDays(-12)), Now.AddDays(-12)));
        var owed = Guid.CreateVersion7();
        _owedStep = owed;
        _reactor
            .Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var pass = () => _service.InferAsync(From, Now);
        await pass.Should().ThrowAsync<TimeoutException>();

        _events.Verify(e => e.CreateAsync(
            It.Is<DeviceEvent>(d => d.SyncIdentifier == SyncIdentifierOfTheChange), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _owedStep.Should().Be(owed);
    }

    [Fact]
    public async Task AnOffStepThatFailsAfterItUndidARun_LeavesAStepOwedWhenDetectionReadsOn()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        _reactor
            .Setup(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _uiSettings.DataQuality.SensorChangeDetection.Enabled = true;
                return Task.FromException(new TimeoutException());
            });

        var step = () => _service.ApplyDetectionSettingAsync();
        await step.Should().ThrowAsync<TimeoutException>();

        _owedStep.Should().NotBeNull();
    }

    /// <summary>
    /// A write turning detection on while the step of the write before it ran leaves a newer step owed,
    /// which the older step does not settle.
    /// </summary>
    [Fact]
    public async Task AnOnStep_SettlesOnlyTheStepOwedWhenItBegan()
    {
        GivenNothingFollowed();
        _storedEvents.Add(Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30)));
        _owedStep = Guid.CreateVersion7();
        var newer = Guid.CreateVersion7();
        _reactor
            .Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _owedStep = newer);

        await _service.ApplyDetectionSettingAsync();

        _owedStep.Should().Be(newer);
    }

    public enum NothingToUndo { NoStart, NoRunFollows, TheDeviceIsGone }

    [Theory]
    [InlineData(NothingToUndo.NoStart)]
    [InlineData(NothingToUndo.NoRunFollows)]
    [InlineData(NothingToUndo.TheDeviceIsGone)]
    public async Task ALivePassWithDetectionOffThatUndoesNoRun_WritesNoSettings(NothingToUndo why)
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        if (why == NothingToUndo.NoRunFollows)
            GivenNothingFollowed();
        if (why == NothingToUndo.TheDeviceIsGone)
            start.PatientDeviceId = Guid.CreateVersion7();
        if (why != NothingToUndo.NoStart)
            _storedEvents.Add(start);

        await _service.InferAsync(From, Now);

        _settings.Verify(s => s.PendSensorDetectionStepIfOnAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The off step read detection off, the on step offered the newest start and settled its step, and
    /// then the off step undid that offer. The next live pass offers it again.
    /// </summary>
    [Fact]
    public async Task AnOffStepThatFinishesAfterTheOnStep_LeavesTheNextPassToOfferTheNewestStart()
    {
        _uiSettings.DataQuality.SensorChangeDetection.Enabled = false;
        var start = Inferred(SyncIdentifierOfTheChange, NewSensorBegins.AddMinutes(-30));
        _storedEvents.Add(start);
        var tracker = new ChainedTracker(start);
        var undo = new Mock<IDeviceEventReactor>();
        undo.Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<Guid> ids, CancellationToken ct) => tracker.GetFollowedAsync(ids, ct));
        undo.Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<DeviceEvent> events, CancellationToken ct) => tracker.OnReplayedAsync(events, ct));
        undo.Setup(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<DeviceEvent> deleted, CancellationToken ct) =>
            {
                _uiSettings.DataQuality.SensorChangeDetection.Enabled = true;
                return tracker.OnDeletedAsync(deleted, ct);
            });
        var service = NewService(undo.Object);

        await service.ApplyDetectionSettingAsync();
        tracker.Running.Should().BeNull();

        await service.InferAsync(From, Now);

        tracker.Running.Should().Be(start.Id);
        _owedStep.Should().BeNull();
    }

    /// <summary>
    /// One tracker whose runs keep the run each replaced, as the tracker trigger does: an undo reopens the
    /// run before, and goes on only while that run's start was deleted too; a replay starts a run from an
    /// event dated after the running one.
    /// </summary>
    private sealed class ChainedTracker(params DeviceEvent[] chain) : IDeviceEventReactor
    {
        private readonly List<DeviceEvent> _runs = [.. chain];

        public IReadOnlyList<Guid> Runs => [.. _runs.Select(e => e.Id)];

        public Guid? Running => _runs.LastOrDefault()?.Id;

        public Task OnCreatedAsync(IReadOnlyList<DeviceEvent> created, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task OnDeletedAsync(IReadOnlyList<DeviceEvent> deleted, CancellationToken ct = default)
        {
            var ids = deleted.Select(e => e.Id).ToHashSet();
            while (_runs.Count > 0 && ids.Contains(_runs[^1].Id))
                _runs.RemoveAt(_runs.Count - 1);
            return Task.CompletedTask;
        }

        public Task OnReplayedAsync(IReadOnlyList<DeviceEvent> events, CancellationToken ct = default)
        {
            foreach (var e in events.OrderBy(e => e.Timestamp))
            {
                if (_runs.Count == 0 || e.Timestamp > _runs[^1].Timestamp)
                    _runs.Add(e);
            }
            return Task.CompletedTask;
        }

        public Task OnRepickedAsync(IReadOnlyList<DeviceEvent> survivors, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlySet<Guid>> GetReactedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default)
            => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<IReadOnlySet<Guid>> GetFollowedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default)
            => Task.FromResult<IReadOnlySet<Guid>>(
                Running is { } running && eventIds.Contains(running) ? new HashSet<Guid> { running } : new HashSet<Guid>());
    }
}
