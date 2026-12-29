using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// One physical device change recorded several ways: a connector's inference from a level rise, a
/// vendor event an uploader sends, and a person's entry. They form one duplicate group, whichever
/// arrives first, and the survivor is the person's entry, then the vendor event, then the inference.
/// The inference's readings here are 40 minutes apart, so with two hours of slack each side its span
/// runs from 120 minutes before it to 160 minutes after.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public class InferredDeviceEventDedupTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime InferredAt = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);

    private static readonly DeviceEventType[] InsulinEventTypes =
        [DeviceEventType.ReservoirChange, DeviceEventType.InsulinChange];

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly DuplicateLinker _linker;
    private readonly DeviceEventRepository _events;
    private readonly DuplicateGroupReader _groups;
    private readonly List<(string Reaction, Guid Id)> _reactions = [];
    private readonly List<Guid> _created = [];
    private readonly Mock<IDeviceEventReactor> _reactor = new();

    public InferredDeviceEventDedupTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;

        var dedupContext = _db.CreateContext();
        dedupContext.TenantId = TestTenantId;
        _linker = DeduplicationModules.Linker(dedupContext.AsFactory());

        _reactor.Setup(r => r.OnCreatedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DeviceEvent> events, CancellationToken _) => _created.AddRange(events.Select(e => e.Id)))
            .Returns(Task.CompletedTask);
        _reactor.Setup(r => r.OnDeletedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DeviceEvent> events, CancellationToken _) => _reactions.AddRange(events.Select(e => ("deleted", e.Id))))
            .Returns(Task.CompletedTask);
        _reactor.Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DeviceEvent> events, CancellationToken _) => _reactions.AddRange(events.Select(e => ("replayed", e.Id))))
            .Returns(Task.CompletedTask);

        _factory = new TestNocturneDbContextFactory(_context);
        _events = new DeviceEventRepository(
            _factory, _linker, new TestAuditActor(), NullLogger<DeviceEventRepository>.Instance,
            reactor: _reactor.Object);
        _groups = new DuplicateGroupReader(_factory);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A reservoir rise read at <paramref name="minutesAfter"/>, shown by a reading 40 minutes later.</summary>
    private static DeviceEvent Inferred(DeviceEventType type = DeviceEventType.ReservoirChange, int minutesAfter = 0)
    {
        var at = InferredAt.AddMinutes(minutesAfter);
        return new DeviceEvent
        {
            Timestamp = at,
            EventType = type,
            DataSource = DataSources.CareLinkConnector,
            SyncIdentifier = $"carelink_{type}_{at.ToMills()}",
            IsInferred = true,
            LatestPossibleMills = at.AddMinutes(40).ToMills(),
        };
    }

    private static DeviceEvent Recorded(
        int minutesAfterTheInference, string? source, DeviceEventType type = DeviceEventType.ReservoirChange) =>
        new()
        {
            Timestamp = InferredAt.AddMinutes(minutesAfterTheInference),
            EventType = type,
            DataSource = source,
        };

    private async Task<DeviceEvent> WriteAsync(DeviceEvent deviceEvent) =>
        await _events.CreateAsync(deviceEvent, WriteOrigin.Live);

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> SurvivorsAsync(params DeviceEvent[] events) =>
        await _groups.GetSurvivorsAsync(RecordType.DeviceEvent, [.. events.Select(e => e.Id)]);

    private async Task<IReadOnlyList<DeviceEvent>> LiveAsync(params DeviceEventType[] types) =>
        await _events.GetAllCopiesAsync(InferredAt.AddDays(-7), InferredAt.AddDays(1), types);

    [Theory]
    [InlineData(true, -120, DeviceEventType.InsulinChange)]
    [InlineData(false, -120, DeviceEventType.InsulinChange)]
    [InlineData(true, 20, DeviceEventType.ReservoirChange)]
    [InlineData(false, 20, DeviceEventType.ReservoirChange)]
    [InlineData(true, 160, DeviceEventType.InsulinChange)]
    [InlineData(false, 160, DeviceEventType.ReservoirChange)]
    public async Task AnInferredReservoirChange_AndAPersonsEntryInItsSpan_AreOneChange_AndTheEntrySurvives(
        bool inferenceFirst, int minutesAfter, DeviceEventType entryType)
    {
        var entry = Recorded(minutesAfter, source: null, entryType);
        var inferred = Inferred();

        if (inferenceFirst)
        {
            inferred = await WriteAsync(inferred);
            entry = await WriteAsync(entry);
        }
        else
        {
            entry = await WriteAsync(entry);
            inferred = await WriteAsync(inferred);
        }

        var survivors = await SurvivorsAsync(inferred, entry);
        survivors.Should().ContainSingle().Which.Key.Should().Be(entry.Id);
        survivors[entry.Id].Should().Equal(inferred.Id);
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(entry.Id);
    }

    [Fact]
    public async Task AnInferredChange_AndAnEntryOfIt_WrittenInOneBatch_AreOneChange()
    {
        var written = await _events.BulkCreateAsync([Inferred(), Recorded(20, DataSources.ManualEntry)], WriteOrigin.Live);
        var inferred = written.Single(e => e.IsInferred);
        var entry = written.Single(e => !e.IsInferred);

        (await SurvivorsAsync(inferred, entry)).Keys.Should().Equal(entry.Id);
    }

    [Fact]
    public async Task AnInferredPumpBatteryChange_AndAnEntryOfIt_AreOneChange()
    {
        var inferred = await WriteAsync(Inferred(DeviceEventType.PumpBatteryChange));
        var entry = await WriteAsync(Recorded(90, DataSources.ManualEntry, DeviceEventType.PumpBatteryChange));

        (await SurvivorsAsync(inferred, entry)).Keys.Should().Equal(entry.Id);
        (await _events.GetLatestByEventTypesAsync([DeviceEventType.PumpBatteryChange], null, null))!.Id.Should().Be(entry.Id);
    }

    [Fact]
    public async Task AVendorEventOfAnInferredChange_SurvivesTheInference_ThoughItCameLater()
    {
        var inferred = await WriteAsync(Inferred());
        var vendor = await WriteAsync(Recorded(30, DataSources.GlookoConnector));

        (await SurvivorsAsync(inferred, vendor)).Keys.Should().Equal(vendor.Id);
    }

    [Fact]
    public async Task APersonsEntry_SurvivesTheVendorEventAndTheInferenceOfItsChange()
    {
        var inferred = await WriteAsync(Inferred());
        var vendor = await WriteAsync(Recorded(30, DataSources.GlookoConnector));
        var entry = await WriteAsync(Recorded(35, DataSources.ManualEntry));

        var survivors = await SurvivorsAsync(inferred, vendor, entry);
        survivors.Keys.Should().Equal(entry.Id);
        survivors[entry.Id].Should().BeEquivalentTo([inferred.Id, vendor.Id]);
    }

    [Fact]
    public async Task AnInferredChange_JoinsTheNearestRecordedChangeInItsSpan()
    {
        var vendor = await WriteAsync(Recorded(-100, DataSources.GlookoConnector));
        var entry = await WriteAsync(Recorded(30, DataSources.ManualEntry));
        var inferred = await WriteAsync(Inferred());

        var survivors = await SurvivorsAsync(vendor, entry, inferred);
        survivors.Keys.Should().BeEquivalentTo([vendor.Id, entry.Id]);
        survivors[entry.Id].Should().Equal(inferred.Id);
    }

    [Fact]
    public async Task AnInferredChange_DoesNotJoinADeletedEntry()
    {
        var entry = await WriteAsync(Recorded(20, DataSources.ManualEntry));
        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);

        var inferred = await WriteAsync(Inferred());

        (await SurvivorsAsync(inferred)).Keys.Should().Equal(inferred.Id);
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(inferred.Id);
    }

    /// <summary>A reservoir topped up twice: each rise is its own change, though both spans hold the entry.</summary>
    [Fact]
    public async Task TwoLevelRisesAroundOneEntry_StayTwoChanges()
    {
        var first = await WriteAsync(Inferred(minutesAfter: -60));
        var entry = await WriteAsync(Recorded(0, source: null));
        var second = await WriteAsync(Inferred(minutesAfter: 60));

        var survivors = await SurvivorsAsync(first, entry, second);
        survivors.Keys.Should().BeEquivalentTo([entry.Id, second.Id]);
        survivors[entry.Id].Should().Equal(first.Id);
    }

    /// <summary>A person fills the reservoir twice within the hour, between two rises two hours apart.</summary>
    [Fact]
    public async Task AnEntryWhoseNearestInferredChangeIsTaken_JoinsTheNextOneInItsSpan()
    {
        var first = await WriteAsync(Inferred());
        var second = await WriteAsync(Inferred(minutesAfter: 120));
        var firstEntry = await WriteAsync(Recorded(10, DataSources.ManualEntry));
        var secondEntry = await WriteAsync(Recorded(50, DataSources.ManualEntry));

        var survivors = await SurvivorsAsync(first, second, firstEntry, secondEntry);
        survivors.Keys.Should().BeEquivalentTo([firstEntry.Id, secondEntry.Id]);
        survivors[firstEntry.Id].Should().Equal(first.Id);
        survivors[secondEntry.Id].Should().Equal(second.Id);
    }

    [Theory]
    [InlineData(-121)]
    [InlineData(161)]
    public async Task AnEntryOutsideTheInferencesSpan_IsAnotherChange(int minutesAfter)
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(minutesAfter, source: null));

        (await SurvivorsAsync(inferred, entry)).Keys.Should().BeEquivalentTo([inferred.Id, entry.Id]);
    }

    [Fact]
    public async Task AnEntryOfAnotherKind_IsAnotherChange()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(10, source: null, DeviceEventType.SiteChange));

        (await SurvivorsAsync(inferred, entry)).Keys.Should().BeEquivalentTo([inferred.Id, entry.Id]);
    }

    [Fact]
    public async Task TwoRecordedEvents_KeepTheTenMinuteMatch()
    {
        var vendor = await WriteAsync(Recorded(0, DataSources.GlookoConnector));
        var entry = await WriteAsync(Recorded(11, DataSources.ManualEntry));

        (await SurvivorsAsync(vendor, entry)).Keys.Should().BeEquivalentTo([vendor.Id, entry.Id]);
    }

    /// <summary>
    /// Copies of a change the precedence does not cover rank alike, so a later-arriving copy dated
    /// earlier does not take the group from the copy that started the tracker run.
    /// </summary>
    [Fact]
    public async Task ASiteChangeCopyDatedEarlier_DoesNotTakeTheGroupFromTheFirstCopy()
    {
        var first = await WriteAsync(Recorded(0, DataSources.MyLifeConnector, DeviceEventType.SiteChange));
        var earlier = await WriteAsync(new DeviceEvent
        {
            Timestamp = InferredAt.AddSeconds(-20),
            EventType = DeviceEventType.SiteChange,
            DataSource = DataSources.CareLinkConnector,
        });

        var survivors = await SurvivorsAsync(first, earlier);
        survivors.Keys.Should().Equal(first.Id);
        survivors[first.Id].Should().Equal(earlier.Id);
    }

    /// <summary>Within one precedence, the pump's own record takes the group from a relay's earlier copy.</summary>
    [Fact]
    public async Task ThePumpsOwnSiteChange_TakesTheGroupFromARelaysCopy()
    {
        var relayed = await WriteAsync(Recorded(0, DataSources.GlookoConnector, DeviceEventType.SiteChange));
        var own = await WriteAsync(new DeviceEvent
        {
            Timestamp = InferredAt.AddSeconds(-20),
            EventType = DeviceEventType.SiteChange,
            DataSource = DataSources.CareLinkConnector,
        });

        var survivors = await SurvivorsAsync(relayed, own);
        survivors.Keys.Should().Equal(own.Id);
        survivors[own.Id].Should().Equal(relayed.Id);
    }

    [Fact]
    public async Task ASiteChangeCopyDatedEarlier_InTheSameBatch_DoesNotTakeTheGroupFromTheFirstCopy()
    {
        var written = await _events.BulkCreateAsync(
        [
            Recorded(0, DataSources.MyLifeConnector, DeviceEventType.SiteChange),
            new DeviceEvent
            {
                Timestamp = InferredAt.AddSeconds(-20),
                EventType = DeviceEventType.SiteChange,
                DataSource = DataSources.CareLinkConnector,
            },
        ], WriteOrigin.Live);
        var first = written.Single(e => e.DataSource == DataSources.MyLifeConnector);
        var earlier = written.Single(e => e.DataSource == DataSources.CareLinkConnector);

        var survivors = await SurvivorsAsync(first, earlier);
        survivors.Keys.Should().Equal(first.Id);
        survivors[first.Id].Should().Equal(earlier.Id);
    }

    [Fact]
    public async Task DeletingTheSurvivor_ReplaysTheCopyPromotedInItsPlace_AfterUndoingTheSurvivor()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));

        await _events.InvalidateAsync([], [entry.Id], WriteOrigin.Live);

        _reactions.Should().Equal(("deleted", entry.Id), ("replayed", inferred.Id));
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(inferred.Id);
    }

    [Fact]
    public async Task APersonDeletingTheirEntryOfAChange_BringsBackTheInferredCopy_AndReplaysIt()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));

        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);

        _reactions.Should().Equal(("deleted", entry.Id), ("replayed", inferred.Id));
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(inferred.Id);
    }

    /// <summary>
    /// Another source recorded the change too, so it happened as far as that source knows, and the
    /// person's delete says it did not: every copy goes, the inference with them.
    /// </summary>
    [Fact]
    public async Task APersonDeletingTheirEntryOfAChangeAnotherSourceRecorded_DeletesEveryCopy()
    {
        await WriteAsync(Inferred());
        await WriteAsync(Recorded(30, DataSources.GlookoConnector));
        var entry = await WriteAsync(Recorded(35, DataSources.ManualEntry));

        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);

        (await LiveAsync(InsulinEventTypes)).Should().BeEmpty();
        _reactions.Should().NotContain(r => r.Reaction == "replayed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingAnEntryByItsSyncKey_DoesWhatDeletingItByItsIdDoes(bool recordedElsewhere)
    {
        var inferred = await WriteAsync(Inferred());
        if (recordedElsewhere)
            await WriteAsync(Recorded(30, DataSources.GlookoConnector));
        var entry = Recorded(35, DataSources.ManualEntry);
        entry.SyncIdentifier = "entry-1";
        entry = await WriteAsync(entry);

        await _events.DeleteBySyncIdentifierAsync(DataSources.ManualEntry, "entry-1", WriteOrigin.Live);

        (await LiveAsync(InsulinEventTypes)).Select(e => e.Id).Should().Equal(recordedElsewhere ? [] : [inferred.Id]);
        _reactions.Where(r => r.Reaction == "replayed").Select(r => r.Id)
            .Should().Equal(recordedElsewhere ? [] : [inferred.Id]);
    }

    [Fact]
    public async Task ARecordThatTakesThePlaceOfTwoEntries_DecidesEachChangeByItsOwnCopies()
    {
        DeviceEvent Entry(string legacyId, int minutesAfter)
        {
            var entry = Recorded(minutesAfter, source: null);
            entry.LegacyId = legacyId;
            return entry;
        }
        var inferred = await WriteAsync(Inferred());
        await WriteAsync(Entry("entry-1", 20));
        await WriteAsync(Inferred(minutesAfter: 1440));
        await WriteAsync(Recorded(1460, DataSources.GlookoConnector));
        await WriteAsync(Entry("entry-2", 1465));

        await _events.BulkUpsertReplacingAsync(
            [new DeviceEvent { Timestamp = InferredAt.AddDays(3), EventType = DeviceEventType.SiteChange, LegacyId = "other" }],
            [new ReplacedRecords(["entry-1", "entry-2"], "treatment_reclassified", WithCopies: true, AsWriter: false, Kept: [])],
            WriteOrigin.Live);

        (await _events.GetAllCopiesAsync(InferredAt.AddDays(-1), InferredAt.AddDays(2), InsulinEventTypes))
            .Select(e => e.Id).Should().Equal(inferred.Id);
    }

    [Fact]
    public async Task ARecordThatTakesThePlaceOfAnEntryAndASiteChange_LeavesOnlyTheInferredCopyOfTheEntry()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = Recorded(20, source: null);
        entry.LegacyId = "entry-1";
        await WriteAsync(entry);
        var site = Recorded(0, DataSources.AndroidAps, DeviceEventType.SiteChange);
        site.LegacyId = "site-1";
        await WriteAsync(site);
        await WriteAsync(Recorded(0, DataSources.GlookoConnector, DeviceEventType.SiteChange));

        await _events.BulkUpsertReplacingAsync(
            [new DeviceEvent { Timestamp = InferredAt.AddDays(3), EventType = DeviceEventType.SensorStart, LegacyId = "other" }],
            [new ReplacedRecords(["entry-1", "site-1"], "treatment_reclassified", WithCopies: true, AsWriter: false, Kept: [])],
            WriteOrigin.Live);

        (await LiveAsync([.. InsulinEventTypes, DeviceEventType.SiteChange])).Select(e => e.Id).Should().Equal(inferred.Id);
    }

    [Fact]
    public async Task RestoringAPersonsDeletedEntry_TakesTheChangeBackFromTheInferredCopy()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));
        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);
        _created.Clear();

        await _events.RestoreAsync(entry.Id, WriteOrigin.Live);

        var survivors = await SurvivorsAsync(inferred, entry);
        survivors.Keys.Should().Equal(entry.Id);
        survivors[entry.Id].Should().Equal(inferred.Id);
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(entry.Id);
        _created.Should().Equal(entry.Id);
    }

    [Fact]
    public async Task RestoringASiteChange_KeepsTheCopyThatWasItsSurvivor()
    {
        var first = await WriteAsync(Recorded(0, DataSources.MyLifeConnector, DeviceEventType.SiteChange));
        var earlier = await WriteAsync(new DeviceEvent
        {
            Timestamp = InferredAt.AddSeconds(-20),
            EventType = DeviceEventType.SiteChange,
            DataSource = DataSources.CareLinkConnector,
        });
        await _events.DeleteAsync(first.Id, WriteOrigin.Live);

        await _events.RestoreAsync(first.Id, WriteOrigin.Live);

        (await SurvivorsAsync(first, earlier)).Keys.Should().Equal(first.Id);
    }

    [Fact]
    public async Task DeletingTheInferredCopy_DeletesItAlone()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));

        await _events.DeleteAsync(inferred.Id, WriteOrigin.Live);

        (await LiveAsync(InsulinEventTypes)).Select(e => e.Id).Should().Equal(entry.Id);
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(entry.Id);
        _reactions.Should().Equal(("deleted", inferred.Id));
    }

    [Fact]
    public async Task DeletingASiteChange_DeletesEveryCopyOfIt()
    {
        var first = await WriteAsync(Recorded(0, DataSources.GlookoConnector, DeviceEventType.SiteChange));
        await WriteAsync(Recorded(0, DataSources.CareLinkConnector, DeviceEventType.SiteChange));

        await _events.DeleteAsync(first.Id, WriteOrigin.Live);

        (await LiveAsync(DeviceEventType.SiteChange)).Should().BeEmpty();
        _reactions.Should().NotContain(r => r.Reaction == "replayed");
    }

    [Fact]
    public async Task ADeleteThatPromotesNothing_ReplaysNothing()
    {
        var entry = await WriteAsync(Recorded(0, DataSources.ManualEntry));

        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);

        _reactions.Should().Equal(("deleted", entry.Id));
        _reactor.Verify(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ABackfillDelete_ReplaysNothing()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));

        await _events.InvalidateAsync([], [entry.Id], WriteOrigin.Backfill);

        _reactions.Should().BeEmpty();
        (await _events.GetLatestByEventTypesAsync(InsulinEventTypes, null, null))!.Id.Should().Be(inferred.Id);
    }

    [Fact]
    public async Task AFailedReplay_StillDeletes()
    {
        _reactor.Setup(r => r.OnReplayedAsync(It.IsAny<IReadOnlyList<DeviceEvent>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("tracker store unavailable"));
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, source: null));

        await _events.DeleteAsync(entry.Id, WriteOrigin.Live);

        (await LiveAsync(InsulinEventTypes)).Select(e => e.Id).Should().Equal(inferred.Id);
    }

    private static DeviceEvent InferredSensorStart(bool flagged = true, Guid? patientDeviceId = null) => new()
    {
        Timestamp = InferredAt,
        EventType = DeviceEventType.SensorStart,
        DataSource = DataSources.SensorSessionInference,
        SyncIdentifier = $"inferred_{InferredAt.ToMills()}",
        IsInferred = flagged,
        PatientDeviceId = patientDeviceId,
    };

    private static DeviceEvent SensorStart(int secondsAfterTheInference, string source, Guid? patientDeviceId = null) => new()
    {
        Timestamp = InferredAt.AddSeconds(secondsAfterTheInference),
        EventType = DeviceEventType.SensorStart,
        DataSource = source,
        PatientDeviceId = patientDeviceId,
    };

    [Fact]
    public async Task AnInferredSensorStart_LosesToAnEntryOfItThatMatchesAsAnyCopyDoes()
    {
        var inferred = await WriteAsync(InferredSensorStart());
        var entry = await WriteAsync(SensorStart(10, DataSources.ManualEntry));

        (await SurvivorsAsync(inferred, entry)).Keys.Should().Equal(entry.Id);
    }

    [Fact]
    public async Task AnInferredSensorStart_GainsNoSpan()
    {
        var inferred = await WriteAsync(InferredSensorStart());
        var entry = await WriteAsync(SensorStart(40 * 60, DataSources.ManualEntry));

        (await SurvivorsAsync(inferred, entry)).Keys.Should().BeEquivalentTo([inferred.Id, entry.Id]);
    }

    /// <summary>A sensor start inferred before the flag was stored is still inferred, by its source.</summary>
    [Fact]
    public async Task AnInferredSensorStartWithoutTheFlag_StillReadsAndRanksAsInferred()
    {
        var inferred = await WriteAsync(InferredSensorStart(flagged: false));
        var vendor = await WriteAsync(SensorStart(10, DataSources.XDrip));

        (await SurvivorsAsync(inferred, vendor)).Keys.Should().Equal(vendor.Id);
        (await LiveAsync(DeviceEventType.SensorStart)).Single(e => e.Id == inferred.Id).IsInferred.Should().BeTrue();
    }

    /// <summary>
    /// The inferred copy names the sensor and the person's entry of the change does not, so a read
    /// scoped to the sensor finds the change through its survivor.
    /// </summary>
    private async Task<Guid> SensorAsync()
    {
        var sensor = Guid.NewGuid();
        _context.PatientDevices.Add(new PatientDeviceEntity
        {
            Id = sensor,
            TenantId = TestTenantId,
            DeviceCategory = "cgm",
            Manufacturer = "Dexcom",
            Model = "G7",
        });
        await _context.SaveChangesAsync();
        return sensor;
    }

    [Fact]
    public async Task AReadScopedToADevice_FindsAChangeWhoseSurvivorNamesNoDevice()
    {
        var sensor = await SensorAsync();
        await WriteAsync(new DeviceEvent
        {
            Timestamp = InferredAt.AddDays(-10),
            EventType = DeviceEventType.SensorStart,
            DataSource = DataSources.XDrip,
            PatientDeviceId = sensor,
        });
        await WriteAsync(InferredSensorStart(patientDeviceId: sensor));
        var entry = await WriteAsync(SensorStart(10, DataSources.ManualEntry));

        (await _events.GetLatestByEventTypesAsync([DeviceEventType.SensorStart], sensor, null))!.Id.Should().Be(entry.Id);
    }

    [Fact]
    public async Task AReadScopedToADevice_PassesOverTheSurvivorsOfChangesTheDeviceHasNoCopyOf()
    {
        var sensor = await SensorAsync();
        var onTheSensor = await WriteAsync(InferredSensorStart(patientDeviceId: sensor));
        await WriteAsync(SensorStart(24 * 60 * 60, DataSources.ManualEntry));

        (await _events.GetLatestByEventTypesAsync([DeviceEventType.SensorStart], sensor, null))!.Id.Should().Be(onTheSensor.Id);
    }

    [Fact]
    public async Task ACountOfChangesSinceATime_CountsEachChangeOnce()
    {
        await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, DataSources.ManualEntry));
        await WriteAsync(Recorded(30, DataSources.ManualEntry, DeviceEventType.SiteChange));
        await WriteAsync(Recorded(-24 * 60, DataSources.ManualEntry));

        (await _events.CountByEventTypesSinceAsync(InsulinEventTypes, entry.Timestamp)).Should().Be(1);
    }

    [Fact]
    public async Task TheLatestOfAKind_IsTheSurvivorOfAChangeAnInferenceOfThatKindIsACopyOf()
    {
        var older = await WriteAsync(Recorded(-3 * 24 * 60, DataSources.ManualEntry));
        await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(20, DataSources.ManualEntry, DeviceEventType.InsulinChange));

        (await _events.GetLatestByEventTypeAsync(DeviceEventType.ReservoirChange, asOf: null))!.Id.Should().Be(entry.Id);
        (await _events.GetLatestOfAnyTypeAsync([DeviceEventType.ReservoirChange], asOf: null))!.Id.Should().Be(entry.Id);
        (await _events.GetLatestByEventTypeAsync(DeviceEventType.ReservoirChange, asOf: InferredAt.AddMinutes(-1)))!.Id
            .Should().Be(older.Id);
    }

    [Fact]
    public async Task TheLatestOfAKindAsOfATime_IsNotASurvivorAfterThatTime()
    {
        var older = await WriteAsync(Recorded(-3 * 24 * 60, DataSources.ManualEntry));
        await WriteAsync(Inferred());
        await WriteAsync(Recorded(20, DataSources.ManualEntry, DeviceEventType.InsulinChange));
        var between = InferredAt.AddMinutes(10);

        (await _events.GetLatestByEventTypeAsync(DeviceEventType.ReservoirChange, between))!.Id.Should().Be(older.Id);
        (await _events.GetLatestOfAnyTypeAsync([DeviceEventType.ReservoirChange], between))!.Id.Should().Be(older.Id);
    }

    [Fact]
    public async Task ACountOfChangesSinceATime_LeavesOutAChangeWhoseSurvivorIsBeforeThatTime()
    {
        var inferred = await WriteAsync(Inferred());
        var entry = await WriteAsync(Recorded(-10, DataSources.ManualEntry, DeviceEventType.InsulinChange));
        (await SurvivorsAsync(inferred, entry)).Keys.Should().Equal(entry.Id);
        await WriteAsync(Recorded(3 * 24 * 60, DataSources.ManualEntry));

        (await _events.CountByEventTypesSinceAsync(InsulinEventTypes, InferredAt.AddMinutes(-5))).Should().Be(1);
    }
}
