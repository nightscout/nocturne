using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Deletes of device statuses, foods and profiles, whose rows keep the id Nightscout accepted them under and no
/// fingerprint: a delete a person makes removes the copy Nocturne sent, and nothing else is removed there.
/// </summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    /// <summary>A status that no snapshot holds, which the extras alone store.</summary>
    private static readonly Kind MeterStatus = new("devicestatus", AnyCreatedAt, ["meter", "batteryLevel"], (at, v) => new JsonObject
    {
        ["created_at"] = Iso(at),
        ["device"] = OtherApp,
        ["meter"] = new JsonObject { ["batteryLevel"] = v },
    });

    private static Kind Document(string name) => name == "meter status" ? MeterStatus : Kinds[name];

    public static TheoryData<string, string?, bool> DocumentDeletes
    {
        get
        {
            var data = new TheoryData<string, string?, bool>();
            foreach (var pulled in (bool[])[false, true])
            {
                foreach (var name in (string[])["device status", "food", "profile"])
                {
                    data.Add(name, null, pulled);
                    data.Add(name, UuidId, pulled);
                    data.Add(name, "65a1b2c3d4e5f60718293a4b", pulled);
                }

                data.Add("meter status", null, pulled);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(DocumentDeletes))]
    public async Task ADeleteOfADocumentNocturneSent_RemovesItsCopy_AndNoOther(string name, string? id, bool pulled)
    {
        var kind = Document(name);
        await WriteUpstreamAsync(kind, kind.Document(_at.AddMinutes(30), 70));
        var neighbour = (await UpstreamAsync(kind)).Single();
        var document = kind.Document(_at, 40);
        if (id is not null)
            document["_id"] = id;
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));
        (await UpstreamAsync(kind)).Should().HaveCount(2);
        if (pulled)
            await SyncAsync();

        await DeleteAsync($"/api/v1/{kind.Collection}/{await StoredIdAsync(kind, 40)}");

        (await StoredAsync(kind)).Select(d => kind.Read(d)).Should().NotContain(40);
        (await UpstreamAsync(kind)).Should().ContainSingle().Which.ToJsonString().Should().Be(neighbour.ToJsonString());
    }

    private async Task<string> StoredIdAsync(Kind kind, double value) =>
        (string)(await StoredAsync(kind)).Single(d => kind.Read(d) == value)["_id"]!;

    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ADeleteThroughTheClassicSocket_RemovesTheCopyToo(string name)
    {
        var kind = Kinds[name];
        var id = await UploadAsync(kind, 40);

        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetServices<ILegacySocketCollection>()
                .Single(c => c.Name == kind.Collection).RemoveAsync(id, CancellationToken.None);
        }

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("device status", "/api/v3/devicestatus")]
    [InlineData("food", "/api/v3/food")]
    [InlineData("food", "/api/v4/foods")]
    [InlineData("profile", "/api/v3/profile")]
    public async Task ADeleteThroughANewerApi_RemovesTheCopyToo(string name, string route)
    {
        var id = await UploadAsync(Kinds[name], 40);

        await DeleteAsync($"{route}/{id}");

        (await StoredAsync(Kinds[name])).Should().BeEmpty();
        (await UpstreamAsync(Kinds[name])).Should().BeEmpty();
    }

    /// <summary>The v1 and v3 endpoints give a status without an id one, and a connector may store it with none.</summary>
    [Fact]
    public async Task ADeleteOfAStatusStoredWithoutAnId_RemovesItsCopy()
    {
        var kind = Kinds["device status"];
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(
                [new DeviceStatus { Device = OtherApp, Mills = _at.ToUnixTimeMilliseconds(), Uploader = new UploaderStatus { Battery = 40 } }]);
        }

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.UploaderSnapshots.SingleAsync()).LegacyId.Should().BeNull();
        (await OneUpstreamAsync(kind)).Should().Be(40);

        await DeleteAsync($"/api/v1/devicestatus/{await StoredIdAsync(kind, 40)}");

        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("device status")]
    [InlineData("meter status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ADeleteAfterAnEdit_RemovesTheEditedCopy(string name)
    {
        var kind = Document(name);
        await UploadAsync(kind, 40);
        await EditAsync(kind, 45);
        (await OneUpstreamAsync(kind)).Should().Be(45);

        await DeleteAsync($"/api/v1/{kind.Collection}/{await StoredIdAsync(kind, 45)}");

        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("device status", false)]
    [InlineData("device status", true)]
    [InlineData("food", false)]
    [InlineData("food", true)]
    [InlineData("profile", false)]
    [InlineData("profile", true)]
    public async Task ADeleteOfAPulledDocument_LeavesWhatNightscoutHolds(string name, bool edited)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        if (edited)
            await EditAsync(kind, 45);
        var held = await UpstreamAsync(kind);
        var writes = _upstream.Writes.Count;

        await DeleteAsync($"/api/v1/{kind.Collection}/{(string)(await StoredAsync(kind)).Single()["_id"]!}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Select(d => d.ToJsonString()).Should().Equal(held.Select(d => d.ToJsonString()));
        _upstream.Writes.Should().HaveCount(writes);
    }

    /// <summary>Nightscout has no update of a status, so what an edit of an imported one leaves there is all that is left of the original.</summary>
    [Fact]
    public async Task ADeleteOfAnImportedStatusEditedHere_LeavesWhatTookThePlaceOfTheOriginal()
    {
        var kind = Kinds["device status"];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        var original = (string)(await UpstreamAsync(kind)).Single()["_id"]!;
        await using (var scope = OpenScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().ImportDeviceStatusesAsync(
                [new DeviceStatus { Id = original, Device = OtherApp, Mills = _at.ToUnixTimeMilliseconds(), Uploader = new UploaderStatus { Battery = 40 } }],
                DataSources.NightscoutApiImport);
        }

        await EditAsync(kind, 45);
        (await OneUpstreamAsync(kind)).Should().Be(45);

        await DeleteAsync($"/api/v1/devicestatus/{await StoredIdAsync(kind, 45)}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await OneUpstreamAsync(kind)).Should().Be(45);
    }

    /// <summary>A status that the extras alone store is one of the site too, by the source its row names.</summary>
    [Theory]
    [InlineData(false, 40)]
    [InlineData(true, 45)]
    public async Task ADeleteOfAPulledStatusWithoutASnapshot_LeavesWhatNightscoutHolds(bool edited, double held)
    {
        await WriteUpstreamAsync(MeterStatus, MeterStatus.Document(_at, 40));
        await SyncAsync();
        if (edited)
            await EditAsync(MeterStatus, 45);
        (await OneUpstreamAsync(MeterStatus)).Should().Be(held);

        await DeleteAsync($"/api/v1/devicestatus/{await StoredIdAsync(MeterStatus, held)}");
        await SyncAsync();

        (await StoredAsync(MeterStatus)).Should().BeEmpty();
        (await OneUpstreamAsync(MeterStatus)).Should().Be(held);
    }

    [Fact]
    public async Task AnEditOfAPulledStatusWithoutASnapshot_IsSentOnce_AndItsPullBackChangesNothing()
    {
        await WriteUpstreamAsync(MeterStatus, MeterStatus.Document(_at, 40));
        await SyncAsync();
        await EditAsync(MeterStatus, 45);
        var writes = _upstream.Writes.Count;

        await SyncAsync();
        await SyncAsync(Sync.FromYesterday);
        await SyncAsync(Sync.Ranged);

        (await OneStoredAsync(MeterStatus)).Should().Be(45);
        (await OneUpstreamAsync(MeterStatus)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);
    }

    /// <summary>An edit that adds a snapshot replaces the copy of the edit before it, which it can name by the id it has then only.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AStatusWithoutASnapshotThatAnEditGivesOne_StaysOneDocumentAndOneStatus(bool pulled, bool refused)
    {
        if (pulled)
        {
            await WriteUpstreamAsync(MeterStatus, MeterStatus.Document(_at, 40));
            await SyncAsync();
        }
        else
        {
            await UploadAsync(MeterStatus, 40);
        }

        await EditAsync(MeterStatus, 45);
        var id = await StoredIdAsync(MeterStatus, 45);
        var withUploader = MeterStatus.Document(_at, 50);
        withUploader["app"] = OtherApp;
        withUploader["uploader"] = new JsonObject { ["battery"] = 60 };
        _upstream.Refuses = refused ? _ => true : null;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v3/devicestatus/{id}", withUploader);
        _upstream.Refuses = null;
        (await OneUpstreamAsync(MeterStatus)).Should().Be(refused ? 45 : 50);

        await SyncAsync();
        (await StoredAsync(MeterStatus)).Should().ContainSingle("the sync finds the copy, whichever edit it holds");
        await SyncAsync(Sync.Ranged);
        var stored = (await StoredAsync(MeterStatus)).Should().ContainSingle().Subject;

        await DeleteAsync($"/api/v1/devicestatus/{(string)stored["_id"]!}");
        await SyncAsync(Sync.Ranged);
        (await StoredAsync(MeterStatus)).Should().BeEmpty();
    }

    /// <summary>The extras such an edit leaves take the id of the original, and the source of the snapshot.</summary>
    [Fact]
    public async Task ADeleteOfAPulledStatusAnEditLeftWithoutASnapshot_LeavesWhatTookThePlaceOfTheOriginal()
    {
        var original = MeterStatus.Document(_at, 40);
        original["uploader"] = new JsonObject { ["battery"] = 60 };
        await WriteUpstreamAsync(MeterStatus, original);
        await SyncAsync();
        var id = await StoredIdAsync(MeterStatus, 40);
        var edited = MeterStatus.Document(_at, 45);
        edited["app"] = OtherApp;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v3/devicestatus/{id}", edited);
        (await OneUpstreamAsync(MeterStatus)).Should().Be(45);

        await DeleteAsync($"/api/v1/devicestatus/{await StoredIdAsync(MeterStatus, 45)}");

        (await StoredAsync(MeterStatus)).Should().BeEmpty();
        (await OneUpstreamAsync(MeterStatus)).Should().Be(45);
    }

    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ADeleteOfADocumentNightscoutRefused_SendsNothing(string name)
    {
        var kind = Kinds[name];
        _upstream.Refuses = _ => true;
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(kind.Document(_at, 40)));
        _upstream.Refuses = null;

        await DeleteAsync($"/api/v1/{kind.Collection}/{await StoredIdAsync(kind, 40)}");

        (await StoredAsync(kind)).Should().BeEmpty();
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>A migration stores the documents of an export and sends none of them, so an edit goes onto the original.</summary>
    [Theory]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ADeleteOfAnImportedDocumentEditedHere_LeavesTheOriginal(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        _upstream.Refuses = _ => true;
        await SendAsync(
            AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray((await UpstreamAsync(kind)).Single().DeepClone()));
        _upstream.Refuses = null;
        await ResendAsync(kind, 42);
        await EditAsync(kind, 45);
        (await OneUpstreamAsync(kind)).Should().Be(45);

        await DeleteAsync($"/api/v1/{kind.Collection}/{await StoredIdAsync(kind, 45)}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await OneUpstreamAsync(kind)).Should().Be(45);
    }

    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ADeleteNightscoutRefuses_StandsHere(string name)
    {
        var kind = Kinds[name];
        var id = await UploadAsync(kind, 40);
        _upstream.Refuses = write => write.Method == "DELETE";

        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await OneUpstreamAsync(kind)).Should().Be(40);
    }

    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ABulkDelete_StaysHere(string name)
    {
        var kind = Kinds[name];
        await UploadAsync(kind, 40);

        if (name == "profile")
        {
            await using var scope = OpenScope();
            (await scope.ServiceProvider.GetRequiredService<IProfileWriteService>().PruneProfilesAsync(0)).Should().Be(1);
        }
        else
        {
            await DeleteAsync($"/api/v1/{kind.Collection}?{(name == "food" ? "find[name]=Porridge" : AnyCreatedAt)}");
        }

        await AssertStaysUpstreamAsync(kind);
    }

    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task AnUploadThatTakesADocumentBack_StaysHere(string name)
    {
        var kind = Kinds[name];
        var document = kind.Document(_at, 40);
        document["_id"] = await UploadAsync(kind, 40, MongoObjectId.NewObjectId());
        document["isValid"] = false;

        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));

        await AssertStaysUpstreamAsync(kind);
    }

    /// <summary>A sweep of the statuses their source no longer has.</summary>
    [Fact]
    public async Task ASweepOfAConnectorsStatuses_StaysHere()
    {
        const string source = "sweeping-connector";
        var kind = Kinds["device status"];
        var id = await UploadAsync(kind, 40, MongoObjectId.NewObjectId());
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.UploaderSnapshots.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            (await publisher.Device.DeleteDeviceStatusesAsync(source, new HashSet<string> { id })).Should().Be(1);
        }

        await AssertStaysUpstreamAsync(kind);
    }

    /// <summary>The cleanup deletes the copies of one pump status stored without an id and keeps the earliest stored.</summary>
    [Fact]
    public async Task TheCleanupOfTandemsCopies_StaysHere()
    {
        var kind = new Kind("devicestatus", AnyCreatedAt, ["pump", "reservoir"], (at, v) => new JsonObject
        {
            ["created_at"] = Iso(at),
            ["device"] = OtherApp,
            ["pump"] = new JsonObject { ["reservoir"] = v },
        });
        for (var i = 0; i < 2; i++)
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/devicestatus", new JsonArray(kind.Document(_at, 40)));
        (await UpstreamAsync(kind)).Should().HaveCount(2);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.PumpSnapshots.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, TandemRedate.Source).SetProperty(r => r.LegacyId, (string?)null));

        await using (var scope = OpenScope())
        {
            var report = await ActivatorUtilities.CreateInstance<TandemSnapshotDedupe>(scope.ServiceProvider)
                .RunAsync(null, null, apply: true, CancellationToken.None, CancellationToken.None);
            report.Deleted.Should().Be(1, "{0}", report);
        }

        (await UpstreamAsync(kind)).Should().HaveCount(2);
        _upstream.Writes.Should().NotContain(w => w.Method == "DELETE");
    }

    private async Task AssertStaysUpstreamAsync(Kind kind)
    {
        (await StoredAsync(kind)).Should().BeEmpty();
        (await OneUpstreamAsync(kind)).Should().Be(40);
        _upstream.Writes.Should().NotContain(w => w.Method == "DELETE");
    }

    /// <remarks>Each hour's has a value of its own, as an upload that equals the newest profile is not stored.</remarks>
    private Task UploadProfilesAsync(int hour, string defaultProfile, params string[] names)
    {
        var document = Kinds["profile"].Document(_at.AddHours(hour - 24), 4 + hour);
        var store = document["store"]!["Default"]!;
        document["defaultProfile"] = defaultProfile;
        document["store"] = new JsonObject(names.Select(name => KeyValuePair.Create<string, JsonNode?>(name, store.DeepClone())));
        return SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/profile", new JsonArray(document));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteProfile_RemovesEachDocumentItEmpties_AndTheOthersWithTheirLastProfile(bool pulled)
    {
        for (var version = 0; version < 3; version++)
            await UploadProfilesAsync(version, "Night", "Night");
        await UploadProfilesAsync(3, "Day", "Day", "Night");
        await UploadProfilesAsync(4, "Sport", "Sport");
        (await UpstreamAsync(Kinds["profile"])).Should().HaveCount(5);
        if (pulled)
            await SyncAsync();

        await DeleteAsync("/api/v4/profile/by-name/Night");

        _upstream.Writes.Count(w => w.Method == "DELETE").Should().Be(3);
        (await UpstreamStoresAsync()).Should().BeEquivalentTo("Day,Night", "Sport");

        await DeleteAsync("/api/v4/profile/by-name/Day");

        (await UpstreamStoresAsync()).Should().Equal("Sport");
    }

    [Fact]
    public async Task DeleteProfile_LeavesTheDocumentsNightscoutHadItself()
    {
        var pulled = Kinds["profile"].Document(_at.AddHours(-24), 4);
        pulled["store"] = new JsonObject { ["Night"] = pulled["store"]!["Default"]!.DeepClone() };
        pulled["defaultProfile"] = "Night";
        await WriteUpstreamAsync(Kinds["profile"], pulled);
        await SyncAsync();
        await UploadProfilesAsync(1, "Day", "Day");

        await DeleteAsync("/api/v4/profile/by-name/Night");

        (await StoredAsync(Kinds["profile"])).Should().ContainSingle();
        (await UpstreamStoresAsync()).Should().BeEquivalentTo("Night", "Day");
    }

    private async Task<List<string>> UpstreamStoresAsync() =>
        [.. (await UpstreamAsync(Kinds["profile"])).Select(d => string.Join(',', d["store"]!.AsObject().Select(s => s.Key).Order()))];

    [Fact]
    public async Task DeleteProfile_StandsWhenNightscoutRefusesItsDeletes()
    {
        await UploadProfilesAsync(0, "Night", "Night");
        await UploadProfilesAsync(1, "Night", "Night");
        await UploadProfilesAsync(2, "Day", "Day");
        _upstream.Refuses = write => write.Method == "DELETE";

        await DeleteAsync("/api/v4/profile/by-name/Night");

        (await StoredAsync(Kinds["profile"])).Should().ContainSingle();
        (await UpstreamStoresAsync()).Should().HaveCount(3);
    }
}
