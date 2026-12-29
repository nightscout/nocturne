using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 devicestatus PUT or DELETE acts on the whole stored document, through the real decomposer
/// and repositories, whether or not it was stored with a legacy id: a PUT rewrites each section it
/// carries in place under the status's identifier and removes each one it omits, and a DELETE
/// removes them all.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DeviceStatusV3StoredStatusIntegrationTests : ApiIntegrationTestBase
{
    public DeviceStatusV3StoredStatusIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static string Now(int minutesAgo) =>
        DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    /// <summary>
    /// Snapshots written through v4 carry no legacy id, as connector statuses do. The PUT must find
    /// them by the identifier v3 serves, not insert a second set beside them.
    /// </summary>
    [Fact]
    public async Task Put_on_a_status_stored_without_a_legacy_id_rewrites_it_in_place()
    {
        var client = CreateAuthenticatedClient();
        var device = $"tandem://replace-{Guid.NewGuid():N}";
        var correlationId = Guid.NewGuid();
        var timestamp = Now(5);

        var pumpResponse = await client.PostAsJsonAsync("/api/v4/device-status/pump", new[]
        {
            new
            {
                timestamp, device, correlationId, dataSource = "tandem-connector", syncIdentifier = $"pump-{correlationId}",
                manufacturer = "Tandem", model = "t:slim X2", reservoir = 120.0,
            },
        });
        pumpResponse.StatusCode.Should().Be(HttpStatusCode.Created, await pumpResponse.Content.ReadAsStringAsync());
        var pumpId = Guid.Parse((await ReadJsonAsync(pumpResponse))![0]!["id"]!.GetValue<string>());
        var uploaderResponse = await client.PostAsJsonAsync("/api/v4/device-status/uploader", new[]
        {
            new { timestamp, device, correlationId, battery = 80 },
        });
        uploaderResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var identifier = MongoObjectId.FromGuid(pumpId);
        (await GetV3Async(client, identifier))!["uploader"].Should().NotBeNull();

        var put = await client.PutAsJsonAsync($"/api/v3/devicestatus/{identifier}", new
        {
            app = "t:connect",
            device,
            created_at = timestamp,
            pump = new { manufacturer = "Tandem", model = "t:slim X2", reservoir = 95.0 },
        });

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await ReadJsonAsync(put))!["status"]!.GetValue<int>().Should().Be(200);

        var pumps = await ListV4Async(client, "pump", device);
        pumps.Should().ContainSingle();
        pumps[0]!["id"]!.GetValue<string>().Should().Be(pumpId.ToString());
        pumps[0]!["reservoir"]!.GetValue<double>().Should().Be(95.0);
        pumps[0]!["dataSource"]!.GetValue<string>().Should().Be("tandem-connector");
        (await ListV4Async(client, "uploader", device)).Should().BeEmpty();

        var fetched = await GetV3Async(client, identifier);
        fetched!["identifier"]!.GetValue<string>().Should().Be(identifier);
        fetched["pump"]!["reservoir"]!.GetValue<double>().Should().Be(95.0);
        fetched["uploader"].Should().BeNull();
    }

    /// <summary>
    /// The sections a PUT drops are removed, and a later PUT that brings one back stores it again.
    /// </summary>
    [Fact]
    public async Task Put_drops_the_sections_it_omits_and_a_later_put_restores_them()
    {
        var client = CreateAuthenticatedClient();
        var device = $"openaps://replace-{Guid.NewGuid():N}";
        var id = MongoObjectId.NewObjectId();
        var createdAt = Now(7);

        var post = await client.PostAsJsonAsync("/api/v1/devicestatus", new
        {
            _id = id,
            device,
            created_at = createdAt,
            openaps = new { iob = new { iob = 1.5, time = createdAt } },
            pump = new { reservoir = 50.0, clock = createdAt },
            uploader = new { battery = 70 },
        });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        var stored = await GetV3Async(client, id);
        stored!["openaps"].Should().NotBeNull();
        stored["pump"].Should().NotBeNull();

        var drop = await client.PutAsJsonAsync($"/api/v3/devicestatus/{id}", new
        {
            app = "e2e",
            device,
            created_at = createdAt,
            uploader = new { battery = 42 },
        });
        drop.StatusCode.Should().Be(HttpStatusCode.OK, await drop.Content.ReadAsStringAsync());

        var dropped = await GetV3Async(client, id);
        dropped!["openaps"].Should().BeNull();
        dropped["pump"].Should().BeNull();
        dropped["uploader"]!["battery"]!.GetValue<int>().Should().Be(42);
        (await ListV4Async(client, "pump", device)).Should().BeEmpty();
        (await ListV4Async(client, "aps", device)).Should().BeEmpty();

        var restore = await client.PutAsJsonAsync($"/api/v3/devicestatus/{id}", new
        {
            app = "e2e",
            device,
            created_at = createdAt,
            pump = new { reservoir = 30.0, clock = createdAt },
            uploader = new { battery = 41 },
        });
        restore.StatusCode.Should().Be(HttpStatusCode.OK, await restore.Content.ReadAsStringAsync());

        var restored = await GetV3Async(client, id);
        restored!["identifier"]!.GetValue<string>().Should().Be(id);
        restored["pump"]!["reservoir"]!.GetValue<double>().Should().Be(30.0);
        restored["uploader"]!["battery"]!.GetValue<int>().Should().Be(41);
        (await ListV4Async(client, "pump", device)).Should().ContainSingle();
        (await ListV4Async(client, "uploader", device)).Should().ContainSingle();
    }

    /// <summary>
    /// A user's DELETE removes every snapshot of a status stored without a legacy id, leaving
    /// tombstones that refuse the connector's re-upload and an audit entry per row.
    /// </summary>
    [Fact]
    public async Task Delete_on_a_status_stored_without_a_legacy_id_removes_the_whole_status()
    {
        var client = CreateAuthenticatedClient();
        var device = $"tandem://delete-{Guid.NewGuid():N}";
        var correlationId = Guid.NewGuid();
        var timestamp = Now(9);
        var before = DateTime.UtcNow.AddMinutes(-1);
        var pump = new
        {
            timestamp,
            device,
            correlationId,
            dataSource = "tandem-connector",
            syncIdentifier = $"pump-{correlationId}",
            manufacturer = "Tandem",
            model = "t:slim X2",
            reservoir = 120.0,
        };

        var pumpResponse = await client.PostAsJsonAsync("/api/v4/device-status/pump", new[] { pump });
        pumpResponse.StatusCode.Should().Be(HttpStatusCode.Created, await pumpResponse.Content.ReadAsStringAsync());
        var pumpId = Guid.Parse((await ReadJsonAsync(pumpResponse))![0]!["id"]!.GetValue<string>());
        (await client.PostAsJsonAsync("/api/v4/device-status/uploader", new[]
        {
            new { timestamp, device, correlationId, battery = 80 },
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var identifier = MongoObjectId.FromGuid(pumpId);
        var delete = await client.DeleteAsync($"/api/v3/devicestatus/{identifier}");

        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
        delete.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await delete.Content.ReadAsStringAsync()).Should().Be("{\"status\":200}");
        (await client.GetAsync($"/api/v3/devicestatus/{identifier}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await ListV4Async(client, "pump", device)).Should().BeEmpty();
        (await ListV4Async(client, "uploader", device)).Should().BeEmpty();

        var resync = await client.PostAsJsonAsync("/api/v4/device-status/pump", new[] { pump });
        resync.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ListV4Async(client, "pump", device)).Should().BeEmpty("a user delete holds the connector's sync key");

        var audit = await client.GetAsync(
            $"/api/v4/audit/mutations?from={before:O}&to={DateTime.UtcNow.AddMinutes(1):O}&action=delete&entityId={pumpId}");
        audit.StatusCode.Should().Be(HttpStatusCode.OK, await audit.Content.ReadAsStringAsync());
        (await ReadJsonAsync(audit))!["data"]!.AsArray().Should().ContainSingle();

        (await client.DeleteAsync($"/api/v3/devicestatus/{identifier}")).StatusCode
            .Should().Be(HttpStatusCode.OK, "a repeat delete of a deleted document deletes it again");

        (await client.DeleteAsync($"/api/v3/devicestatus/{identifier}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/v3/devicestatus/{identifier}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/v4/device-status/pump", new[] { pump })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await ListV4Async(client, "pump", device)).Should().BeEmpty("the erasure's block holds the connector's sync key");
    }

    /// <summary>
    /// A plain DELETE keeps the status's snapshot, extras and sensor state report as deleted rows; a
    /// permanent one erases all three.
    /// </summary>
    [Fact]
    public async Task Delete_keeps_the_sensor_state_report_as_deleted_and_a_permanent_delete_erases_it()
    {
        var client = CreateAuthenticatedClient();
        var id = MongoObjectId.NewObjectId();
        var createdAt = Now(6);

        var post = await client.PostAsJsonAsync("/api/v1/devicestatus", new
        {
            _id = id,
            device = $"xdripjs://delete-{Guid.NewGuid():N}",
            created_at = createdAt,
            uploader = new { battery = 70 },
            xdripjs = new { state = 6, stateString = "OK" },
        });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        var correlationId = await WithDbAsync(db => db.UploaderSnapshots.Where(u => u.LegacyId == id).Select(u => u.CorrelationId).SingleAsync());
        correlationId.Should().NotBeNull();
        (await StoredRowsAsync(correlationId!.Value)).Should().Be((Live: 3, Deleted: 0));

        (await client.DeleteAsync($"/api/v3/devicestatus/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredRowsAsync(correlationId.Value)).Should().Be((Live: 0, Deleted: 3));

        (await client.DeleteAsync($"/api/v3/devicestatus/{id}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredRowsAsync(correlationId.Value)).Should().Be((Live: 0, Deleted: 0));
    }

    /// <summary>The snapshot, extras and sensor state rows stored under <paramref name="correlationId"/>.</summary>
    private Task<(int Live, int Deleted)> StoredRowsAsync(Guid correlationId) => WithDbAsync(async db =>
    {
        List<DateTime?> deletedAt =
        [
            .. await db.UploaderSnapshots.IncludingDeleted().Where(e => e.CorrelationId == correlationId).Select(e => e.DeletedAt).ToListAsync(),
            .. await db.DeviceStatusExtras.IncludingDeleted().Where(e => e.CorrelationId == correlationId).Select(e => e.DeletedAt).ToListAsync(),
            .. await db.SensorStateReports.IncludingDeleted().Where(e => e.CorrelationId == correlationId).Select(e => e.DeletedAt).ToListAsync(),
        ];
        return (deletedAt.Count(d => d is null), deletedAt.Count(d => d is not null));
    });

    private Task<T> WithDbAsync<T>(Func<NocturneDbContext, Task<T>> read) => WithScopeAsync(async sp =>
    {
        await using var db = await sp.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        return await read(db);
    });

    /// <summary>
    /// A plain DELETE keeps the override span the status opened as a deleted row; a permanent one erases it, whether
    /// the status was live or deleted before.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permanent_delete_erases_the_override_the_status_opened(bool deletedBefore)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://erase-{Guid.NewGuid():N}";
        var id = await PostOverrideStatusAsync(client, device, Now(21));
        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().BeNull();

        if (deletedBefore)
        {
            (await client.DeleteAsync($"/api/v3/devicestatus/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SpansOfAsync(device)).Should().ContainSingle("a restore needs the span").Which.DeletedAt.Should().NotBeNull();
        }

        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Should().BeEmpty();
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permanent_delete_keeps_an_override_another_status_of_the_same_time_holds(bool deletedBefore)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-{Guid.NewGuid():N}";
        var createdAt = Now(23);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        await PostOverrideStatusAsync(client, device, createdAt);
        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.LegacyId.Should().Be(id);

        if (deletedBefore)
            (await client.DeleteAsync($"/api/v3/devicestatus/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Should().ContainSingle().Which.Id.Should().Be(span.Id);
        (await WithDbAsync(db => db.ApsSnapshots.IncludingDeleted().AnyAsync(a => a.LegacyId == id))).Should().BeFalse();
    }

    /// <summary>
    /// Two statuses of one time report one override, and one span holds it. Whichever is deleted first, the span
    /// stays live under the other, and goes with that one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_keeps_the_override_live_under_the_other_status_of_the_same_time(bool openerFirst)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-order-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(47);
        var opener = await PostOverrideStatusAsync(client, device, createdAt);
        var other = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        var (first, second) = openerFirst ? (opener, other) : (other, opener);

        await DeleteAsync(client, first);

        var kept = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        kept.Id.Should().Be(opened.Id);
        kept.DeletedAt.Should().BeNull();
        kept.LegacyId.Should().Be(second);
        kept.StartTimestamp.Should().Be(opened.StartTimestamp);

        await DeleteAsync(client, second);

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    /// <summary>
    /// A status of the same time holds the span only by reporting its override: one that stored none, an inactive
    /// one or another one does not.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("[]", false)]
    [InlineData("""{"active":false}""", false)]
    [InlineData("""{"active":false,"name":"Exercise","multiplier":0.6}""", false)]
    [InlineData("""{"active":true,"name":"Sleep","multiplier":0.6}""", false)]
    [InlineData("""{"active":true,"name":"Exercise","multiplier":0.8}""", false)]
    [InlineData("""{"active":true,"name":"Exercise","multiplier":1e29}""", false)]
    [InlineData(SentOverride, true)]
    public async Task A_status_of_the_same_time_holds_the_override_only_when_it_reports_it(string? overrideJson, bool holds)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-reports-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(49);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var otherId = await PostV4StatusAsync(client, device, createdAt, overrideJson);

        await DeleteAsync(client, id);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        (span.DeletedAt is null).Should().Be(holds);
        span.LegacyId.Should().Be(holds ? MongoObjectId.FromGuid(otherId) : id);

        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Should().HaveCount(holds ? 1 : 0);
    }

    [Fact]
    public async Task A_delete_keeps_an_override_a_person_renamed_under_the_other_status_of_the_same_time()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-renamed-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(51);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var other = await PostOverrideStatusAsync(client, device, createdAt);
        await EditSpanAsync(client, id, new { metadata = RenamedTo("Run") });

        await DeleteAsync(client, id);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.DeletedAt.Should().BeNull();
        span.LegacyId.Should().Be(other);
        span.MetadataJson.Should().Contain("Run");
    }

    [Fact]
    public async Task A_put_that_omits_the_override_keeps_it_live_under_the_other_status_of_the_same_time()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-put-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(53);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var other = await PostOverrideStatusAsync(client, device, createdAt);

        await PutStatusAsync(client, id, device, createdAt, sentOverride: null);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.DeletedAt.Should().BeNull();
        span.LegacyId.Should().Be(other);
    }

    /// <summary>
    /// The status's own span goes when another source's span hides it, and the other source's stays the one shown. A
    /// permanent delete erases the hidden span with its link.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_takes_the_statuss_override_that_another_sources_span_hides(bool permanent)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://hidden-{Guid.NewGuid():N}";
        var id = await PostOverrideStatusAsync(client, device, Now(55));
        var (own, relayed) = await LinkToRelayedAsync(device, relayedShown: true);

        if (permanent)
            await EraseAsync(client, id);
        else
            await DeleteAsync(client, id);

        var spans = await SpansOfAsync(device);
        if (permanent)
            spans.Should().BeEmpty();
        else
            spans.Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();

        var shown = await SpanAsync(relayed.Id);
        shown.DeletedAt.Should().BeNull();
        shown.IsDuplicate.Should().BeFalse();
        shown.StartTimestamp.Should().Be(relayed.StartTimestamp);
        shown.EndTimestamp.Should().Be(relayed.EndTimestamp);
        shown.MetadataJson.Should().Be(relayed.MetadataJson);
        var links = await WithDbAsync(db => db.LinkedRecords.AsNoTracking()
            .Where(l => l.RecordId == own.Id || l.RecordId == relayed.Id)
            .ToDictionaryAsync(l => l.RecordId, l => l.IsPrimary));
        links[relayed.Id].Should().BeTrue();
        links.ContainsKey(own.Id).Should().Be(!permanent);
        if (!permanent)
            links[own.Id].Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_attributes_and_audits_a_hidden_override_as_it_does_an_unlinked_one()
    {
        var client = CreateAuthenticatedClient();
        var unlinkedDevice = $"loop://unlinked-{Guid.NewGuid():N}";
        var hiddenDevice = $"loop://hidden-audit-{Guid.NewGuid().ToString("N")[..12]}";

        await DeleteAsync(client, await PostOverrideStatusAsync(client, unlinkedDevice, Now(57)));
        var hiddenId = await PostOverrideStatusAsync(client, hiddenDevice, Now(59));
        await LinkToRelayedAsync(hiddenDevice, relayedShown: true);
        await DeleteAsync(client, hiddenId);

        var unlinked = await RemovalOfAsync(unlinkedDevice);
        var hidden = await RemovalOfAsync(hiddenDevice);
        hidden.ByUser.Should().Be(unlinked.ByUser);
        hidden.Audited.Should().Equal(unlinked.Audited);
        hidden.Audited.Should().ContainSingle().Which.Should().StartWith("delete ");
    }

    [Fact]
    public async Task A_delete_takes_the_whole_group_when_the_statuss_override_is_the_one_shown()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://shown-{Guid.NewGuid():N}";
        var id = await PostOverrideStatusAsync(client, device, Now(61));
        var (own, relayed) = await LinkToRelayedAsync(device, relayedShown: false);

        await DeleteAsync(client, id);

        (await SpanAsync(own.Id)).DeletedAt.Should().NotBeNull();
        (await SpanAsync(relayed.Id)).DeletedAt.Should().NotBeNull();
    }

    /// <summary>
    /// A hidden span is not moved to the later status that carries it on: started later, it would end the span shown.
    /// </summary>
    [Fact]
    public async Task A_delete_takes_a_hidden_override_a_later_status_carries_on_and_leaves_the_one_shown_running()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://hidden-carried-{Guid.NewGuid().ToString("N")[..12]}";
        var id = await PostOverrideStatusAsync(client, device, Now(65));
        await PostOverrideStatusAsync(client, device, Now(63));
        var (own, relayed) = await LinkToRelayedAsync(device, relayedShown: true, bare: true);

        await DeleteAsync(client, id);

        (await SpanAsync(own.Id)).DeletedAt.Should().NotBeNull();
        var shown = await SpanAsync(relayed.Id);
        shown.DeletedAt.Should().BeNull();
        shown.EndTimestamp.Should().BeNull();
        shown.SupersededById.Should().BeNull();
        shown.IsDuplicate.Should().BeFalse();
    }

    /// <summary>
    /// The span has the end and target range its holder sent. The longer of two ends that the statuses of one time
    /// declare holds until the status that sent it is gone.
    /// </summary>
    [Theory]
    [InlineData(3600d, 1800d, 1800d, true)]
    [InlineData(3600d, 1800d, 1800d, false)]
    [InlineData(null, 1800d, 1800d, true)]
    [InlineData(1800d, 3600d, 3600d, true)]
    [InlineData(1800d, null, null, true)]
    public async Task A_delete_gives_the_override_the_end_and_range_of_the_status_that_keeps_it(
        double? deleted, double? kept, double? expected, bool openerDeleted)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-content-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(71);
        string id;
        if (openerDeleted)
        {
            id = await PostOverrideStatusAsync(client, device, createdAt, deleted);
            await PostOverrideStatusAsync(client, device, createdAt, kept, rangeMax: 140);
        }
        else
        {
            await PostOverrideStatusAsync(client, device, createdAt, kept, rangeMax: 140);
            id = await PostOverrideStatusAsync(client, device, createdAt, deleted);
        }

        await DeleteAsync(client, id);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.DeletedAt.Should().BeNull();
        LengthOf(span).Should().Be(expected);
        JsonNode.Parse(span.MetadataJson!)!["currentCorrectionRange.maxValue"]!.GetValue<double>().Should().Be(140);
    }

    /// <summary>
    /// Of three statuses of one time, the span keeps the latest end the two that remain declare, and none when one
    /// of them declares none, whether or not the deleted one gave the end it had.
    /// </summary>
    [Theory]
    [InlineData(1800d, null, 900d, 2, null)]
    [InlineData(1800d, 3600d, 900d, 2, 3600d)]
    [InlineData(3600d, 1800d, 2700d, 0, 2700d)]
    public async Task A_delete_keeps_the_latest_end_the_remaining_statuses_of_the_same_time_declare(
        double? first, double? second, double? third, int deleted, double? expected)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://three-at-once-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(81);
        var ids = new List<string>();
        foreach (var duration in new[] { first, second, third })
            ids.Add(await PostOverrideStatusAsync(client, device, createdAt, duration));

        await DeleteAsync(client, ids[deleted]);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.DeletedAt.Should().BeNull();
        LengthOf(span).Should().Be(expected);
    }

    [Fact]
    public async Task A_delete_keeps_the_end_a_person_gave_an_override_another_status_of_the_same_time_holds()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-ended-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(73);
        var id = await PostOverrideStatusAsync(client, device, createdAt, duration: 3600);
        var other = await PostOverrideStatusAsync(client, device, createdAt, duration: 1800);
        var end = DateTimeOffset.Parse(createdAt).AddMinutes(45);
        await EditSpanAsync(client, id, new { endMills = end.ToUnixTimeMilliseconds() });

        await DeleteAsync(client, id);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.LegacyId.Should().Be(other);
        LengthOf(span).Should().Be(2700);
    }

    /// <summary>
    /// A PUT that shortens the override shortens the span, down to the end another status of the same time declares.
    /// </summary>
    [Theory]
    [InlineData(null, 900d)]
    [InlineData(1800d, 1800d)]
    [InlineData(3600d, 3600d)]
    public async Task A_put_that_shortens_the_override_leaves_the_end_the_other_status_of_the_same_time_declares(
        double? other, double expected)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-shortened-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(75);
        var id = await PostOverrideStatusAsync(client, device, createdAt, duration: 3600);
        if (other is not null)
            await PostOverrideStatusAsync(client, device, createdAt, other);

        await PutStatusAsync(client, id, device, createdAt, ExerciseFor(createdAt, 900));

        LengthOf((await SpansOfAsync(device)).Should().ContainSingle(s => s.DeletedAt == null).Subject).Should().Be(expected);
    }

    /// <summary>A status whose key another live span has holds no second one.</summary>
    [Fact]
    public async Task A_delete_takes_the_override_when_the_other_statuss_own_span_was_moved()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-taken-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(77);
        var other = await PostOverrideStatusAsync(client, device, createdAt);
        await EditSpanAsync(client, other, new
        {
            startMills = DateTimeOffset.Parse(createdAt).AddMinutes(1).ToUnixTimeMilliseconds(),
            metadata = RenamedTo("Run"),
        });

        var id = await PostOverrideStatusAsync(client, device, createdAt);
        (await SpansOfAsync(device)).Should().ContainSingle(s => s.LegacyId == id && s.DeletedAt == null);

        await DeleteAsync(client, id);

        var spans = await SpansOfAsync(device);
        spans.Should().ContainSingle(s => s.LegacyId == id).Which.DeletedAt.Should().NotBeNull();
        spans.Should().ContainSingle(s => s.LegacyId == other).Which.DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task Another_status_of_the_same_time_opens_no_span_for_an_override_a_person_deleted()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://same-time-deleted-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(78);
        var other = await PostOverrideStatusAsync(client, device, createdAt);
        var delete = await client.DeleteAsync($"/api/v4/state-spans/{other}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());

        await PostOverrideStatusAsync(client, device, createdAt);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.LegacyId.Should().Be(other);
        span.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_put_does_not_keep_the_override_for_a_snapshot_of_its_own_stored_under_another_key()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://own-snapshot-{Guid.NewGuid().ToString("N")[..12]}";
        var createdAt = Now(79);
        var id = await PostOverrideStatusAsync(
            client, device, createdAt, pump: new { clock = createdAt, reservoir = 100 });
        await WithDbAsync(db => db.ApsSnapshots.Where(a => a.LegacyId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LegacyId, (string?)null)));

        await PutStatusAsync(client, id, device, createdAt, sentOverride: null);

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    private static double? LengthOf(StateSpanEntity span) => (span.EndTimestamp - span.StartTimestamp)?.TotalSeconds;

    private static Dictionary<string, object> RenamedTo(string name) => new()
    {
        ["collection"] = "devicestatus",
        ["name"] = name,
        ["multiplier"] = 0.6,
    };

    [Fact]
    public async Task A_put_that_omits_the_override_takes_the_span_another_sources_span_hides()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://hidden-put-{Guid.NewGuid():N}";
        var createdAt = Now(67);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var (own, relayed) = await LinkToRelayedAsync(device, relayedShown: true);

        await PutStatusAsync(client, id, device, createdAt, sentOverride: null);

        (await SpansOfAsync(device)).Should().BeEmpty();
        (await WithDbAsync(db => db.LinkedRecords.AnyAsync(l => l.RecordId == own.Id))).Should().BeFalse();
        var shown = await SpanAsync(relayed.Id);
        shown.DeletedAt.Should().BeNull();
        shown.IsDuplicate.Should().BeFalse();
    }

    /// <summary>
    /// Links the one span of <paramref name="device"/> with a new span of another source over the same time, and
    /// returns both as stored. The group shows the other source's span or the device's own. A
    /// <paramref name="bare"/> one names no collection and is open.
    /// </summary>
    private async Task<(StateSpanEntity Own, StateSpanEntity Relayed)> LinkToRelayedAsync(
        string device, bool relayedShown, bool bare = false)
    {
        var own = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        var relayedId = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            // The upload linked its span as a group of one, and a record has one link.
            await db.LinkedRecords.Where(l => l.RecordId == own.Id).ExecuteDeleteAsync();
            db.StateSpans.Add(new StateSpanEntity
            {
                Id = relayedId,
                Category = nameof(StateSpanCategory.Override),
                State = nameof(OverrideState.Custom),
                StartTimestamp = own.StartTimestamp,
                EndTimestamp = bare ? null : own.StartTimestamp.AddHours(1),
                Source = "relay-of-another-source",
                LegacyId = MongoObjectId.NewObjectId(),
                MetadataJson = bare
                    ? """{"name":"Exercise","multiplier":0.6}"""
                    : """{"collection":"treatments","name":"Exercise","insulinNeedsScaleFactor":0.6}""",
            });
            var (primary, copy) = relayedShown ? (relayedId, own.Id) : (own.Id, relayedId);
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, primary, copy);
        }

        return (await SpanAsync(own.Id), await SpanAsync(relayedId));
    }

    private Task<StateSpanEntity> SpanAsync(Guid id) =>
        WithDbAsync(db => db.StateSpans.IncludingDeleted().AsNoTracking().SingleAsync(s => s.Id == id));

    /// <summary>Who the delete of the one span of <paramref name="device"/> is attributed to, on the row and in the audit log.</summary>
    private Task<(bool ByUser, List<string> Audited)> RemovalOfAsync(string device) => WithDbAsync(async db =>
    {
        var span = await db.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.Source == device && s.DeletedAt != null)
            .Select(s => new { s.Id, ByUser = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) })
            .SingleAsync();
        var audited = await db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityId == span.Id && a.Action != "create")
            .Select(a => a.Action + " " + a.EntityType + " " + a.AuthType + " " + a.ActorSubjectId)
            .ToListAsync();
        return (span.ByUser, audited);
    });

    private static async Task DeleteAsync(HttpClient client, string id)
    {
        var delete = await client.DeleteAsync($"/api/v3/devicestatus/{id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
    }

    private static async Task PutStatusAsync(
        HttpClient client, string id, string device, string createdAt, object? sentOverride, object? loop = null)
    {
        var put = await client.PutAsJsonAsync($"/api/v3/devicestatus/{id}", new
        {
            app = "e2e",
            device,
            created_at = createdAt,
            openaps = loop is null ? new { iob = new { iob = 2.0 } } : null,
            loop,
            @override = sentOverride,
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_permanent_delete_leaves_an_override_a_later_status_carries_on_live()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://carried-{Guid.NewGuid():N}";
        var id = await PostOverrideStatusAsync(client, device, Now(27));
        var next = await PostOverrideStatusAsync(client, device, Now(25));

        await EraseAsync(client, id);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.DeletedAt.Should().BeNull();
        span.LegacyId.Should().Be(next);
    }

    /// <summary>
    /// A person's edit of what the override is keeps the span as a deleted row. An edit of only its end cannot be
    /// told from an end a status gave, so that span is erased.
    /// </summary>
    [Theory]
    [InlineData("name", true)]
    [InlineData("multiplier", true)]
    [InlineData("range", true)]
    [InlineData("state", true)]
    [InlineData("end", false)]
    public async Task A_permanent_delete_keeps_an_override_a_person_changed(string edited, bool kept)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://edited-{Guid.NewGuid():N}";
        var id = await PostOverrideStatusAsync(client, device, Now(29));
        var metadata = new Dictionary<string, object>
        {
            ["collection"] = "devicestatus",
            ["name"] = edited == "name" ? "Run" : "Exercise",
            ["multiplier"] = edited == "multiplier" ? 0.5 : 0.6,
            ["currentCorrectionRange.minValue"] = RangeMin,
            ["currentCorrectionRange.maxValue"] = edited == "range" ? 160 : RangeMax,
        };
        object edit = edited switch
        {
            "state" => new { state = "Boost" },
            "end" => new { endMills = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds() },
            _ => new { metadata },
        };
        var put = await client.PutAsJsonAsync($"/api/v4/state-spans/{id}", edit);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        await EraseAsync(client, id);

        var spans = await SpansOfAsync(device);
        if (kept)
            spans.Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        else
            spans.Should().BeEmpty();
    }

    /// <summary>
    /// A PUT leaves nothing of the span the earlier version opened, so a permanent delete leaves no span of the status.
    /// </summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("name", true)]
    [InlineData("multiplier", true)]
    [InlineData("range", true)]
    [InlineData("end", true)]
    [InlineData("time", true)]
    [InlineData("ended", false)]
    [InlineData("omitted", false)]
    public async Task A_permanent_delete_after_a_put_leaves_no_override_of_the_status(string change, bool reports)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://put-erase-{Guid.NewGuid():N}";
        var createdAt = Now(91);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;

        await ReplaceStatusAsync(client, id, device, createdAt, change);

        var spans = await SpansOfAsync(device);
        if (reports)
        {
            var live = spans.Should().ContainSingle().Subject;
            live.DeletedAt.Should().BeNull();
            live.Id.Should().NotBe(opened.Id);
        }
        else
        {
            spans.Should().BeEmpty();
        }
        (await WithDbAsync(db => db.LinkedRecords.AnyAsync(l => l.RecordId == opened.Id))).Should().BeFalse();

        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Should().BeEmpty();
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    [Fact]
    public async Task Repeated_puts_leave_one_override_and_a_permanent_delete_none()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://puts-erase-{Guid.NewGuid():N}";
        var createdAt = Now(93);
        var id = await PostOverrideStatusAsync(client, device, createdAt);

        foreach (var change in new[] { "name", "omitted", "multiplier" })
            await ReplaceStatusAsync(client, id, device, createdAt, change);

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().BeNull();

        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Should().BeEmpty();
    }

    /// <summary>
    /// The edited span stays as a deleted row with the values of its audit row, also when the later version sends what
    /// the person changed it to, or what the earlier version sent.
    /// </summary>
    [Theory]
    [InlineData("name", "nothing")]
    [InlineData("name", "name")]
    [InlineData("name", "range")]
    [InlineData("end", "nothing")]
    [InlineData("end", "name")]
    [InlineData("end", "time")]
    [InlineData("end", "omitted")]
    public async Task A_put_and_a_permanent_delete_keep_an_override_a_person_edited_before(string edited, string change)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://edit-put-{Guid.NewGuid():N}";
        var createdAt = Now(95);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        await EditSpanAsync(client, id, edited == "name"
            ? new
            {
                metadata = new Dictionary<string, object>(RenamedTo("Run"))
                {
                    ["currentCorrectionRange.minValue"] = RangeMin,
                    ["currentCorrectionRange.maxValue"] = RangeMax,
                },
            }
            : new { endMills = DateTimeOffset.Parse(createdAt).AddMinutes(5).ToUnixTimeMilliseconds() });

        await ReplaceStatusAsync(client, id, device, createdAt, change);
        await EraseAsync(client, id);

        var kept = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        kept.Id.Should().Be(opened.Id);
        kept.DeletedAt.Should().NotBeNull();
        (await AuditedChangesAsync(opened.Id)).Should().Contain(changes => changes != null);
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    [Fact]
    public async Task A_permanent_delete_keeps_an_override_a_person_renamed_after_a_put()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://put-edit-{Guid.NewGuid():N}";
        var createdAt = Now(97);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        await ReplaceStatusAsync(client, id, device, createdAt, "multiplier");
        await EditSpanAsync(client, id, new { metadata = RenamedTo("Walk") });

        await EraseAsync(client, id);

        var kept = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        kept.DeletedAt.Should().NotBeNull();
        kept.MetadataJson.Should().Contain("Walk");
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("name")]
    public async Task A_put_does_not_bring_back_or_erase_an_override_a_person_deleted(string change)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://deleted-{Guid.NewGuid():N}";
        var createdAt = Now(99);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        var delete = await client.DeleteAsync($"/api/v4/state-spans/{id}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());

        await ReplaceStatusAsync(client, id, device, createdAt, change);

        var span = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        span.Id.Should().Be(opened.Id);
        span.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_put_erases_an_override_a_later_status_ended_and_clears_the_values_of_its_audit_rows()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://ended-put-{Guid.NewGuid():N}";
        var createdAt = Now(103);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        var endedAt = Now(101);
        var post = await client.PostAsJsonAsync("/api/v1/devicestatus", new
        {
            _id = MongoObjectId.NewObjectId(),
            device,
            created_at = endedAt,
            loop = new { name = "Loop", timestamp = endedAt },
            @override = new { active = false, timestamp = endedAt },
        });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        (await SpanAsync(opened.Id)).EndTimestamp.Should().NotBeNull();
        (await AuditedChangesAsync(opened.Id)).Should().Contain(changes => changes != null);

        await ReplaceStatusAsync(client, id, device, createdAt, "name");

        (await SpansOfAsync(device)).Should().ContainSingle().Which.Id.Should().NotBe(opened.Id);
        var audited = await AuditedChangesAsync(opened.Id);
        audited.Should().NotBeEmpty();
        audited.Should().OnlyContain(changes => changes == null);
    }

    /// <summary>
    /// A PUT erases the span it replaces, and no older deleted span of the same key. The erasure is recorded without
    /// the span's values.
    /// </summary>
    [Fact]
    public async Task A_put_erases_only_the_override_it_replaces_and_records_the_erasure()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://older-put-{Guid.NewGuid():N}";
        var createdAt = Now(107);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        var olderId = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.StateSpans.Add(new StateSpanEntity
            {
                Id = olderId,
                TenantId = Fixture.TenantId,
                Category = opened.Category,
                State = opened.State,
                StartTimestamp = opened.StartTimestamp,
                Source = device,
                LegacyId = opened.LegacyId,
                MetadataJson = """{"name":"Walk","multiplier":0.6}""",
                DeletedAt = DateTime.UtcNow.AddDays(-1),
            });
            await db.SaveChangesAsync();
        }

        await ReplaceStatusAsync(client, id, device, createdAt, "name");

        var spans = await SpansOfAsync(device);
        spans.Should().HaveCount(2);
        spans.Should().NotContain(s => s.Id == opened.Id);
        spans.Should().ContainSingle(s => s.Id == olderId).Which.DeletedAt.Should().NotBeNull();
        var erasure = await WithDbAsync(db => db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityId == opened.Id && a.Action == "permanent_delete").ToListAsync());
        erasure.Should().ContainSingle().Which.ChangesJson.Should().BeNull();
    }

    /// <summary>
    /// A person's own override ends the status's without a mark in the audit log, so the ended span is erased as any
    /// other, and the one that replaces it ends at the same time.
    /// </summary>
    [Fact]
    public async Task A_put_after_a_person_started_another_override_ends_the_new_one_there_and_leaves_the_persons()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://followed-{Guid.NewGuid():N}";
        var ownSource = $"manual-{Guid.NewGuid():N}";
        // Hours before every other case, whose spans would otherwise end or follow these.
        var createdAt = Now(605);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        await PostV4OverrideAsync(client, ownSource, Now(600), MongoObjectId.NewObjectId(), "Swim", 1.2);
        var own = (await SpansOfAsync(ownSource)).Should().ContainSingle().Subject;
        (await SpanAsync(opened.Id)).EndTimestamp.Should().Be(own.StartTimestamp);

        await ReplaceStatusAsync(client, id, device, createdAt, "name");

        var replaced = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        replaced.Id.Should().NotBe(opened.Id);
        replaced.DeletedAt.Should().BeNull();
        replaced.MetadataJson.Should().Contain("Run");
        replaced.EndTimestamp.Should().Be(own.StartTimestamp);
        (await SpansOfAsync(ownSource)).Should().ContainSingle().Which.Should().BeEquivalentTo(own);
    }

    /// <summary>An upload can change a span too, and only a change through the state span routes is a person's.</summary>
    [Theory]
    [InlineData("/api/v1/treatments", false)]
    [InlineData("/api/v4/legacy-socket", false)]
    [InlineData("/api/v4/state-spans/1", true)]
    [InlineData(null, true)]
    public async Task A_put_keeps_the_override_only_when_its_audited_change_is_a_persons(string? endpoint, bool kept)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://audited-{Guid.NewGuid():N}";
        var createdAt = Now(105);
        var id = await PostOverrideStatusAsync(client, device, createdAt);
        var opened = (await SpansOfAsync(device)).Should().ContainSingle().Subject;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                EntityType = "StateSpan",
                EntityId = opened.Id,
                Action = "update",
                ChangesJson = "{}",
                Endpoint = endpoint,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await ReplaceStatusAsync(client, id, device, createdAt, "name");

        // A span left live would be linked with the next case's, which starts at the same minute.
        await EraseAsync(client, id);

        (await SpansOfAsync(device)).Exists(s => s.Id == opened.Id).Should().Be(kept);
    }

    private Task<List<string?>> AuditedChangesAsync(Guid spanId) => WithDbAsync(db =>
        db.MutationAuditLog.AsNoTracking().Where(a => a.EntityId == spanId).Select(a => a.ChangesJson).ToListAsync());

    /// <summary>
    /// Replaces a status with a version whose override differs by <paramref name="change"/>. A v3 PUT refuses another
    /// time, so that one goes through the service, as the legacy socket's update does. Only a Loop status stores the
    /// override it sent.
    /// </summary>
    private async Task ReplaceStatusAsync(HttpClient client, string id, string device, string createdAt, string change)
    {
        if (change != "time")
        {
            await PutStatusAsync(client, id, device, createdAt, change == "omitted" ? null : SentAs(change, createdAt),
                loop: new { name = "Loop", timestamp = createdAt });
            return;
        }

        var moved = DateTimeOffset.Parse(createdAt).AddMinutes(1);
        var movedAt = moved.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var replaced = await WithScopeAsync(sp => sp.GetRequiredService<IDeviceStatusService>().ReplaceDeviceStatusAsync(id, new DeviceStatus
        {
            Id = id,
            Device = device,
            CreatedAt = movedAt,
            Mills = moved.ToUnixTimeMilliseconds(),
            Loop = new LoopStatus { Name = "Loop", Timestamp = movedAt },
            Override = new OverrideStatus
            {
                Active = true,
                Name = "Exercise",
                Multiplier = 0.6,
                CurrentCorrectionRange = new CorrectionRange { MinValue = RangeMin, MaxValue = RangeMax },
                Timestamp = movedAt,
            },
        }));
        replaced.Should().NotBeNull();
    }

    private static object SentAs(string change, string createdAt) => new
    {
        active = change != "ended",
        name = change == "name" ? "Run" : "Exercise",
        multiplier = change == "multiplier" ? 0.5 : 0.6,
        currentCorrectionRange = new { minValue = RangeMin, maxValue = change == "range" ? 160 : RangeMax },
        timestamp = createdAt,
        duration = change == "end" ? 600 : (double?)null,
    };

    /// <summary>
    /// A status stored without a legacy id keys its override by the ObjectId form of its uuid, and is erased with it
    /// whichever of the two names it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permanent_delete_by_either_form_of_a_row_id_erases_the_override(bool byUuid)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://row-id-{Guid.NewGuid():N}";
        var at = Now(41);
        var apsId = await PostV4StatusAsync(client, device, at, SentOverride);
        await PostV4OverrideAsync(client, device, at, MongoObjectId.FromGuid(apsId));

        await EraseAsync(client, byUuid ? apsId.ToString() : MongoObjectId.FromGuid(apsId));

        (await SpansOfAsync(device)).Should().BeEmpty();
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    [Fact]
    public async Task A_permanent_delete_keeps_an_override_of_the_same_source_and_start_under_another_key()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://other-key-{Guid.NewGuid():N}";
        var at = Now(43);
        var apsId = await PostV4StatusAsync(client, device, at, SentOverride);
        await PostV4OverrideAsync(client, device, at, MongoObjectId.NewObjectId());

        await EraseAsync(client, apsId.ToString());

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    /// <summary>
    /// With no override to compare the span with, a person's edit of it cannot be ruled out, so it is kept. The
    /// status is erased all the same.
    /// </summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("""{"multiplier":"most"}""")]
    [InlineData("""{"active":true,"name":"Exercise","multiplier":1e29}""")]
    [InlineData(null)]
    public async Task A_permanent_delete_keeps_an_override_the_status_stored_no_readable_copy_of(string? overrideJson)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://unreadable-{Guid.NewGuid():N}";
        var at = Now(45);
        var apsId = await PostV4StatusAsync(client, device, at, overrideJson);
        await PostV4OverrideAsync(client, device, at, MongoObjectId.FromGuid(apsId));

        await EraseAsync(client, apsId.ToString());

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        (await StatusIsStoredAsync(device)).Should().BeFalse();
    }

    [Fact]
    public async Task A_permanent_delete_keeps_a_full_override_whose_status_sent_a_multiplier_no_decimal_holds()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://full-{Guid.NewGuid():N}";
        var at = Now(45);
        var apsId = await PostV4StatusAsync(client, device, at, """{"active":true,"name":"Exercise","multiplier":1e29}""");
        await PostV4OverrideAsync(client, device, at, MongoObjectId.FromGuid(apsId), multiplier: 1);

        await EraseAsync(client, apsId.ToString());

        (await SpansOfAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    private const string SentOverride = """{"active":true,"name":"Exercise","multiplier":0.6}""";

    // 5.6 mmol/L as an uploader converts it: more digits than a decimal read of a double keeps.
    private const double RangeMin = 100.90079999999999;
    private const double RangeMax = 120;

    private static async Task<Guid> PostV4StatusAsync(HttpClient client, string device, string timestamp, string? overrideJson)
    {
        var post = await client.PostAsJsonAsync("/api/v4/device-status/aps", new[]
        {
            new { timestamp, device, aidAlgorithm = "Loop", iob = 1.5, overrideJson },
        });
        post.StatusCode.Should().Be(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
        return Guid.Parse((await ReadJsonAsync(post))![0]!["id"]!.GetValue<string>());
    }

    private static async Task PostV4OverrideAsync(
        HttpClient client, string device, string start, string originalId, string name = "Exercise", double multiplier = 0.6)
    {
        var post = await client.PostAsJsonAsync("/api/v4/state-spans", new
        {
            category = "Override",
            state = "Custom",
            startMills = DateTimeOffset.Parse(start).ToUnixTimeMilliseconds(),
            source = device,
            originalId,
            metadata = new { name, multiplier },
        });
        post.StatusCode.Should().Be(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
    }

    private Task<bool> StatusIsStoredAsync(string device) =>
        WithDbAsync(db => db.ApsSnapshots.IncludingDeleted().AnyAsync(a => a.Device == device));

    private static async Task<string> PostOverrideStatusAsync(
        HttpClient client, string device, string createdAt, double? duration = null, double rangeMax = RangeMax,
        object? pump = null)
    {
        var id = MongoObjectId.NewObjectId();
        var post = await client.PostAsJsonAsync("/api/v1/devicestatus", new
        {
            _id = id,
            device,
            created_at = createdAt,
            loop = new { name = "Loop", timestamp = createdAt },
            pump,
            @override = ExerciseFor(createdAt, duration, rangeMax),
        });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        return id;
    }

    private static object ExerciseFor(string timestamp, double? duration, double rangeMax = RangeMax) => new
    {
        active = true,
        name = "Exercise",
        multiplier = 0.6,
        currentCorrectionRange = new { minValue = RangeMin, maxValue = rangeMax },
        timestamp,
        duration,
    };

    private static async Task EditSpanAsync(HttpClient client, string id, object edit)
    {
        var put = await client.PutAsJsonAsync($"/api/v4/state-spans/{id}", edit);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    private static async Task EraseAsync(HttpClient client, string id)
    {
        var erase = await client.DeleteAsync($"/api/v3/devicestatus/{id}?permanent=true");
        erase.StatusCode.Should().Be(HttpStatusCode.OK, await erase.Content.ReadAsStringAsync());
    }

    private Task<List<StateSpanEntity>> SpansOfAsync(string device) =>
        WithDbAsync(db => db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => s.Source == device).ToListAsync());

    /// <summary>
    /// An override uploaded with a status that has no id is stored under the key the status is
    /// addressed by, so a PUT that leaves it out removes it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Override_uploaded_with_an_id_less_status_goes_with_a_put_that_omits_it(bool batch)
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://override-{Guid.NewGuid():N}";
        var createdAt = Now(batch ? 14 : 11);

        var status = new DeviceStatus
        {
            Device = device,
            CreatedAt = createdAt,
            Mills = DateTimeOffset.Parse(createdAt).ToUnixTimeMilliseconds(),
            OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.5 } },
            Override = new OverrideStatus { Active = true, Name = "Exercise", Duration = 60, Timestamp = createdAt },
        };
        await WithScopeAsync(async sp =>
        {
            var deviceStatuses = sp.GetRequiredService<IDeviceStatusService>();
            if (batch)
                await deviceStatuses.ImportDeviceStatusesAsync([status], source: "integration-connector");
            else
                await deviceStatuses.CreateDeviceStatusesAsync([status], source: "integration-connector");
            return status;
        });

        var aps = await ListV4Async(client, "aps", device);
        aps.Should().ContainSingle();
        var identifier = MongoObjectId.FromGuid(Guid.Parse(aps[0]!["id"]!.GetValue<string>()));
        (await OverridesUnderAsync(identifier, createdAt)).Should().ContainSingle();

        var put = await client.PutAsJsonAsync($"/api/v3/devicestatus/{identifier}", new
        {
            app = "e2e",
            device,
            created_at = createdAt,
            openaps = new { iob = new { iob = 2.0 } },
        });

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await OverridesUnderAsync(identifier, createdAt)).Should().BeEmpty();
    }

    private Task<List<StateSpan>> OverridesUnderAsync(string key, string at) => WithScopeAsync(async sp =>
    {
        var timestamp = DateTimeOffset.Parse(at).UtcDateTime;
        var spans = await sp.GetRequiredService<IStateSpanService>().GetStateSpansAsync(
            category: StateSpanCategory.Override, from: timestamp.AddMinutes(-1), to: timestamp.AddMinutes(1), count: 100);
        return spans.Where(s => s.OriginalId == key).ToList();
    });

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        return await action(scope.ServiceProvider);
    }

    /// <summary>Loop sends <c>pump.suspended</c>. The snapshot reads it, and v1 and v3 return the pump as Loop sent it.</summary>
    [Fact]
    public async Task A_loop_status_is_returned_with_its_suspended_value_where_loop_sent_it()
    {
        var client = CreateAuthenticatedClient();
        var device = $"loop://suspended-{Guid.NewGuid():N}";
        var response = await client.PostAsJsonAsync("/api/v1/devicestatus", new[]
        {
            new { device, created_at = Now(7), pump = new { manufacturer = "Insulet", suspended = true } },
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var snapshot = (await ListV4Async(client, "pump", device)).Should().ContainSingle().Subject!;
        snapshot["suspended"]!.GetValue<bool>().Should().BeTrue();

        var v1 = JsonNode.Parse(await client.GetStringAsync(
            $"/api/v1/devicestatus.json?find[device]={Uri.EscapeDataString(device)}&count=5"))!.AsArray().Should().ContainSingle().Subject!;
        var v3 = await GetV3Async(client, v1["_id"]!.GetValue<string>());

        foreach (var pump in new[] { v1["pump"], v3!["pump"] })
        {
            pump!["suspended"]!.GetValue<bool>().Should().BeTrue();
            pump["status"].Should().BeNull();
        }
    }

    private static async Task<JsonNode?> GetV3Async(HttpClient client, string id)
    {
        var response = await client.GetAsync($"/api/v3/devicestatus/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadJsonAsync(response))!["result"];
    }

    private static async Task<JsonArray> ListV4Async(HttpClient client, string kind, string device)
    {
        var response = await client.GetAsync(
            $"/api/v4/device-status/{kind}?device={Uri.EscapeDataString(device)}&limit=50");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadJsonAsync(response))!["data"]!.AsArray();
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync());
}
