using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Services.DeviceStatuses;
using Nocturne.API.Tests.Services.Entries;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The recent path a catch-up hands records below its cursor to. It writes what nothing stored holds
/// under the record's id, and writes again one the source changed since it was stored.
/// </summary>
[Trait("Category", "Unit")]
public class RecentGlucoseAndDeviceStatusPublishTests : IDisposable
{
    private const string Source = "nightscout-connector";

    private readonly NocturneDbContext _context;

    public RecentGlucoseAndDeviceStatusPublishTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Entries_nothing_holds_and_entries_the_source_changed_are_written()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync(
            [Sgv("sgv-stored", 1700000000000, 120), Sgv("sgv-deleted", 1700000300000, 125)], Source, WriteOrigin.Live);
        var deleted = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-deleted");
        deleted.DeletedAt = DateTime.UtcNow;
        _context.Entry(deleted).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync(
            [
                Sgv("sgv-stored", 1700000000000, 999),
                Sgv("sgv-deleted", 1700000300000, 125),
                Sgv("sgv-backfilled", 1700000600000, 130),
            ],
            Source, WriteOrigin.Live);

        written.Should().Be(2);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().BeEquivalentTo(["sgv-stored", "sgv-backfilled"]);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-stored").Mgdl.Should().Be(999,
            "the source changed the reading since it was stored");
    }

    [Fact]
    public async Task A_reading_edited_in_nocturne_keeps_the_edit_while_the_source_copy_is_unchanged()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("sgv-edited", 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl = 150;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-edited", 1700000000000, 120)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl.Should().Be(150);

        written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-edited", 1700000000000, 130)], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _context.ChangeTracker.Clear();
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl.Should().Be(130,
            "once the source changes the reading, the source wins");
    }

    [Fact]
    public async Task A_calibration_edited_in_nocturne_keeps_the_edit_while_the_source_copy_is_unchanged()
    {
        static Entry Calibration() => new()
        {
            Id = "cal-edited",
            Type = "cal",
            Mills = 1700000000000,
            Slope = 850,
            Intercept = 32000,
            Scale = 1,
            DataSource = Source,
        };
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Calibration()], Source, WriteOrigin.Live);
        _context.Calibrations.Single(e => e.LegacyId == "cal-edited").Slope = 900;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Calibration()], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.Calibrations.Single(e => e.LegacyId == "cal-edited").Slope.Should().Be(900);
    }

    [Theory]
    [InlineData("Uncertain", null, "Invalid", null)]
    [InlineData(null, "G7:Errors/info2", null, "G7:Errors/info3")]
    [InlineData(null, null, "Invalid", null)]
    [InlineData("Invalid", null, null, null)]
    public async Task A_revised_quality_or_sensor_status_is_written_again(
        string? quality, string? sensorStatus, string? revisedQuality, string? revisedSensorStatus)
    {
        var publisher = RealGlucosePublisher();
        var first = Sgv("sgv-flagged", 1700000000000, 120);
        first.Quality = quality;
        first.SensorStatus = sensorStatus;
        await publisher.PublishEntriesAsync([first], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var unchanged = Sgv("sgv-flagged", 1700000000000, 120);
        unchanged.Quality = quality;
        unchanged.SensorStatus = sensorStatus;
        (await publisher.PublishRecentEntriesAsync([unchanged], Source, WriteOrigin.Live)).Should().Be(0);

        var revised = Sgv("sgv-flagged", 1700000000000, 120);
        revised.Quality = revisedQuality;
        revised.SensorStatus = revisedSensorStatus;
        (await publisher.PublishRecentEntriesAsync([revised], Source, WriteOrigin.Live)).Should().Be(1);

        _context.ChangeTracker.Clear();
        var stored = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-flagged");
        stored.SensorStatus.Should().Be(revisedSensorStatus);
        stored.Quality.Should().Be(revisedQuality);
    }

    [Fact]
    public async Task An_entry_only_another_source_holds_is_not_written()
    {
        var publisher = RealGlucosePublisher();
        var other = Sgv("sgv-shared", 1700000000000, 120);
        other.DataSource = "xdrip";
        await publisher.PublishEntriesAsync([other], "xdrip", WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-shared", 1700000000000, 180)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Single().Mgdl.Should().Be(120);
    }

    [Fact]
    public async Task An_entry_the_user_deleted_stays_deleted_when_the_source_changes_it()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("sgv-deleted", 1700000000000, 120)], Source, WriteOrigin.Live);
        var deleted = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-deleted");
        deleted.DeletedAt = DateTime.UtcNow;
        _context.Entry(deleted).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-deleted", 1700000000000, 180)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_entry_nothing_holds_is_not_written()
    {
        var publisher = RealGlucosePublisher();
        var invalid = Sgv("sgv-invalid", 1700000000000, 120);
        invalid.IsValid = false;

        var written = await publisher.PublishRecentEntriesAsync([invalid], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.IgnoreQueryFilters().Should().BeEmpty();
    }

    private readonly Mock<IDeviceStatusService> _deviceStatuses = new();
    private readonly Mock<IDecomposedDeviceStatusKeys> _statusKeys = new();
    private readonly List<string?> _createdStatuses = [];
    private readonly List<string?> _rewrittenStatuses = [];

    /// <summary>A publisher over a store that holds <paramref name="held"/>, those of this source with their fingerprints.</summary>
    private DevicePublisher StatusPublisher(IEnumerable<string> held, params (string Id, string? Fingerprint)[] stored)
    {
        _deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        _deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>(
                (statuses, _, _, _) => _createdStatuses.AddRange(statuses.Select(ds => ds.Id)))
            .ReturnsAsync([]);
        _deviceStatuses
            .Setup(d => d.RewriteFromUpstreamAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, WriteOrigin, CancellationToken>(
                (statuses, _, _) => _rewrittenStatuses.AddRange(statuses.Select(ds => ds.Id)))
            .Returns(Task.CompletedTask);
        _statusKeys
            .Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(held.ToHashSet(), new HashSet<string>()));
        _statusKeys
            .Setup(k => k.GetFingerprintsFromSourceAsync(Source, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyCollection<string> ids, CancellationToken _) => stored
                .Where(s => ids.Contains(s.Id)).GroupBy(s => s.Id)
                .ToDictionary(g => g.Key, IReadOnlyList<string?> (g) => [.. g.Select(s => s.Fingerprint)]));
        return DevicePublisher(_deviceStatuses.Object, _statusKeys.Object);
    }

    private static DeviceStatus Status(string id, double reservoir = 100, string? identifier = null, bool? isValid = null) => new()
    {
        Id = id,
        Device = "loop://iPhone",
        CreatedAt = "2026-03-01T12:00:00.000Z",
        UpstreamIdentifier = identifier,
        IsValid = isValid,
        Pump = new PumpStatus { Reservoir = reservoir },
    };

    private static string FingerprintOf(DeviceStatus status) => Nocturne.API.Services.ConnectorPublishing.DevicePublisher.UpstreamFingerprint(status);

    [Fact]
    public async Task Device_statuses_nothing_holds_are_created_and_those_the_source_changed_are_rewritten()
    {
        var publisher = StatusPublisher(
            ["ds-same", "ds-changed", "ds-one-row-behind", "ds-theirs"],
            ("ds-same", FingerprintOf(Status("ds-same"))),
            ("ds-changed", FingerprintOf(Status("ds-changed", reservoir: 90))),
            ("ds-one-row-behind", FingerprintOf(Status("x"))), ("ds-one-row-behind", "old"));

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [Status("ds-same"), Status("ds-changed"), Status("ds-one-row-behind"), Status("ds-theirs"), Status("ds-late")],
            Source, WriteOrigin.Live);

        written.Should().Be(3);
        _createdStatuses.Should().Equal("ds-late");
        _rewrittenStatuses.Should().Equal("ds-changed", "ds-one-row-behind");
        _statusKeys.Verify(k => k.StampUnfingerprintedAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A rewrite is several commits, so the snapshots carry the fingerprint only once all of it is written: one that
    /// fails part-way is written again.
    /// </summary>
    [Fact]
    public async Task A_rewritten_device_status_carries_its_fingerprint_only_once_the_rewrite_is_done()
    {
        var publisher = StatusPublisher(["ds"], ("ds", IDecomposedDeviceStatusKeys.WriteUnderWay));
        var fails = true;
        _deviceStatuses
            .Setup(d => d.RewriteFromUpstreamAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<DeviceStatus> statuses, WriteOrigin _, CancellationToken _) =>
            {
                UpstreamFingerprintScope.TryGet(Source, "ds", out var during).Should().BeTrue();
                during.Should().Be(IDecomposedDeviceStatusKeys.WriteUnderWay);
                statuses[0].Pump!.Clock = "changed by the write";
                return fails ? Task.FromException(new DbUpdateException()) : Task.CompletedTask;
            });
        var status = Status("ds");

        (await publisher.PublishRecentDeviceStatusAsync([status], Source, WriteOrigin.Live)).Should().BeNull();
        VerifyNoWriteFinished();

        fails = false;
        (await publisher.PublishRecentDeviceStatusAsync([status], Source, WriteOrigin.Live)).Should().Be(1);
        VerifyFinishedOnce("ds");
    }

    /// <summary>
    /// The first write of a late status is several commits too. One that fails after its snapshots leaves them held
    /// without a fingerprint, and the next sync writes the status whole.
    /// </summary>
    [Fact]
    public async Task Late_device_statuses_carry_their_fingerprints_only_once_all_of_them_are_written()
    {
        var publisher = StatusPublisher([]);
        var fails = true;
        _deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<DeviceStatus> statuses, string? _, WriteOrigin _, CancellationToken _) =>
            {
                foreach (var status in statuses)
                {
                    UpstreamFingerprintScope.TryGet(Source, status.Id!, out var during).Should().BeTrue();
                    during.Should().Be(IDecomposedDeviceStatusKeys.WriteUnderWay);
                    status.Pump!.Clock = "changed by the write";
                }

                return fails ? throw new DbUpdateException() : Task.FromResult<BulkWrite<DeviceStatus>>([]);
            });
        DeviceStatus[] late = [Status("a"), Status("b", reservoir: 90)];

        (await publisher.PublishRecentDeviceStatusAsync(late, Source, WriteOrigin.Live)).Should().BeNull();
        VerifyNoWriteFinished();

        fails = false;
        (await publisher.PublishRecentDeviceStatusAsync([Status("a"), Status("b", reservoir: 90)], Source, WriteOrigin.Live)).Should().Be(2);
        _statusKeys.Verify(k => k.FinishWriteAsync(
            Source,
            It.Is<IReadOnlyDictionary<string, string>>(f => f.Count == 2
                && f["a"] == FingerprintOf(Status("a")) && f["b"] == FingerprintOf(Status("b", 90, null, null))),
            It.IsAny<CancellationToken>()), Times.Once, "one stamp for the batch, not one for each status");
    }

    [Fact]
    public async Task A_late_device_status_whose_stamp_fails_is_offered_again()
    {
        var publisher = StatusPublisher([]);
        _statusKeys.Setup(k => k.FinishWriteAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException());

        (await publisher.PublishRecentDeviceStatusAsync([Status("ds")], Source, WriteOrigin.Live)).Should().BeNull();
    }

    /// <summary>A crawl writes far more statuses, and creates a page that failed again whole, so it needs no second statement.</summary>
    [Fact]
    public async Task A_crawled_device_status_is_stamped_as_it_is_written()
    {
        var publisher = StatusPublisher([]);
        string? during = null;
        _deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => UpstreamFingerprintScope.TryGet(Source, "ds", out during))
            .ReturnsAsync([]);

        (await publisher.PublishDeviceStatusAsync([Status("ds")], Source, WriteOrigin.Live)).Should().BeTrue();

        during.Should().Be(FingerprintOf(Status("ds")));
        VerifyNoWriteFinished();
    }

    private void VerifyNoWriteFinished() => _statusKeys.Verify(k => k.FinishWriteAsync(
        It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);

    private void VerifyFinishedOnce(string id) => _statusKeys.Verify(k => k.FinishWriteAsync(
        Source, It.Is<IReadOnlyDictionary<string, string>>(f => f.Count == 1 && f.ContainsKey(id) && f[id] == FingerprintOf(Status(id))),
        It.IsAny<CancellationToken>()), Times.Once);

    [Fact]
    public async Task A_device_status_stored_without_a_fingerprint_is_stamped_and_not_written()
    {
        var publisher = StatusPublisher(["ds-old"], ("ds-old", null));

        (await publisher.PublishRecentDeviceStatusAsync([Status("ds-old")], Source, WriteOrigin.Live)).Should().Be(0);

        _createdStatuses.Concat(_rewrittenStatuses).Should().BeEmpty();
        _statusKeys.Verify(k => k.StampUnfingerprintedAsync(
            Source, It.Is<IReadOnlyDictionary<string, string>>(f => f["ds-old"] == FingerprintOf(Status("ds-old"))), It.IsAny<CancellationToken>()));
    }

    /// <summary>A create settles a status sent as invalid, which deletes the stored one; a rewrite would store it.</summary>
    [Fact]
    public async Task A_stored_device_status_the_source_marked_invalid_goes_to_the_create_that_deletes_it()
    {
        var publisher = StatusPublisher(["ds"], ("ds", FingerprintOf(Status("ds"))));

        await publisher.PublishRecentDeviceStatusAsync([Status("ds", isValid: false)], Source, WriteOrigin.Live);

        _createdStatuses.Should().Equal("ds");
        _rewrittenStatuses.Should().BeEmpty();
    }

    /// <summary>What Nightscout keeps in a document, and the order of its fields, do not tell of an edit.</summary>
    [Fact]
    public void A_device_status_fingerprint_covers_what_the_uploader_sent_and_nothing_the_server_adds()
    {
        static string Of(string json) => FingerprintOf(System.Text.Json.JsonSerializer.Deserialize<DeviceStatus>(json)!);
        const string Sent = """{"_id":"a","created_at":"2026-03-01T12:00:00Z","device":"x","app":"AAPS","pump":{"reservoir":100,"extended":{"A":1,"B":2}}}""";

        Of("""{"pump":{"extended":{"B":2,"A":1},"reservoir":100},"app":"AAPS","device":"x","created_at":"2026-03-01T12:00:00Z","_id":"b","srvModified":5,"srvCreated":4,"subject":"s","modifiedBy":"m","identifier":"i","isValid":true}""")
            .Should().Be(Of(Sent));
        Of(Sent.Replace("\"B\":2", "\"B\":3")).Should().NotBe(Of(Sent));
        Of(Sent.Replace("AAPS", "Trio")).Should().NotBe(Of(Sent));
        Of(Sent.Replace("12:00:00Z", "12:05:00Z")).Should().NotBe(Of(Sent));
    }

    [Fact]
    public async Task A_delete_takes_only_the_device_statuses_this_source_stored()
    {
        var publisher = StatusPublisher([], ("mine", null), ("mine", "f"));
        _deviceStatuses.Setup(d => d.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await publisher.DeleteDeviceStatusesAsync(Source, new HashSet<string> { "mine", "theirs" })).Should().Be(1);

        _deviceStatuses.Verify(d => d.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _deviceStatuses.Verify(d => d.DeleteDeviceStatusHereAsync("mine", It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Nightscout 15.0.7 and later give a written-back copy a <c>_id</c> of their own, so the copy is
    /// held under the identifier it comes back with, the key write-back sent.
    /// </summary>
    [Fact]
    public async Task A_written_back_entry_is_held_under_the_identifier_it_returns_with()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("dexcom_7f3c2a91", 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        var echo = Sgv("66f0a1b2c3d4e0f6a7b8c9d0", 1700000000000, 120);
        echo.UpstreamIdentifier = "dexcom_7f3c2a91";

        var written = await publisher.PublishRecentEntriesAsync([echo], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().Equal("dexcom_7f3c2a91");
    }

    /// <summary>
    /// Write-back sends a uuid legacy id upstream as its 24-hex prefix, so a copy pulled back with no
    /// identifier names the reading only by that prefix.
    /// </summary>
    [Fact]
    public async Task A_written_back_entry_is_held_under_the_prefix_its_uuid_is_written_back_as()
    {
        var publisher = RealGlucosePublisher();
        var uuid = Guid.Parse("7f3c2a91-4b5d-4e6f-8a9b-0c1d2e3f4a5b");
        await publisher.PublishEntriesAsync([Sgv(uuid.ToString(), 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync(
            [Sgv(MongoObjectId.FromGuid(uuid), 1700000000000, 120)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().Equal(uuid.ToString());
    }

    [Fact]
    public async Task A_written_back_device_status_is_held_under_the_identifier_it_returns_with()
    {
        var publisher = StatusPublisher(["loop_status_42"], ("loop_status_42", "old"));

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [Status("66f0a1b2c3d4e0f6a7b8c9d0", identifier: "loop_status_42"), Status("ds-late")], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _createdStatuses.Should().Equal("ds-late");
        _rewrittenStatuses.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_lookup_that_hits_a_store_failure_writes_nothing_and_reports_the_failure(Exception failure)
    {
        var publisher = StatusPublisher([]);
        _statusKeys
            .Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        (await publisher.PublishRecentDeviceStatusAsync([Status("ds-late")], Source, WriteOrigin.Live)).Should().BeNull();

        _createdStatuses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_status_whose_rewrite_is_refused_does_not_hold_back_the_next_one()
    {
        var publisher = StatusPublisher(["ds-refused", "ds"], ("ds-refused", "old"), ("ds", "old"));
        _deviceStatuses
            .Setup(d => d.RewriteFromUpstreamAsync(
                It.Is<IReadOnlyList<DeviceStatus>>(s => s[0].Id == "ds-refused"), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InputRefusedException(RepresentableInstant.Message));

        (await publisher.PublishRecentDeviceStatusAsync([Status("ds-refused"), Status("ds")], Source, WriteOrigin.Live)).Should().Be(2);

        _rewrittenStatuses.Should().Equal("ds");
        VerifyFinishedOnce("ds");
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_rewrite_that_hits_a_store_failure_reports_the_failure(Exception failure)
    {
        var publisher = StatusPublisher(["ds"], ("ds", "old"));
        _deviceStatuses
            .Setup(d => d.RewriteFromUpstreamAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        (await publisher.PublishRecentDeviceStatusAsync([Status("ds")], Source, WriteOrigin.Live)).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task A_lookup_that_hits_a_defect_propagates_it(Exception defect)
    {
        var publisher = StatusPublisher([]);
        _statusKeys
            .Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => publisher.PublishRecentDeviceStatusAsync([Status("ds-late")], Source, WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        _createdStatuses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_status_that_yields_no_snapshot_is_not_looked_up_or_decomposed()
    {
        var extras = new Mock<IDeviceStatusExtrasRepository>();
        var service = WritingDeviceStatusService.Over(DeviceStatusDecomposerDoubles.Build(extras: extras.Object));

        var written = await DevicePublisher(service, _statusKeys.Object).PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = "ds-xdrip", Mills = 1700000000000, Connect = new { }, XDripJs = new XDripJsStatus() }],
            Source, WriteOrigin.Live);

        written.Should().Be(0);
        extras.VerifyNoOtherCalls();
        _statusKeys.VerifyNoOtherCalls();
    }

    private static Entry Sgv(string id, long mills, double sgv) =>
        new() { Id = id, Type = "sgv", Mills = mills, Sgv = sgv, DataSource = Source };

    private static DevicePublisher DevicePublisher(IDeviceStatusService deviceStatuses, IDecomposedDeviceStatusKeys keys) =>
        new(deviceStatuses, Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(), Mock.Of<IPatientDeviceHistory>(), Mock.Of<IPrimaryCgm>(), new AuditContext(),
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPatientDeviceRepository>(), Mock.Of<IPumpSnapshotRepository>(),
            Mock.Of<IUploaderSnapshotRepository>(), Mock.Of<ITreatmentService>(), keys, TimeProvider.System, new InMemoryConnectorStateStore(), new PublishSkipTally(),
            new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), NullLogger<DevicePublisher>.Instance);

    private GlucosePublisher RealGlucosePublisher()
    {
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext();
        var sensorGlucose = new SensorGlucoseRepository(
            ctxFactory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        var meterGlucose = new MeterGlucoseRepository(ctxFactory, audit, NullLogger<MeterGlucoseRepository>.Instance);
        var calibration = new CalibrationRepository(ctxFactory, audit, NullLogger<CalibrationRepository>.Instance);

        var entryService = WritingEntryService.Over(sensorGlucose, meterGlucose, calibration, audit);

        return new GlucosePublisher(
            entryService, new DecomposedEntryKeys(ctxFactory, TimeProvider.System),
            new WithdrawnReadings(Mock.Of<IDecomposedEntryKeys>(), NullLogger<WithdrawnReadings>.Instance),
            sensorGlucose, meterGlucose, calibration, Mock.Of<IPatientDeviceStamper>(),
            audit, new PublishSkipTally(), new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), TimeProvider.System, Mock.Of<IRejectedUploadRecorder>(), NullLogger<GlucosePublisher>.Instance);
    }
}
