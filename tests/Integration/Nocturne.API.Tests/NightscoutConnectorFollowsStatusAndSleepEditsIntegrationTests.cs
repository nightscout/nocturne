using System.Net.Http.Json;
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
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The Nightscout connector, publishing into the real store, following device statuses and sleep activities the
/// source changes or deletes hours after their time. Each is imported by a ranged sync with a newer one beside it,
/// so the open-ended sync after it crawls only the last minutes, and only the reconcile reads the older one again.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class NightscoutConnectorFollowsStatusAndSleepEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "nightscout-connector";

    private readonly InMemoryConnectorStateStore _state = new();
    private readonly RecordLookups _lookups = new();
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeMilliseconds(
        DateTimeOffset.UtcNow.AddHours(-5).AddMinutes(-Random.Shared.Next(0, 120)).ToUnixTimeMilliseconds());
    private readonly string _device = $"loop://{Guid.NewGuid():N}";
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = $"https://{Guid.NewGuid():N}.nightscout.example",
        ApiSecret = "integration-secret-0001",
    };

    private async Task SyncAsync(FakeNightscoutTreatments upstream, SyncRequest request)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:nightscout-follows-status-edits");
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
            new HttpClient(upstream), Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), registration.Object, _lookups,
            SettableTenantAccessor.Resolved(), TimeProvider.System, publisher.Object);
        (await connector.SyncDataAsync(request, _config, CancellationToken.None)).Success.Should().BeTrue();
    }

    private Task ImportAsync(FakeNightscoutTreatments upstream, SyncDataType type) =>
        SyncAsync(upstream, new SyncRequest { From = _at.UtcDateTime.AddHours(-1), To = DateTime.UtcNow, DataTypes = [type] });

    private Task CatchUpAsync(FakeNightscoutTreatments upstream, SyncDataType type) =>
        SyncAsync(upstream, new SyncRequest { From = DateTime.UtcNow.AddMinutes(-10), DataTypes = [type] });

    private async Task<T> ReadAsync<T>(Func<NocturneDbContext, Task<T>> read)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await read(db);
    }

    /// <summary>
    /// A document the source serves with a <c>secret</c> and a <c>token</c> is stored without them, and one pulled again
    /// unchanged is not taken for edited at the source: an edit made in Nocturne stays.
    /// </summary>
    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("activity")]
    public async Task A_document_with_credentials_is_stored_without_them_and_its_next_pull_keeps_an_edit(string collection)
    {
        var type = collection switch { "treatments" => SyncDataType.CarbIntake, "devicestatus" => SyncDataType.DeviceStatus, _ => SyncDataType.Activity };
        var upstream = new FakeNightscoutTreatments("15.0.8", collection);
        var marker = $"hidden{Guid.NewGuid():N}";
        void Fill(JsonObject d)
        {
            if (collection == "devicestatus")
                Status(d);
            else
                (d["eventType"], d["carbs"], d["type"], d["duration"]) = ("Carb Correction", 12, "exercise", 30);
            (d["secret"], d["token"], d["otherField"]) = (marker, marker, "kept");
        }

        var id = MongoObjectId.NewObjectId();
        upstream.Add(id, _at, Fill);
        upstream.Add(MongoObjectId.NewObjectId(), DateTimeOffset.UtcNow.AddMinutes(-5), Fill);
        await ImportAsync(upstream, type);

        var kept = await ReadAsync(async db => collection switch
        {
            "treatments" => (await db.CarbIntakes.SingleAsync(c => c.LegacyId == id)).AdditionalPropertiesJson,
            "devicestatus" => (await db.DeviceStatusExtras.Where(e => db.PumpSnapshots.Any(p => p.LegacyId == id && p.CorrelationId == e.CorrelationId)).SingleAsync()).ExtrasJson,
            _ => (await db.StateSpans.SingleAsync(s => s.LegacyId == id)).MetadataJson,
        });
        kept.Should().Contain("otherField").And.NotContain(marker);

        var end = _at.UtcDateTime.AddMinutes(77);
        (await ReadAsync(db => collection switch
        {
            "treatments" => db.CarbIntakes.Where(c => c.LegacyId == id).ExecuteUpdateAsync(c => c.SetProperty(e => e.Carbs, 42d)),
            "devicestatus" => db.PumpSnapshots.Where(p => p.LegacyId == id).ExecuteUpdateAsync(p => p.SetProperty(e => e.Reservoir, 42d)),
            _ => db.StateSpans.Where(s => s.LegacyId == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.EndTimestamp, end)),
        })).Should().Be(1);
        await CatchUpAsync(upstream, type);
        (await ReadAsync(db => collection switch
        {
            "treatments" => db.CarbIntakes.AnyAsync(c => c.LegacyId == id && c.Carbs == 42),
            "devicestatus" => db.PumpSnapshots.AnyAsync(p => p.LegacyId == id && p.Reservoir == 42),
            _ => db.StateSpans.AnyAsync(s => s.LegacyId == id && s.EndTimestamp == end),
        })).Should().BeTrue();
    }

    #region Device statuses

    private readonly FakeNightscoutTreatments _statuses = new("15.0.8", "devicestatus");

    private void Status(JsonObject d)
    {
        d["device"] = _device;
        d["pump"] = new JsonObject { ["reservoir"] = 100, ["clock"] = _at.ToString("o") };
        d["uploader"] = new JsonObject { ["battery"] = 80 };
        d["radioAdapter"] = new JsonObject { ["hardware"] = "synthetic" };
    }

    private async Task<string> ImportStatusAsync()
    {
        var id = MongoObjectId.NewObjectId();
        _statuses.Add(id, _at, Status);
        _statuses.Add(MongoObjectId.NewObjectId(), DateTimeOffset.UtcNow.AddMinutes(-5), Status);
        await ImportAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.DataSource.Should().Be(Source);
        return id;
    }

    private Task<PumpSnapshotEntity?> PumpAsync(string id) =>
        ReadAsync(db => db.PumpSnapshots.AsNoTracking().SingleOrDefaultAsync(p => p.LegacyId == id));

    private Task<bool> HasUploaderAsync(string id) => ReadAsync(db => db.UploaderSnapshots.AnyAsync(u => u.LegacyId == id));

    [Fact]
    public async Task A_device_status_edited_upstream_is_replaced_whole_on_its_own_row()
    {
        var id = await ImportStatusAsync();
        var before = (await PumpAsync(id))!;
        (await HasUploaderAsync(id)).Should().BeTrue();

        _statuses.Edit(id, d =>
        {
            d["pump"]!["reservoir"] = 60;
            d.Remove("uploader");
        });
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);

        var after = (await PumpAsync(id))!;
        (after.Id, after.Reservoir, after.DataSource).Should().Be((before.Id, 60d, Source));
        after.UpstreamFingerprint.Should().NotBeNull().And.NotBe(before.UpstreamFingerprint)
            .And.NotBe(IDecomposedDeviceStatusKeys.WriteUnderWay, "the rewrite is finished");
        (await HasUploaderAsync(id)).Should().BeFalse("the source no longer has that section");
        _statuses.Writes.Should().BeEmpty("a pull is not written back");
    }

    [Fact]
    public async Task The_newest_device_status_edited_upstream_follows_with_its_extras()
    {
        await ImportStatusAsync();
        var newest = _statuses.Documents[^1].Id;
        var before = (await PumpAsync(newest))!;

        _statuses.Edit(newest, d =>
        {
            d["pump"]!["reservoir"] = 60;
            d["radioAdapter"]!["hardware"] = "synthetic-2";
        });
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);

        var after = (await PumpAsync(newest))!;
        (after.Id, after.Reservoir).Should().Be((before.Id, 60d));
        var extras = await ExtrasAsync();
        extras.ExtrasJson.Should().Contain("synthetic-2");

        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await ExtrasAsync()).Id.Should().Be(extras.Id, "a read with no change writes nothing");

        Task<DeviceStatusExtrasEntity> ExtrasAsync() => ReadAsync(db => db.DeviceStatusExtras.AsNoTracking()
            .SingleAsync(e => e.CorrelationId == before.CorrelationId));
    }

    /// <summary>
    /// A late status is read by the reconcile alone. Its first write is finished once its extras are stored too, and
    /// one that stopped after the snapshots is written again.
    /// </summary>
    [Fact]
    public async Task A_late_device_status_whose_write_stopped_after_its_snapshots_is_written_again()
    {
        await ImportStatusAsync();
        var late = MongoObjectId.NewObjectId();
        _statuses.Add(late, _at.AddMinutes(1), Status);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        var written = (await PumpAsync(late))!;
        written.UpstreamFingerprint.Should().NotBeNull().And.NotBe(IDecomposedDeviceStatusKeys.WriteUnderWay);
        (await ExtrasAsync()).Should().BeTrue();

        await ReadAsync(async db =>
        {
            await db.DeviceStatusExtras.Where(e => e.CorrelationId == written.CorrelationId).ExecuteDeleteAsync();
            return await db.PumpSnapshots.Where(p => p.Id == written.Id).ExecuteUpdateAsync(
                p => p.SetProperty(e => e.UpstreamFingerprint, IDecomposedDeviceStatusKeys.WriteUnderWay));
        });
        (await ExtrasAsync()).Should().BeFalse();
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);

        (await ExtrasAsync()).Should().BeTrue();
        (await PumpAsync(late)).Should().Match<PumpSnapshotEntity>(
            p => p.Id == written.Id && p.UpstreamFingerprint == written.UpstreamFingerprint);

        Task<bool> ExtrasAsync() => ReadAsync(db => db.DeviceStatusExtras.AnyAsync(e => e.CorrelationId == written.CorrelationId));
    }

    [Fact]
    public async Task A_device_status_deleted_upstream_is_deleted_with_its_extras_and_can_come_back()
    {
        var id = await ImportStatusAsync();
        var group = (await PumpAsync(id))!.CorrelationId!.Value;
        (await ReadAsync(db => db.DeviceStatusExtras.AnyAsync(e => e.CorrelationId == group))).Should().BeTrue();

        var document = _statuses.Documents.Single(d => d.Id == id);
        _statuses.Remove(id);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);

        (await PumpAsync(id)).Should().BeNull();
        (await HasUploaderAsync(id)).Should().BeFalse();
        (await ReadAsync(db => db.DeviceStatusExtras.AnyAsync(e => e.CorrelationId == group))).Should().BeFalse();
        _statuses.Writes.Should().BeEmpty();

        _statuses.Documents.Add(document);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id)).Should().NotBeNull("the connector's delete is not a person's");
    }

    [Fact]
    public async Task A_device_status_the_source_marked_invalid_is_deleted()
    {
        var id = await ImportStatusAsync();

        _statuses.Edit(id, d => d["isValid"] = false);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);

        (await PumpAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task A_device_status_edited_in_nocturne_stays_until_the_source_changes_it()
    {
        var id = await ImportStatusAsync();
        await ReadAsync(db => db.PumpSnapshots.Where(p => p.LegacyId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Reservoir, 42d)));

        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.Reservoir.Should().Be(42);

        _statuses.Edit(id, d => d["pump"]!["reservoir"] = 60);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.Reservoir.Should().Be(60);
    }

    /// <summary>
    /// Another uploader restates the status through the v1 API, which clears its fingerprint, so the connector takes it
    /// as it stands and follows only what the source changes after that.
    /// </summary>
    [Fact]
    public async Task A_device_status_another_uploader_restated_is_taken_as_the_new_baseline()
    {
        var id = await ImportStatusAsync();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new
        {
            _id = id,
            device = _device,
            created_at = _at.UtcDateTime.ToString("o"),
            pump = new { reservoir = 77 },
            uploader = new { battery = 80 },
        })).IsSuccessStatusCode.Should().BeTrue();
        (await PumpAsync(id))!.UpstreamFingerprint.Should().BeNull();

        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        var taken = (await PumpAsync(id))!;
        (taken.Reservoir, taken.UpstreamFingerprint is null).Should().Be((77d, false));

        _statuses.Edit(id, d => d["pump"]!["reservoir"] = 60);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.Reservoir.Should().Be(60);
    }

    /// <summary>The edit adds a section, whose new row has no fingerprint beside the one of the row the connector wrote.</summary>
    [Fact]
    public async Task A_device_status_a_person_added_a_section_to_keeps_it_until_the_source_changes_it()
    {
        var id = await ImportStatusAsync();
        _statuses.Edit(id, d => d.Remove("uploader"));
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await HasUploaderAsync(id)).Should().BeFalse();
        var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", new
        {
            identifier = id,
            device = _device,
            app = "synthetic",
            date = _at.ToUnixTimeMilliseconds(),
            created_at = _at.UtcDateTime.ToString("o"),
            pump = new { reservoir = 42 },
            uploader = new { battery = 55 },
        });
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());

        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.Reservoir.Should().Be(42);
        (await HasUploaderAsync(id)).Should().BeTrue();

        _statuses.Edit(id, d => d["pump"]!["reservoir"] = 60);
        await CatchUpAsync(_statuses, SyncDataType.DeviceStatus);
        (await PumpAsync(id))!.Reservoir.Should().Be(60);
    }

    #endregion

    #region Sleep sessions

    private readonly FakeNightscoutTreatments _activities = new("15.0.8", "activity");

    private static void Slept(JsonObject a)
    {
        a["type"] = "sleep";
        a["duration"] = 60;
        a["enteredBy"] = "synthetic-uploader";
    }

    private async Task<string> ImportSleepAsync()
    {
        var id = MongoObjectId.NewObjectId();
        _activities.Add(id, _at, Slept);
        _activities.Add(MongoObjectId.NewObjectId(), DateTimeOffset.UtcNow.AddMinutes(-5), a =>
        {
            a["type"] = "exercise";
            a["duration"] = 5;
        });
        await ImportAsync(_activities, SyncDataType.Activity);
        return id;
    }

    private Task<SleepSessionEntity?> SleepAsync(string id) =>
        ReadAsync(db => db.SleepSessions.AsNoTracking().SingleOrDefaultAsync(s => s.OriginalId == id));

    private static double Minutes(SleepSessionEntity session) => (session.EndTime - session.StartTime).TotalMinutes;

    [Fact]
    public async Task A_sleep_activity_edited_upstream_is_updated_on_its_own_row()
    {
        var id = await ImportSleepAsync();
        var before = (await SleepAsync(id))!;
        (before.DataSource, Minutes(before)).Should().Be((Source, 60d));

        _activities.Edit(id, a => a["duration"] = 90);
        await CatchUpAsync(_activities, SyncDataType.Activity);

        var after = (await SleepAsync(id))!;
        (after.Id, after.DataSource, Minutes(after)).Should().Be((before.Id, Source, 90d));
        after.UpstreamFingerprint.Should().NotBeNull().And.NotBe(before.UpstreamFingerprint);
    }

    [Fact]
    public async Task A_sleep_activity_deleted_upstream_is_deleted()
    {
        var id = await ImportSleepAsync();

        _activities.Remove(id);
        await CatchUpAsync(_activities, SyncDataType.Activity);

        (await SleepAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task A_sleep_session_edited_in_nocturne_stays_until_the_source_changes_it()
    {
        var id = await ImportSleepAsync();
        var stored = (await SleepAsync(id))!;
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/sleep/sessions/{stored.Id}", new
        {
            startTime = stored.StartTime,
            endTime = stored.StartTime.AddMinutes(45),
            type = "Overnight",
            detectionMethod = "Manual",
            durationMs = 45 * 60_000,
            totalSleepMs = 45 * 60_000,
        })).IsSuccessStatusCode.Should().BeTrue();
        var edited = (await SleepAsync(id))!;
        (edited.DataSource, edited.UpstreamFingerprint, Minutes(edited)).Should().Be((Source, stored.UpstreamFingerprint, 45d));

        await CatchUpAsync(_activities, SyncDataType.Activity);
        Minutes((await SleepAsync(id))!).Should().Be(45);

        _activities.Edit(id, a => a["duration"] = 90);
        _state.Resume.Remove("ActivityFullReconcile");
        await CatchUpAsync(_activities, SyncDataType.Activity);
        Minutes((await SleepAsync(id))!).Should().Be(90);
    }

    /// <summary>
    /// A person who deletes the connector's data deletes its sleep sessions, which the summary counted. The next import
    /// brings them back only when the person allowed it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_the_connectors_data_takes_its_sleep_sessions(bool allowReimport)
    {
        var id = await ImportSleepAsync();
        var named = await ReadAsync(db => db.SleepSessions.LongCountAsync(s => s.DataSource == Source));
        var unnamed = await AuthenticatedClient.PostAsJsonAsync("/api/v4/sleep/sessions", new
        {
            startTime = _at.UtcDateTime.AddDays(-1),
            endTime = _at.UtcDateTime.AddDays(-1).AddHours(7),
            type = "Overnight",
            detectionMethod = "Manual",
            durationMs = 7 * 3_600_000,
            totalSleepMs = 7 * 3_600_000,
        });
        unnamed.IsSuccessStatusCode.Should().BeTrue(await unnamed.Content.ReadAsStringAsync());
        var others = await ReadAsync(db => db.SleepSessions.CountAsync(s => s.DataSource == null));

        var summary = await AuthenticatedClient.GetFromJsonAsync<JsonObject>("/api/v4/services/connectors/nightscout/data-summary");
        summary!["recordCounts"]!["Sleep"]!.GetValue<long>().Should().Be(named);

        var response = await AuthenticatedClient.DeleteAsync(
            $"/api/v4/services/connectors/nightscout/data?allowReimport={(allowReimport ? "true" : "false")}");
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonObject>())!["deletedCounts"]!["Sleep"]!.GetValue<long>().Should().Be(named);
        (await SleepAsync(id)).Should().BeNull();
        (await ReadAsync(db => db.SleepSessions.CountAsync(s => s.DataSource == null))).Should().Be(others);

        await ImportAsync(_activities, SyncDataType.Activity);
        (await SleepAsync(id) is not null).Should().Be(allowReimport);
    }

    /// <summary>Both connectors that store sleep sessions have a purge for them.</summary>
    [Fact]
    public void Each_connector_that_stores_sleep_sessions_deletes_them_with_its_data()
    {
        using var scope = Fixture.Services.CreateScope();

        scope.ServiceProvider.GetServices<IConnectorDataPurge>().Select(p => p.ConnectorName)
            .Should().Contain(["Nightscout", "NocturneRemote"]);
    }

    /// <summary>A session stored before its row named a connector is no connector's, so the source's delete leaves it.</summary>
    [Fact]
    public async Task A_sleep_session_that_names_no_connector_is_left_as_it_is()
    {
        var id = await ImportSleepAsync();
        await ReadAsync(db => db.SleepSessions.Where(s => s.OriginalId == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.DataSource, (string?)null).SetProperty(e => e.UpstreamFingerprint, (string?)null)));

        _activities.Edit(id, a => a["duration"] = 90);
        await CatchUpAsync(_activities, SyncDataType.Activity);
        Minutes((await SleepAsync(id))!).Should().Be(60);

        _activities.Remove(id);
        await CatchUpAsync(_activities, SyncDataType.Activity);
        (await SleepAsync(id)).Should().NotBeNull();
    }

    /// <summary>Another uploader that sends the session again leaves it the connector's and clears its fingerprint.</summary>
    [Fact]
    public async Task A_sleep_activity_another_uploader_restated_is_taken_as_the_new_baseline()
    {
        var id = await ImportSleepAsync();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/activity", new[]
        {
            new { _id = id, type = "sleep", duration = 30, created_at = _at.UtcDateTime.ToString("o") },
        })).IsSuccessStatusCode.Should().BeTrue();

        var restated = (await SleepAsync(id))!;
        (restated.DataSource, restated.UpstreamFingerprint, Minutes(restated)).Should().Be((Source, null, 30d));
        await CatchUpAsync(_activities, SyncDataType.Activity);
        Minutes((await SleepAsync(id))!).Should().Be(30);
    }

    #endregion
}
