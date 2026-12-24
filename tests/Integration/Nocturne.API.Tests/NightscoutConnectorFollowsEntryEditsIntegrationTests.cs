using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The Nightscout connector, publishing into the real store, following entries the source changes
/// or deletes days after their date. Entries are imported by a ranged sync, a reading from five
/// minutes ago among them, so the open-ended sync after it crawls only the last minutes, and only its
/// hourly full reconcile reads the older ones again.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class NightscoutConnectorFollowsEntryEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "nightscout-connector";
    private const string FullReconcileKey = "EntriesFullReconcile";

    private readonly FakeNightscoutEntries _upstream = new();
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly RecordLookups _lookups = new();
    private readonly DateTimeOffset _old = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-Random.Shared.Next(0, 600));
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = $"https://{Guid.NewGuid():N}.nightscout.example",
        ApiSecret = "integration-secret-0001",
    };

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:nightscout-follows-entry-edits");

    private async Task<SyncResult> SyncAsync(SyncRequest request)
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_state);

        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        var connector = new NightscoutConnectorService(
            new HttpClient(_upstream),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            _lookups,
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        return await connector.SyncDataAsync(request, _config, CancellationToken.None);
    }

    private async Task ImportAsync() =>
        (await SyncAsync(new SyncRequest
        {
            From = _old.UtcDateTime.AddHours(-1),
            To = DateTime.UtcNow,
            DataTypes = [SyncDataType.Glucose],
        })).Success.Should().BeTrue();

    /// <summary>An open-ended sync from ten minutes ago; it reconciles 72 hours back unless one did in the last hour.</summary>
    private async Task CatchUpAsync() =>
        (await SyncAsync(new SyncRequest { From = DateTime.UtcNow.AddMinutes(-10), DataTypes = [SyncDataType.Glucose] }))
        .Success.Should().BeTrue();

    /// <summary>Seeds the old reading under test and a reading from five minutes ago, and imports both.</summary>
    private async Task<string> ImportOldReadingAsync(Action<JsonObject>? fill = null)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, _old, fill ?? Sgv(120));
        _upstream.Add(MongoObjectId.NewObjectId(), DateTimeOffset.UtcNow.AddMinutes(-5), Sgv(110));
        await ImportAsync();
        return id;
    }

    private static Action<JsonObject> Sgv(double sgv) => e =>
    {
        e["type"] = "sgv";
        e["sgv"] = sgv;
        e["direction"] = "Flat";
        e["device"] = "xDrip-DexcomG6";
    };

    private async Task<double?> StoredMgdlAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.SensorGlucose.Where(e => e.LegacyId == id && e.DataSource == Source)
            .Select(e => (double?)e.Mgdl).SingleOrDefaultAsync();
    }

    [Fact]
    public async Task An_entry_deleted_upstream_two_days_after_its_date_is_deleted()
    {
        var id = await ImportOldReadingAsync();
        (await StoredMgdlAsync(id)).Should().Be(120);

        _upstream.Remove(id);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
        _upstream.IdReads.Should().Contain(read => read.EndsWith($"find[_id]={id}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_meter_reading_deleted_upstream_is_deleted()
    {
        var id = await ImportOldReadingAsync(e =>
        {
            e["type"] = "mbg";
            e["mbg"] = 140;
            e["device"] = "Contour";
        });
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.MeterGlucose.AnyAsync(e => e.LegacyId == id)).Should().BeTrue();

        _upstream.Remove(id);
        await CatchUpAsync();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.MeterGlucose.AnyAsync(e => e.LegacyId == id)).Should().BeFalse();
    }

    /// <summary>
    /// The entry was dated two days ago and is now dated ten: outside the 72 hours the full reconcile reads. The row keeps
    /// its id, so nothing of the entry is left at its old time.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task An_entry_moved_out_of_the_window_keeps_its_row_and_takes_its_new_time(string type)
    {
        var id = await ImportOldReadingAsync(e =>
        {
            e["type"] = type;
            e["device"] = "synthetic-uploader";
            if (type != "cal")
            {
                e[type] = 140;
                return;
            }

            e["slope"] = 850;
            e["intercept"] = 32000;
            e["scale"] = 1;
        });
        var before = (await StoredRowsAsync(type, id)).Should().ContainSingle().Which;
        before.Timestamp.Should().BeCloseTo(_old.UtcDateTime, TimeSpan.FromMilliseconds(1));

        var moved = _old.AddDays(-8);
        _upstream.Edit(id, e =>
        {
            e["date"] = moved.ToUnixTimeMilliseconds();
            e["dateString"] = moved.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        });
        await CatchUpAsync();

        var after = (await StoredRowsAsync(type, id)).Should().ContainSingle().Which;
        after.Id.Should().Be(before.Id);
        after.Timestamp.Should().BeCloseTo(moved.UtcDateTime, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// A corrected clock moves more readings than a sync may delete. This source finds an entry by one id at a time, so
    /// the oldest ten move first and the next full check goes on with the rest.
    /// </summary>
    [Fact]
    public async Task Many_entries_moved_out_of_the_window_keep_their_rows_and_take_their_new_time_over_two_syncs()
    {
        var times = Enumerable.Range(0, 12).ToDictionary(_ => MongoObjectId.NewObjectId(), i => _old.AddMinutes(5 * (i + 1)));
        foreach (var (id, at) in times)
            _upstream.Add(id, at, Sgv(120));
        await ImportOldReadingAsync();
        var before = new Dictionary<string, Guid>();
        foreach (var id in times.Keys)
            before[id] = (await StoredRowsAsync("sgv", id)).Should().ContainSingle().Which.Id;

        foreach (var (id, at) in times)
        {
            var moved = at.AddDays(-8);
            _upstream.Edit(id, e =>
            {
                e["date"] = moved.ToUnixTimeMilliseconds();
                e["dateString"] = moved.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            });
        }

        foreach (var expected in new[] { 10, 12 })
        {
            _state.Resume.Remove(FullReconcileKey);
            await CatchUpAsync();

            var atNewTime = 0;
            foreach (var (id, at) in times)
            {
                var row = (await StoredRowsAsync("sgv", id)).Should().ContainSingle().Which;
                row.Id.Should().Be(before[id]);
                if (row.Timestamp < at.UtcDateTime.AddDays(-1))
                    atNewTime++;
            }

            atNewTime.Should().Be(expected);
        }
    }

    private async Task<List<(Guid Id, DateTime Timestamp)>> StoredRowsAsync(string type, string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = type switch
        {
            "sgv" => db.SensorGlucose.Where(e => e.LegacyId == legacyId).Select(e => new { e.Id, e.Timestamp }),
            "mbg" => db.MeterGlucose.Where(e => e.LegacyId == legacyId).Select(e => new { e.Id, e.Timestamp }),
            _ => db.Calibrations.Where(e => e.LegacyId == legacyId).Select(e => new { e.Id, e.Timestamp }),
        };
        return [.. (await rows.ToListAsync()).Select(r => (r.Id, r.Timestamp))];
    }

    [Fact]
    public async Task An_entry_edited_in_place_upstream_is_updated()
    {
        var id = await ImportOldReadingAsync();

        _upstream.Edit(id, e => e["sgv"] = 180);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().Be(180);
        _state.Resume.Should().ContainKey(FullReconcileKey);
    }

    [Fact]
    public async Task An_entry_the_source_marked_invalid_is_deleted()
    {
        var id = await ImportOldReadingAsync();

        _upstream.Edit(id, e => e["isValid"] = false);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task An_entry_the_source_marked_invalid_is_deleted_even_when_its_row_has_no_fingerprint()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: false);

        _upstream.Edit(id, e => e["isValid"] = false);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task An_edit_made_in_nocturne_stays_until_the_source_changes_the_entry()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: true);

        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(150, "the source has not changed the entry since it was stored");

        _upstream.Edit(id, e => e["sgv"] = 200);
        _state.Resume.Remove(FullReconcileKey);
        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(200);
    }

    /// <summary>
    /// A row stored before entries had a fingerprint is taken as matching what the source serves now:
    /// the first reconcile stamps it rather than writing it again, and a later change is followed.
    /// </summary>
    [Fact]
    public async Task A_row_stored_without_a_fingerprint_is_stamped_and_then_follows_the_source()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: false);

        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(150);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.SensorGlucose.Where(e => e.LegacyId == id).Select(e => e.UpstreamFingerprint).SingleAsync())
                .Should().NotBeNull();

        _upstream.Edit(id, e => e["sgv"] = 200);
        _state.Resume.Remove(FullReconcileKey);
        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(200);
    }

    [Fact]
    public async Task Another_uploaders_reading_at_the_same_time_is_left_alone()
    {
        var id = await ImportOldReadingAsync();
        var other = MongoObjectId.NewObjectId();
        (await AuthenticatedClient.PostAsync("/api/v1/entries", new StringContent(
            $$"""[{"_id":"{{other}}","type":"sgv","sgv":99,"date":{{_old.ToUnixTimeMilliseconds()}},"device":"other-uploader"}]""",
            Encoding.UTF8, "application/json"))).IsSuccessStatusCode.Should().BeTrue();

        _upstream.Remove(id);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.AnyAsync(e => e.LegacyId == other)).Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_lookup_deletes_nothing()
    {
        var id = await ImportOldReadingAsync();

        _upstream.Remove(id);
        _upstream.IdReadAnswer = HttpStatusCode.BadGateway;
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().Be(120);
    }

    private async Task SetStoredAsync(string id, double mgdl, bool keepFingerprint)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = db.SensorGlucose.Where(e => e.LegacyId == id && e.DataSource == Source);
        (keepFingerprint
            ? await rows.ExecuteUpdateAsync(s => s.SetProperty(e => e.Mgdl, mgdl))
            : await rows.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Mgdl, mgdl)
                .SetProperty(e => e.UpstreamFingerprint, (string?)null))).Should().Be(1);
    }
}
