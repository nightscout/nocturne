using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A device status with no pump, loop or uploader data keeps the id it was sent with through every way to read, change,
/// repeat and delete it.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DeviceStatusWithoutSnapshotIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-15);

    private JsonObject Document(string? id, string custom)
    {
        var document = new JsonObject
        {
            ["app"] = "test",
            ["device"] = "test://without-snapshot",
            ["created_at"] = _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["custom"] = custom,
        };
        if (id is not null)
            document["_id"] = id;
        return document;
    }

    private async Task<string> StoreAsync(string kind)
    {
        var sent = kind switch
        {
            "ObjectId" => MongoObjectId.NewObjectId(),
            "uuid" => Guid.NewGuid().ToString(),
            _ => $"status-{Guid.NewGuid():N}",
        };
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", Document(sent, "first"));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return sent;
    }

    private async Task<List<(string Id, string? Custom)>> StoredAsync() =>
    [
        .. (await AuthenticatedClient.GetFromJsonAsync<JsonArray>("/api/v1/devicestatus.json?count=10"))!
            .Select(s => (s!["_id"]!.GetValue<string>(), s["custom"]?.GetValue<string>())),
    ];

    public static TheoryData<string, bool> Ids() => new()
    {
        { "ObjectId", false }, { "uuid", false }, { "uuid", true }, { "text", false }, { "text", true },
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task The_status_is_read_changed_and_deleted_by_it(string kind, bool byServedId)
    {
        var sent = await StoreAsync(kind);
        var served = MongoObjectId.Coerce(sent)!;
        var id = byServedId ? served : sent;
        (await StoredAsync()).Should().Equal((served, "first"));
        (await AuthenticatedClient.GetFromJsonAsync<JsonArray>($"/api/v1/devicestatus.json?find[_id]={id}"))!.Should().ContainSingle();

        using var again = await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", Document(id, "replaced"));
        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        (await StoredAsync()).Should().Equal((served, "replaced"));
        using var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", Document(null, "put"));
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await StoredAsync()).Should().Equal((served, "put"));

        using var delete = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
        foreach (var name in new[] { sent, served })
            (await AuthenticatedClient.GetAsync($"/api/v3/devicestatus/{name}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(served, "back")));
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task It_stays_when_the_status_gains_a_snapshot_and_loses_it()
    {
        var id = await StoreAsync("ObjectId");
        var withPump = Document(null, "pump");
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };

        foreach (var document in new[] { withPump, Document(null, "alone"), withPump })
        {
            using var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", document);
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            (await StoredAsync()).Should().Equal((id, document["custom"]!.GetValue<string>()));
        }
    }

    /// <summary>The same id must never be served by two statuses: a delete by it would leave one.</summary>
    [Fact]
    public async Task A_status_sent_again_with_a_snapshot_stays_one()
    {
        var id = MongoObjectId.NewObjectId();
        var withPump = Document(id, "first");
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };

        foreach (var document in new[] { Document(id, "first"), withPump })
        {
            await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(document.DeepClone()));
            (await StoredAsync()).Should().Equal((id, "first"));
        }

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{id}")).IsSuccessStatusCode.Should().BeTrue();
        (await StoredAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("uuid", false)]
    [InlineData("ObjectId", false)]
    [InlineData("ObjectId", true)]
    [InlineData("text", true)]
    public async Task A_deleted_status_stays_deleted_whatever_it_is_sent_again_with(string kind, bool erased)
    {
        var id = await StoreAsync(kind);
        using var delete = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}?permanent={(erased ? "true" : "false")}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
        var name = MongoObjectId.Coerce(id);
        var withPump = Document(name, "first");
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };
        var other = Document(MongoObjectId.NewObjectId(), "other");

        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(name, "first"), other.DeepClone()));
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(withPump.DeepClone()));
        await PullAsync(Document(name, "first"));
        await PullAsync(withPump);

        (await StoredAsync()).Should().Equal((other["_id"]!.GetValue<string>(), "other"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_deleted_with_a_snapshot_stays_deleted_when_it_is_sent_again_without_one(bool erased)
    {
        var id = MongoObjectId.NewObjectId();
        var withPump = Document(id, "first");
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(withPump));
        using var delete = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}?permanent={(erased ? "true" : "false")}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());

        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(id, "first")));
        await PullAsync(Document(id, "first"));

        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_statuses_of_one_time_and_other_contents_stay_two_and_a_batch_stores_each_id_once()
    {
        var (first, second) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());

        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(
            Document(first, "one"), Document(second, "two"), Document(first, "three")));

        (await StoredAsync()).Should().BeEquivalentTo([(first, "one"), (second, "two")]);
    }

    [Fact]
    public async Task An_upload_that_is_not_valid_deletes_the_status_it_names()
    {
        var id = await StoreAsync("ObjectId");
        var invalid = Document(id, "first");
        invalid["isValid"] = false;

        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(invalid));

        (await StoredAsync()).Should().BeEmpty();
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(id, "back")));
        (await StoredAsync()).Should().Equal([(id, "back")], "its app may send it again");
    }

    private Task PullAsync(JsonObject document, string source = DataSources.NightscoutConnector) =>
        PullAsync([document.Deserialize<DeviceStatus>()!], source);

    private Task PullAsync(DeviceStatus[] statuses, string source = DataSources.NightscoutConnector) => WithTenantScopeAsync(async services =>
    {
        using var pull = NightscoutPull.Begin();
        await services.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(statuses, source, WriteOrigin.Backfill);
        return 0;
    });

    /// <summary>Write-back sends an edit as a new document that names the original by its identifier, and can fail to remove that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pull_of_the_copy_write_back_made_beside_the_original_leaves_the_edit(bool originalLast)
    {
        var id = MongoObjectId.NewObjectId();
        await PullAsync(Document(id, "first"));
        await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", Document(null, "edited"));
        DeviceStatus[] Held()
        {
            var original = Document(id, "first").Deserialize<DeviceStatus>()!;
            var copy = Document(MongoObjectId.NewObjectId(), "edited").Deserialize<DeviceStatus>()!;
            copy.UpstreamIdentifier = id;
            return originalLast ? [copy, original] : [original, copy];
        }

        await PullAsync(Held());
        (await StoredAsync()).Should().Equal((id, "edited"));

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{id}")).IsSuccessStatusCode.Should().BeTrue();
        await PullAsync(Held());
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_identifier_that_names_no_stored_status_leaves_a_pulled_one_its_id()
    {
        var status = Document(MongoObjectId.NewObjectId(), "first").Deserialize<DeviceStatus>()!;
        status.UpstreamIdentifier = Guid.NewGuid().ToString();

        await PullAsync([status]);

        (await StoredAsync()).Should().Equal((status.Id!, "first"));
    }

    private async Task<string?> StoredSourceAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.DeviceStatusExtras.SingleAsync()).DataSource;
    }

    [Theory]
    [InlineData(DataSources.NightscoutConnector)]
    [InlineData(DataSources.NightscoutApiImport)]
    public async Task A_status_of_a_Nightscout_site_is_stored_and_changed_and_deleted_under_the_id_of_the_original(string source)
    {
        var id = MongoObjectId.NewObjectId();

        await PullAsync(Document(id, "first"), source);
        await PullAsync(Document(id, "first"), source);
        (await StoredAsync()).Should().Equal((id, "first"));
        (await StoredSourceAsync()).Should().Be(source);

        await PullAsync(Document(id, "changed there"), source);
        (await StoredAsync()).Should().Equal((id, "changed there"));

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{id}")).IsSuccessStatusCode.Should().BeTrue();
        await PullAsync(Document(id, "changed there"), source);
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pulled_status_keeps_its_source_through_an_edit_and_gives_it_to_a_snapshot_the_edit_adds()
    {
        var id = MongoObjectId.NewObjectId();
        await PullAsync(Document(id, "first"));

        await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", Document(null, "edited"));
        (await StoredAsync()).Should().Equal((id, "edited"));
        (await StoredSourceAsync()).Should().Be(DataSources.NightscoutConnector);

        var withPump = Document(null, "pump");
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };
        await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", withPump);
        (await StoredAsync()).Should().Equal((id, "pump"));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.PumpSnapshots.SingleAsync()).DataSource.Should().Be(DataSources.NightscoutConnector);

        await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", Document(null, "alone"));
        (await StoredAsync()).Should().Equal((id, "alone"));
        (await StoredSourceAsync()).Should().Be(DataSources.NightscoutConnector);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_status_whose_device_name_the_column_cuts_is_found_again(bool withId)
    {
        var document = Document(withId ? MongoObjectId.NewObjectId() : null, "first");
        document["device"] = new string('d', 300);
        await PullAsync(document);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.DeviceStatusExtras.AsNoTracking().SingleAsync();
        stored.Device.Should().HaveLength(256);

        await PullAsync(document);

        (await db.DeviceStatusExtras.AsNoTracking().SingleAsync()).SysUpdatedAt.Should().Be(stored.SysUpdatedAt, "nothing changed at the source");
    }

    /// <summary>One uploaded without a source may be a copy of what the site holds, so the site's is not write-back's to remove.</summary>
    [Fact]
    public async Task A_pull_claims_an_uploaded_status_that_names_no_source()
    {
        var id = await StoreAsync("ObjectId");
        (await StoredSourceAsync()).Should().BeNull();

        await PullAsync(Document(id, "first"));

        (await StoredAsync()).Should().Equal((id, "first"));
        (await StoredSourceAsync()).Should().Be(DataSources.NightscoutConnector);
    }

    private Task AllowReimportAsync(RecordSelector selector) => WithTenantScopeAsync(async services =>
    {
        await services.GetRequiredService<ISourceOwnedDataPurge>().AllowReimportAsync(selector, CancellationToken.None);
        return 0;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_status_comes_back_once_its_source_may_send_it_again(bool erased)
    {
        var id = MongoObjectId.NewObjectId();
        await PullAsync(Document(id, "first"));
        using var delete = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}?permanent={(erased ? "true" : "false")}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());

        await AllowReimportAsync(RecordSelector.ForSource("another-source"));
        await PullAsync(Document(id, "first"));
        (await StoredAsync()).Should().BeEmpty();

        await AllowReimportAsync(RecordSelector.ForSource(DataSources.NightscoutConnector));
        await PullAsync(Document(id, "first"));
        (await StoredAsync()).Should().Equal((id, "first"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_delete_of_a_connectors_data_takes_the_statuses_its_count_shows(bool allowReimport)
    {
        const string connector = "/api/v4/services/connectors/nightscout";
        var uploaded = await StoreAsync("ObjectId");
        var (alone, withPump) = (Document(MongoObjectId.NewObjectId(), "alone"), Document(MongoObjectId.NewObjectId(), "pump"));
        withPump["pump"] = new JsonObject { ["reservoir"] = 50 };
        await PullAsync(alone);
        await PullAsync(withPump);
        (await StoredAsync()).Should().HaveCount(3);
        (await AuthenticatedClient.GetFromJsonAsync<JsonObject>($"{connector}/data-summary"))!["recordCounts"]!["DeviceStatus"]!
            .GetValue<long>().Should().Be(2);

        using var delete = await AuthenticatedClient.DeleteAsync($"{connector}/data?allowReimport={(allowReimport ? "true" : "false")}");

        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
        (await delete.Content.ReadFromJsonAsync<JsonObject>())!["deletedCounts"]!["DeviceStatus"]!.GetValue<long>().Should().Be(2);
        (await StoredAsync()).Should().Equal((uploaded, "first"));
        await SettleHistoryAsync();
        (await AuthenticatedClient.GetFromJsonAsync<JsonObject>("/api/v3/devicestatus/history/0"))!["result"]!.AsArray()
            .Where(s => s!["isValid"]?.GetValue<bool>() == false).Select(s => s!["identifier"]!.GetValue<string>())
            .Should().BeEquivalentTo([alone["_id"]!.GetValue<string>(), withPump["_id"]!.GetValue<string>()]);
        await PullAsync(alone);
        (await StoredAsync()).Should().HaveCount(allowReimport ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_status_comes_back_once_the_app_that_wrote_it_may_send_it_again(bool erased)
    {
        var id = await StoreAsync("ObjectId");
        var writer = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.DeviceStatusExtras.ExecuteUpdateAsync(u => u.SetProperty(e => e.WriterGrantId, writer));
        using var delete = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}?permanent={(erased ? "true" : "false")}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());

        await AllowReimportAsync(RecordSelector.ForWriters([Guid.CreateVersion7()]));
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(id, "first")));
        (await StoredAsync()).Should().BeEmpty();

        await AllowReimportAsync(RecordSelector.ForWriters([writer]));
        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(id, "first")));
        (await StoredAsync()).Should().Equal((id, "first"));
    }

    [Fact]
    public async Task A_pull_of_an_uploaded_status_finds_it()
    {
        var id = await StoreAsync("ObjectId");

        await PullAsync(Document(id, "changed"));

        (await StoredAsync()).Should().Equal((id, "changed"));
    }

    [Fact]
    public async Task A_pull_leaves_the_status_write_back_sent_as_it_is_here()
    {
        var id = await StoreAsync("ObjectId");
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            // Write-back names the status by the uuid of its row.
            var row = await db.DeviceStatusExtras.SingleAsync();
            await WithTenantScopeAsync(async services =>
            {
                await services.GetRequiredService<IWriteBackSentIds<DeviceStatus>>()
                    .RecordSentAsync([new SentDocument(row.Id.ToString(), IsNocturnes: true)]);
                return 0;
            });
        }

        await PullAsync(Document(id, "older"));

        (await StoredAsync()).Should().Equal((id, "first"));
    }
}
