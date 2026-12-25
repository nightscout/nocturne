using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The whole circle against a real Nightscout: another app writes a document there, the connector pulls it,
/// a client changes it through Nocturne's own API, write-back sends the change, and the connector pulls the
/// result. A pull sends nothing for any kind of record. A change is sent once and comes back as its echo. A
/// change made at Nightscout afterwards is applied.
/// </summary>
[Trait("Category", "Integration")]
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output), IClassFixture<TNightscout>
    where TNightscout : WriteBackFingerprintNightscout
{
    private const string Connector = "nightscout";
    private const string OtherApp = "other-app";

    private readonly InMemoryConnectorStateStore _state = new();
    private readonly DateTimeOffset _at = new(DateTimeOffset.UtcNow.AddHours(-3).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
    private RecordingNightscout _upstream = null!;

    private NightscoutContainer Nightscout => nightscout.Container;

    private static bool IsOldest => typeof(TNightscout) == typeof(OldestWriteBackNightscout);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Nightscout.CleanupDataAsync();
        _upstream = await RecordingNightscout.StartAsync(Nightscout.BaseUrl);

        // Every test writes as the same tenant, and one that had sends refused leaves its breaker open.
        Fixture.Services.GetRequiredService<NightscoutCircuitBreaker>().RecordSuccess(Fixture.TenantId);
        await using var scope = OpenScope();
        var configuration = scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>();
        await configuration.SaveConfigurationAsync(
            Connector, JsonSerializer.SerializeToDocument(new { enabled = true, url = _upstream.Url, writeBackEnabled = true }));
        await configuration.SaveSecretsAsync(Connector, new() { ["apiSecret"] = NightscoutContainer.ApiSecret }, null, null);
    }

    public override async Task DisposeAsync()
    {
        await using (var scope = OpenScope())
            await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>().DeleteConfigurationAsync(Connector);
        await _upstream.DisposeAsync();
        await base.DisposeAsync();
    }

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:write-back-pulled-records");

    /// <summary>One kind of record, as another app writes it and as each side serves it.</summary>
    /// <param name="Collection">The v1 collection, on both sides.</param>
    /// <param name="Query">What narrows a read of the collection to the kind's records.</param>
    /// <param name="Value">The field a test changes, as a path of property names.</param>
    private sealed record Kind(string Collection, string Query, string[] Value, Func<DateTimeOffset, double, JsonObject> Document)
    {
        public JsonObject With(JsonObject document, double value)
        {
            var changed = document.DeepClone().AsObject();
            JsonNode node = changed;
            foreach (var name in Value[..^1])
                node = node[name]!;
            node[Value[^1]] = value;
            return changed;
        }

        public double? Read(JsonNode document)
        {
            JsonNode? node = document;
            foreach (var name in Value)
                node = node?[name];
            return node is null ? null : double.Parse(node.ToString(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static JsonObject Entry(DateTimeOffset at, string type) => new()
    {
        ["type"] = type,
        ["date"] = at.ToUnixTimeMilliseconds(),
        ["dateString"] = Iso(at),
        ["device"] = OtherApp,
    };

    private static JsonObject Dated(DateTimeOffset at) => new() { ["created_at"] = Iso(at), ["enteredBy"] = OtherApp };

    private static T And<T>(T document, Action<T> fill)
    {
        fill(document);
        return document;
    }

    private const string AnyCreatedAt = "find[created_at][$gte]=2000-01-01T00:00:00.000Z";

    private static readonly IReadOnlyDictionary<string, Kind> Kinds = new Dictionary<string, Kind>
    {
        ["sgv"] = new("entries", "find[type]=sgv&find[date][$gte]=0", ["sgv"], (at, v) => And(Entry(at, "sgv"), d =>
        {
            d["sgv"] = v;
            d["direction"] = "Flat";
            d["noise"] = 1;
            d["filtered"] = 151234.5;
        })),
        ["mbg"] = new("entries", "find[type]=mbg&find[date][$gte]=0", ["mbg"], (at, v) => And(Entry(at, "mbg"), d => d["mbg"] = v)),
        ["cal"] = new("entries", "find[type]=cal&find[date][$gte]=0", ["slope"], (at, v) => And(Entry(at, "cal"), d =>
        {
            d["slope"] = v;
            d["intercept"] = 30000.25;
            d["scale"] = 1;
        })),
        ["treatment"] = new("treatments", AnyCreatedAt, ["insulin"], (at, v) => And(Dated(at), d =>
        {
            d["eventType"] = "Correction Bolus";
            d["insulin"] = v;
        })),
        ["extended bolus"] = new("treatments", AnyCreatedAt, ["relative"], (at, v) => And(Dated(at), d =>
        {
            d["eventType"] = "Combo Bolus";
            d["splitNow"] = 0;
            d["splitExt"] = 100;
            d["enteredinsulin"] = 1.5;
            d["relative"] = v;
            d["duration"] = 90;
        })),
        ["target"] = new("treatments", AnyCreatedAt, ["duration"], (at, v) => And(Dated(at), d =>
        {
            d["eventType"] = "Temporary Target";
            d["targetTop"] = 140;
            d["targetBottom"] = 120;
            d["duration"] = v;
        })),
        ["activity"] = new("activity", AnyCreatedAt, ["duration"], (at, v) => And(Dated(at), d =>
        {
            d["type"] = "running";
            d["duration"] = v;
            d["calories"] = 120.50;
        })),
        ["heart rate"] = new("activity", AnyCreatedAt, ["bpm"], (at, v) => And(Dated(at), d =>
        {
            d["type"] = "hr-bpm";
            d["timeStamp"] = at.ToUnixTimeMilliseconds();
            d["bpm"] = v;
            d["accuracy"] = 1;
        })),
        ["steps"] = new("activity", AnyCreatedAt, ["metric"], (at, v) => And(Dated(at), d =>
        {
            d["type"] = "steps-total";
            d["timeStamp"] = at.ToUnixTimeMilliseconds();
            d["metric"] = v;
        })),
        ["sleep"] = new("activity", AnyCreatedAt, ["duration"], (at, v) => And(Dated(at), d =>
        {
            d["type"] = "sleep";
            d["duration"] = v;
        })),
        ["device status"] = new("devicestatus", AnyCreatedAt, ["uploader", "battery"], (at, v) => And(new JsonObject { ["created_at"] = Iso(at) }, d =>
        {
            d["device"] = OtherApp;
            d["uploader"] = new JsonObject { ["battery"] = v };
        })),
        ["food"] = new("food", "", ["carbs"], (_, v) => new JsonObject
        {
            ["type"] = "food",
            ["name"] = "Porridge",
            ["category"] = "Breakfast",
            ["portion"] = 100,
            ["unit"] = "g",
            ["carbs"] = v,
        }),
        ["profile"] = new("profile", "", ["store", "Default", "dia"], (at, v) => new JsonObject
        {
            ["defaultProfile"] = "Default",
            ["startDate"] = Iso(at),
            ["created_at"] = Iso(at),
            ["units"] = "mg/dl",
            ["store"] = new JsonObject
            {
                ["Default"] = new JsonObject
                {
                    ["dia"] = v,
                    ["timezone"] = "UTC",
                    ["units"] = "mg/dl",
                    ["basal"] = Schedule(0.8),
                    ["carbratio"] = Schedule(10),
                    ["sens"] = Schedule(50),
                    ["target_low"] = Schedule(100),
                    ["target_high"] = Schedule(120),
                },
            },
        }),
    };

    private static JsonArray Schedule(double value) =>
        [new JsonObject { ["time"] = "00:00", ["timeAsSeconds"] = 0, ["value"] = value }];

    public static TheoryData<string> EveryKind => [.. Kinds.Keys];

    public static TheoryData<string> Fingerprinted => ["sgv", "mbg", "cal", "treatment", "extended bolus", "target", "activity", "heart rate", "steps", "sleep"];

    private async Task<List<JsonObject>> ReadAsync(HttpClient client, Kind kind)
    {
        var query = kind.Query.Length > 0 ? $"?{kind.Query}&count=100" : "";
        var body = await client.GetStringAsync($"/api/v1/{kind.Collection}.json{query}");
        return [.. JsonNode.Parse(body)!.AsArray().Select(d => d!.AsObject())];
    }

    private Task<List<JsonObject>> UpstreamAsync(Kind kind) => ReadAsync(Nightscout.Client, kind);

    private Task<List<JsonObject>> StoredAsync(Kind kind) => ReadAsync(AuthenticatedClient, kind);

    private async Task<double?> OneUpstreamAsync(Kind kind) => kind.Read((await UpstreamAsync(kind)).Should().ContainSingle().Subject);

    private async Task<double?> OneStoredAsync(Kind kind) => kind.Read((await StoredAsync(kind)).Should().ContainSingle().Subject);

    private static async Task SendAsync(HttpClient client, HttpMethod method, string path, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue("{0} {1} answered {2}", method, path, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Another app writes a document at Nightscout, past Nocturne.</summary>
    private Task WriteUpstreamAsync(Kind kind, JsonObject document) => SendAsync(
        Nightscout.Client, HttpMethod.Post, $"/api/v1/{kind.Collection}",
        kind.Collection is "food" or "profile" ? document.DeepClone() : new JsonArray(document.DeepClone()));

    private static JsonObject Without(JsonObject document, string name)
    {
        var copy = document.DeepClone().AsObject();
        copy.Remove(name);
        return copy;
    }

    /// <summary>Changes the one document of <paramref name="kind"/> at Nightscout, as another app does.</summary>
    /// <remarks>
    /// An entry by a POST without its <c>_id</c>, the only change of one Nightscout has. Up to 15.0.6 a
    /// treatment too: it replaces the document of its time and type, where a PUT cannot reach one Nocturne
    /// created, which is held under a string <c>_id</c>.
    /// </remarks>
    private async Task ChangeUpstreamAsync(Kind kind, double value)
    {
        var changed = kind.With((await UpstreamAsync(kind)).Single(), value);
        if (kind.Collection == "entries" || (kind.Collection == "treatments" && IsOldest))
            await WriteUpstreamAsync(kind, Without(changed, "_id"));
        else
            await SendAsync(Nightscout.Client, HttpMethod.Put, $"/api/v1/{kind.Collection}", changed);
    }

    /// <summary>
    /// A sync of everything the connector pulls, its hourly reconcile due: the one it runs on its own, one a
    /// person starts a day back, or one of a chosen range.
    /// </summary>
    private async Task SyncAsync(Sync run = Sync.Scheduled)
    {
        _state.Resume.Clear();
        await using var scope = OpenScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IConnectorPublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_state);

        var connector = ActivatorUtilities.CreateInstance<NightscoutConnectorService>(
            services, new HttpClient(), publisher.Object, Mock.Of<IRetryDelayStrategy>());
        var config = await services.GetRequiredService<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>()
            .LoadForTenantAsync(CancellationToken.None);
        var now = DateTime.UtcNow;
        var result = await connector.SyncDataAsync(
            new SyncRequest
            {
                From = run == Sync.Scheduled ? null : now.AddDays(-1),
                To = run == Sync.Ranged ? now : null,
                DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.Profiles, SyncDataType.DeviceStatus, SyncDataType.Food, SyncDataType.Activity],
            },
            config, CancellationToken.None);
        result.Success.Should().BeTrue(result.Message);
    }

    /// <summary>A client changes the one record of <paramref name="kind"/> it reads from Nocturne, naming it by its id.</summary>
    private async Task EditAsync(Kind kind, double value)
    {
        var document = kind.With((await StoredAsync(kind)).Single(), value);
        var id = (string)document["_id"]!;
        if (kind.Collection == "devicestatus")
        {
            document["app"] = OtherApp;
            await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v3/devicestatus/{id}", document);
            return;
        }

        await SendAsync(
            AuthenticatedClient, HttpMethod.Put, kind.Collection == "entries" ? $"/api/v1/entries/{id}" : $"/api/v1/{kind.Collection}", document);
    }

    /// <summary>An uploader sends Nocturne the document it also wrote at Nightscout, changed, under the id it has there.</summary>
    private async Task ResendAsync(Kind kind, double value)
    {
        var document = kind.With((await UpstreamAsync(kind)).Single(), value);
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));
    }

    /// <summary>Whether what each row of <paramref name="kind"/> keeps of what was sent is the document Nightscout holds.</summary>
    private async Task AssertKeptIsHeldAsync(Kind kind)
    {
        var held = (await UpstreamAsync(kind)).Select(d => kind.Collection switch
        {
            "entries" => WriteBackFingerprint.Of(AsPulled<Entry>(d)),
            "treatments" => KeptFieldsFingerprint.Without(WriteBackFingerprint.Of(AsPulled<Treatment>(d))),
            _ => WriteBackFingerprint.Of(AsPulled<Activity>(d)),
        }).ToList();
        (await KeptAsync()).Select(k => k is null ? null : KeptFieldsFingerprint.Without(WriteBackFingerprint.Sends(k).First().Single()))
            .Should().BeEquivalentTo(held);
    }

    private static T AsPulled<T>(JsonObject document) =>
        JsonSerializer.Deserialize<T>(document.ToJsonString(), UpstreamIdentityJson.ReadOptions)!;

    private async Task<List<string?>> KeptAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = new List<string?>();
        foreach (var rows in Rows(db))
            kept.AddRange(await rows.Select(r => r.WriteBackSentFingerprint).ToListAsync());
        return kept;
    }

    private static IQueryable<IWriteBackFingerprinted>[] Rows(NocturneDbContext db) =>
        [db.SensorGlucose, db.MeterGlucose, db.Calibrations, db.Boluses, db.TempBasals, db.StateSpans, db.HeartRates, db.StepCounts, db.SleepSessions];

    /// <summary>Publishes copies Nightscout served earlier, as a pull that read them then and stores them only now.</summary>
    private async Task PullAsync(Kind kind, List<JsonObject> served)
    {
        await using var scope = OpenScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        const string source = DataSources.NightscoutConnector;
        var published = kind.Collection switch
        {
            "entries" => await publisher.Glucose.PublishEntriesAsync(Pulled<Entry>(), source, WriteOrigin.Live),
            "treatments" => await publisher.Treatments.PublishTreatmentsAsync(Pulled<Treatment>(), source, WriteOrigin.Live),
            _ => await publisher.Metadata.PublishActivityAsync(Pulled<Activity>(), source, WriteOrigin.Live),
        };
        published.Should().BeTrue();

        List<T> Pulled<T>() where T : ProcessableDocumentBase => [.. served.Select(document =>
        {
            var copy = AsPulled<T>(document);
            switch (copy)
            {
                case Entry entry: entry.DataSource = source; break;
                case Treatment treatment: treatment.DataSource = source; break;
                case Activity activity: activity.DataSource = source; break;
            }

            return copy;
        })];
    }

    private enum Sync
    {
        Scheduled,
        FromYesterday,
        Ranged,
    }

    private IEnumerable<RecordedUpstreamWrite> Sent => _upstream.Writes.Where(w => w.Method != "DELETE");

    [Theory]
    [MemberData(nameof(EveryKind))]
    public async Task APull_SendsNothing_OfAnythingItStores_Changes_OrFindsUnchanged(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));

        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(40);
        await SyncAsync();

        // Nightscout has no update of a device status.
        if (kind.Collection != "devicestatus")
        {
            await ChangeUpstreamAsync(kind, 45);
            await SyncAsync();
            (await OneStoredAsync(kind)).Should().Be(45);
            await SyncAsync();
        }

        _upstream.Writes.Should().BeEmpty();
    }

    public static TheoryData<string, string> Edits
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var kind in (string[])["sgv", "mbg", "cal", "treatment", "extended bolus", "target", "activity", "heart rate", "steps", "sleep", "device status", "food", "profile"])
                data.Add(kind, "by id");
            foreach (var kind in (string[])["sgv", "mbg", "cal", "treatment", "extended bolus", "target", "activity", "heart rate", "steps", "sleep", "device status", "food", "profile"])
                data.Add(kind, "sent again");
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task AChangeToAPulledRecord_IsSentOnce_AndItsPullBackSendsAndChangesNothing(string name, string how)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();

        await (how == "by id" ? EditAsync(kind, 45) : ResendAsync(kind, 45));

        (await OneUpstreamAsync(kind)).Should().Be(45);
        // Up to 15.0.6 a PUT of an activity stamps its own time of writing as created_at.
        if (kind.Collection is "treatments" or "devicestatus" || (kind.Collection == "activity" && !IsOldest))
            ((string?)(await UpstreamAsync(kind)).Single()["created_at"]).Should().Be(Iso(_at));
        Sent.Should().ContainSingle();
        var writes = _upstream.Writes.Count;
        if (kind.Collection is "entries" or "treatments" or "activity")
            await AssertKeptIsHeldAsync(kind);

        await SyncAsync();
        await SyncAsync(Sync.FromYesterday);
        await SyncAsync(Sync.Ranged);

        (await OneStoredAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);
    }

    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task APullOfTheFirstOfTwoEdits_LeavesTheSecond(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        var original = await UpstreamAsync(kind);
        await EditAsync(kind, 45);
        var first = await UpstreamAsync(kind);
        await EditAsync(kind, 50);
        var writes = _upstream.Writes.Count;

        await PullAsync(kind, first);
        (await OneStoredAsync(kind)).Should().Be(50);
        await PullAsync(kind, original);
        (await OneStoredAsync(kind)).Should().Be(50);
        await SyncAsync();

        (await OneStoredAsync(kind)).Should().Be(50);
        (await OneUpstreamAsync(kind)).Should().Be(50);
        _upstream.Writes.Should().HaveCount(writes);
    }

    /// <summary>
    /// A pull that read the copy an edit replaces and stores it while the edit's first send is under way,
    /// before Nightscout answers, is an echo: applying it would undo the edit here while Nightscout takes it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task APullOfTheCopyAnEditReplaces_DuringItsFirstSend_LeavesTheEdit(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        var original = await UpstreamAsync(kind);
        var pulled = 0;
        _upstream.WhileWriting = async _ =>
        {
            await PullAsync(kind, original);
            pulled++;
        };

        await EditAsync(kind, 45);

        _upstream.WhileWriting = null;
        pulled.Should().Be(1);
        (await OneStoredAsync(kind)).Should().Be(45);
        (await OneUpstreamAsync(kind)).Should().Be(45);
        var writes = _upstream.Writes.Count;
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);
    }

    public static TheoryData<string, string> RowsAnUpstreamChangeReaches
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var kind in (string[])["sgv", "mbg", "cal", "treatment", "extended bolus", "target", "activity", "heart rate", "steps"])
                foreach (var row in (string[])["pulled live", "pulled before", "edited and sent", "another uploader's"])
                    data.Add(kind, row);
            return data;
        }
    }

    /// <summary>
    /// Both earlier rows carry no fingerprint. A pull used to mark what it inserted live as written live,
    /// which an import did not.
    /// </summary>
    [Theory]
    [MemberData(nameof(RowsAnUpstreamChangeReaches))]
    public async Task ALaterChangeAtNightscout_IsApplied_AndSentNowhere(string name, string row)
    {
        var kind = Kinds[name];
        if (row == "another uploader's")
            await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(kind.Document(_at, 40)));
        else
            await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        if (row == "edited and sent")
            await EditAsync(kind, 42);
        if (row.StartsWith("pulled", StringComparison.Ordinal))
            await SetWrittenLiveAsync(row == "pulled live");
        var writes = _upstream.Writes.Count;

        await ChangeUpstreamAsync(kind, 45);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        await SyncAsync();

        (await OneStoredAsync(kind)).Should().Be(45);
        (await OneUpstreamAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);
    }

    public static TheoryData<string, string, bool> LeftoverFields
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var kind in (string[])["treatment", "target"])
            {
                foreach (var row in (string[])["pulled", "pulled before they were kept", "uploaded"])
                    data.Add(kind, row, row == "uploaded" || kind == "treatment");
            }

            return data;
        }
    }

    /// <summary>
    /// The edit's PUT replaces the whole document, so a field only the uploader set lasts because Nocturne keeps it,
    /// or, on a row stored before it did, because the edit takes it from the document it replaces.
    /// </summary>
    [Theory]
    [MemberData(nameof(LeftoverFields))]
    public async Task AFieldOnlyTheUploaderSet_SurvivesAnEditInNocturne(string name, string row, bool byPatch)
    {
        var kind = Kinds[name];
        var document = And(kind.Document(_at, 40), d =>
        {
            d["fpuID"] = "group-1";
            d["nested"] = new JsonObject { ["a"] = new JsonArray(1, 2.5, "b") };
        });
        if (row == "uploaded")
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document));
        else
            await WriteUpstreamAsync(kind, document);
        await SyncAsync();
        AssertHeld(await UpstreamAsync(kind), 40);
        if (row == "pulled before they were kept")
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            foreach (var bolus in await db.Boluses.ToListAsync())
                bolus.AdditionalPropertiesJson = null;
            foreach (var span in await db.StateSpans.ToListAsync())
                span.MetadataJson = Without(JsonNode.Parse(span.MetadataJson!)!.AsObject(), UploadedRest.Key).ToJsonString();
            await db.SaveChangesAsync();
        }
        else
        {
            AssertHeld(await StoredAsync(kind), 40);
        }

        if (byPatch)
        {
            var id = (string)(await StoredAsync(kind)).Single()["_id"]!;
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { [kind.Value[0]] = 45 });
        }
        else
        {
            await EditAsync(kind, 45);
        }

        AssertHeld(await UpstreamAsync(kind), 45);
        var writes = _upstream.Writes.Count;
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);

        void AssertHeld(List<JsonObject> documents, double value)
        {
            var held = documents.Should().ContainSingle().Subject;
            kind.Read(held).Should().Be(value);
            ((string?)held["fpuID"]).Should().Be("group-1");
            held["nested"]!.ToJsonString().Should().Be("""{"a":[1,2.5,"b"]}""");
        }
    }

    public static TheoryData<string, string> KeptFieldChanges
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var kind in (string[])["treatment", "target"])
                foreach (var row in (string[])["pulled", "uploaded", "edited", "added to"])
                    data.Add(kind, row);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(KeptFieldChanges))]
    public async Task AChangeAtNightscout_OfOnlyAFieldNocturneKeeps_IsApplied_AndTheNextEditSendsIt(string name, string row)
    {
        var kind = Kinds[name];
        var document = And(kind.Document(_at, 40), d =>
        {
            if (row != "added to")
                d["madeUp"] = 1;
        });
        if (row is "uploaded" or "added to")
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/treatments", new JsonArray(document));
        else
            await WriteUpstreamAsync(kind, document);
        await SyncAsync();
        if (row == "edited")
            await EditAsync(kind, 42);
        var writes = _upstream.Writes.Count;

        await ChangeKeptFieldUpstreamAsync(kind, 2);
        await SyncAsync();

        ((int?)(await StoredAsync(kind)).Should().ContainSingle().Subject["madeUp"]).Should().Be(2);
        _upstream.Writes.Should().HaveCount(writes);
        await EditAsync(kind, 45);
        var held = (await UpstreamAsync(kind)).Should().ContainSingle().Subject;
        (kind.Read(held), (int?)held["madeUp"]).Should().Be((45, 2));
        writes = _upstream.Writes.Count;
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().HaveCount(writes);
    }

    private async Task ChangeKeptFieldUpstreamAsync(Kind kind, int value)
    {
        var changed = (await UpstreamAsync(kind)).Single();
        changed["madeUp"] = value;
        if (IsOldest)
            await WriteUpstreamAsync(kind, Without(changed, "_id"));
        else
            await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/treatments", changed);
    }

    /// <summary>A pull of the document an edit replaced leaves the edit, on a row stamped before kept fields counted too.</summary>
    [Theory]
    [InlineData("treatment", false)]
    [InlineData("treatment", true)]
    [InlineData("target", false)]
    [InlineData("target", true)]
    public async Task APullOfAnEarlierSend_WithAKeptField_IsAnEcho(string name, bool stampedBefore)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, And(kind.Document(_at, 40), d => d["madeUp"] = 1));
        await SyncAsync();
        await EditAsync(kind, 45);
        var first = await UpstreamAsync(kind);
        if (stampedBefore)
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            foreach (var bolus in await db.Boluses.ToListAsync())
                bolus.WriteBackSentFingerprint = WithoutKeptFields(bolus.WriteBackSentFingerprint);
            foreach (var span in await db.StateSpans.ToListAsync())
                span.WriteBackSentFingerprint = WithoutKeptFields(span.WriteBackSentFingerprint);
            await db.SaveChangesAsync();
        }

        await EditAsync(kind, 50);
        var writes = _upstream.Writes.Count;

        await PullAsync(kind, first);
        (await OneStoredAsync(kind)).Should().Be(50);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(50);
        _upstream.Writes.Should().HaveCount(writes);

        static string? WithoutKeptFields(string? stored) =>
            stored is null ? null : System.Text.RegularExpressions.Regex.Replace(stored, @"\.[0-9a-f]*", "");
    }

    private async Task<string> UploadAsync(Kind kind, double value, string? id = null)
    {
        var document = kind.Document(_at, value);
        if (id is not null)
            document["_id"] = id;
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));
        (await OneUpstreamAsync(kind)).Should().Be(value);
        return (string)(await StoredAsync(kind)).Should().ContainSingle().Subject["_id"]!;
    }

    private async Task DeleteAsync(string path)
    {
        using var response = await AuthenticatedClient.DeleteAsync(path);
        response.IsSuccessStatusCode.Should().BeTrue("DELETE {0} answered {1}", path, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task ADeleteOfARecordNocturneSent_RemovesItsCopy_AndNoOther(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at.AddMinutes(30), 70));
        var neighbour = (await UpstreamAsync(kind)).Single();
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(kind.Document(_at, 40)));
        (await UpstreamAsync(kind)).Should().HaveCount(2);
        var id = (string)(await StoredAsync(kind)).Should().ContainSingle().Subject["_id"]!;

        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle().Which.ToJsonString().Should().Be(neighbour.ToJsonString());
    }

    public static TheoryData<string, string> NativeDeletes => new()
    {
        { "sgv", "glucose/sensor" }, { "mbg", "glucose/meter" }, { "cal", "glucose/calibrations" }, { "heart rate", "heartrate" },
        { "steps", "stepcount" }, { "sleep", "sleep/sessions" }, { "activity", "state-spans" }, { "activity", "activity" },
    };

    [Theory]
    [MemberData(nameof(NativeDeletes))]
    public Task ADeleteThroughTheV4Api_RemovesTheCopyToo(string name, string route) => DeleteNativelyAsync(name, route, pulled: false);

    /// <summary>The pull of the copy Nocturne sent does not make the record one the connector pulled.</summary>
    [Theory]
    [MemberData(nameof(NativeDeletes))]
    public Task ADeleteAfterThePullOfTheCopy_RemovesTheCopyToo(string name, string route) => DeleteNativelyAsync(name, route, pulled: true);

    private async Task DeleteNativelyAsync(string name, string route, bool pulled)
    {
        var kind = Kinds[name];
        await UploadAsync(kind, 40);
        if (pulled)
            await SyncAsync();
        Guid row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            row = (await Rows(db).ToAsyncEnumerable().SelectMany(rows => rows.Select(r => r.Id).AsAsyncEnumerable()).ToListAsync()).Single();

        await DeleteAsync($"/api/v4/{route}/{row}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>A heart rate or step count uploaded with no id goes upstream under its row's, by which a pull knows it.</summary>
    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task APullOfARecordUploadedWithNoId_StoresNoSecondOne(string name)
    {
        var kind = Kinds[name];
        await UploadAsync(kind, 40);
        var writes = _upstream.Writes.Count;

        await SyncAsync();

        (await OneStoredAsync(kind)).Should().Be(40);
        (await OneUpstreamAsync(kind)).Should().Be(40);
        _upstream.Writes.Should().HaveCount(writes);
    }

    /// <summary>A sweep of the records their source no longer holds, which no person asked for.</summary>
    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task ASystemDeleteOfARecordNocturneSent_StaysHere(string name)
    {
        const string source = "sweeping-connector";
        var kind = Kinds[name];
        var id = await UploadAsync(kind, 40, MongoObjectId.NewObjectId());
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.SensorGlucose.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.MeterGlucose.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.Calibrations.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.TempBasals.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.StateSpans.ExecuteUpdateAsync(u => u.SetProperty(r => r.Source, source));
            await db.HeartRates.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            await db.StepCounts.ExecuteUpdateAsync(u => u.SetProperty(r => r.DataSource, source));
            IQueryable<string?>[] legacyIds =
            [
                db.SensorGlucose.Select(r => r.LegacyId), db.MeterGlucose.Select(r => r.LegacyId), db.Calibrations.Select(r => r.LegacyId),
                db.Boluses.Select(r => r.LegacyId), db.TempBasals.Select(r => r.LegacyId), db.StateSpans.Select(r => r.LegacyId),
            ];
            foreach (var stored in legacyIds)
                id = await stored.SingleOrDefaultAsync() ?? id;
        }

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            var ids = new HashSet<string> { id };
            var swept = kind.Collection switch
            {
                "entries" => await publisher.Glucose.DeleteEntriesAsync(source, ids),
                "treatments" => await publisher.Treatments.DeleteTreatmentsAsync(source, ids),
                _ when name == "sleep" => await scope.ServiceProvider.GetRequiredService<ISleepSessionRepository>()
                    .DeleteSessionAsync(Guid.Parse(id)) ? 1 : 0,
                _ => await publisher.Metadata.DeleteActivityAsync(source, ids),
            };
            swept.Should().Be(1);
        }

        (await StoredAsync(kind)).Should().BeEmpty();
        (await OneUpstreamAsync(kind)).Should().Be(40);
        _upstream.Writes.Should().NotContain(w => w.Method == "DELETE");
    }

    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task ADeleteOfAPulledRecord_LeavesNightscoutsOriginal(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        await EditAsync(kind, 45);
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;

        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
        _upstream.Writes.Should().NotContain(w => w.Method == "DELETE");
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("heart rate")]
    [InlineData("target")]
    public async Task ADeleteOfARecordWhoseSendNightscoutRefused_SendsNothing(string name)
    {
        var kind = Kinds[name];
        _upstream.Refuses = _ => true;
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(kind.Document(_at, 40)));
        _upstream.Refuses = null;
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;

        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");

        (await StoredAsync(kind)).Should().BeEmpty();
        _upstream.Writes.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Fingerprinted))]
    public async Task ARecordWhoseUpstreamDeleteFailed_IsNotPulledBack(string name)
    {
        var kind = Kinds[name];
        var id = await UploadAsync(kind, 40);
        _upstream.Refuses = write => write.Method == "DELETE";
        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");
        (await OneUpstreamAsync(kind)).Should().Be(40);

        await SyncAsync();

        (await StoredAsync(kind)).Should().BeEmpty();
    }

    /// <summary>A migration stores the documents of an export and sends none of them.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("activity")]
    [InlineData("heart rate")]
    public async Task ADeleteOfAnImportedRecordNocturneEdited_LeavesTheOriginal(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        _upstream.Refuses = _ => true;
        await SendAsync(
            AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray((await UpstreamAsync(kind)).Single().DeepClone()));
        _upstream.Refuses = null;
        await EditAsync(kind, 45);
        (await OneUpstreamAsync(kind)).Should().Be(45);
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;

        await DeleteAsync($"/api/v1/{kind.Collection}/{id}");

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
    }

    private async Task SetWrittenLiveAsync(bool live)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await db.SensorGlucose.ExecuteUpdateAsync(u => u.SetProperty(r => r.WrittenLive, live));
        await db.MeterGlucose.ExecuteUpdateAsync(u => u.SetProperty(r => r.WrittenLive, live));
        await db.Calibrations.ExecuteUpdateAsync(u => u.SetProperty(r => r.WrittenLive, live));
        await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(r => r.WrittenLive, live));
        await db.StateSpans.ExecuteUpdateAsync(u => u.SetProperty(r => r.WrittenLive, live));
    }

    /// <summary>
    /// A document Nocturne sent, which Nightscout held, changed and then went back to. For an hour it cannot
    /// be told from a pull that read it before the change, so it changes nothing. After that it is applied.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("treatment")]
    [InlineData("activity")]
    [InlineData("heart rate")]
    [InlineData("steps")]
    public async Task AChangeAtNightscoutBackToWhatNocturneSent_IsAppliedOnceItCanBeNoStalePull(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        await EditAsync(kind, 45);
        await ChangeUpstreamAsync(kind, 50);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(50);

        await ChangeUpstreamAsync(kind, 45);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(50);

        await AgeKeptAsync();
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        Sent.Should().ContainSingle();
    }

    /// <summary>Moves what the rows keep back past the life of an earlier send.</summary>
    private async Task AgeKeptAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var aged = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        foreach (var rows in Rows(db))
        {
            foreach (var row in await rows.AsTracking().Where(r => r.WriteBackSentFingerprint != null).ToListAsync())
                row.WriteBackSentFingerprint = System.Text.RegularExpressions.Regex.Replace(row.WriteBackSentFingerprint!, "[0-9]{10}@", $"{aged}@");
        }

        await db.SaveChangesAsync();
    }

    public static TheoryData<string, string> SourceClaims => new()
    {
        { "sgv", "v1" }, { "sgv", "v3" }, { "treatment", "v1" }, { "treatment", "v3" }, { "activity", "v1" }, { "device status", "v1" },
        { "device status", "v3" }, { "food", "v3" },
    };

    [Theory]
    [MemberData(nameof(SourceClaims))]
    public async Task AnUploadThatNamesTheConnectorAsItsSource_IsNoPull(string name, string version)
    {
        var kind = Kinds[name];
        var document = kind.Document(_at, 40);
        document["data_source"] = DataSources.NightscoutConnector;
        if (version == "v3")
        {
            document["app"] = OtherApp;
            document["date"] = _at.ToUnixTimeMilliseconds();
        }

        await SendAsync(
            AuthenticatedClient, HttpMethod.Post, $"/api/{version}/{kind.Collection}", version == "v1" ? new JsonArray(document) : document);

        (await OneUpstreamAsync(kind)).Should().Be(40);
        Sent.Should().ContainSingle();
    }

    public static TheoryData<string, string> Moves => new()
    {
        { "pulled", "time" }, { "pulled", "type" }, { "uploaded", "time" }, { "uploaded", "type" },
    };

    /// <summary>Nightscout has no update of an entry, and a POST that moves one stores a second.</summary>
    [Theory]
    [MemberData(nameof(Moves))]
    public async Task AnEntryMovedToAnotherTimeOrType_LeavesOneEntry_AndItsNeighbourAlone(string origin, string moved)
    {
        var kind = Kinds["sgv"];
        await WriteUpstreamAsync(kind, kind.Document(_at.AddMinutes(20), 110));
        var neighbour = (await UpstreamAsync(kind)).Single();
        if (origin == "pulled")
            await WriteUpstreamAsync(kind, And(kind.Document(_at, 100), d => d["uploaderOnly"] = "kept"));
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/entries", new JsonArray(kind.Document(_at, 100)));
        await SyncAsync();
        var edit = (await StoredAsync(kind)).Single(d => kind.Read(d) == 100);
        var id = (string)edit["_id"]!;
        var to = moved == "time" ? _at.AddMinutes(7) : _at;
        edit["date"] = to.ToUnixTimeMilliseconds();
        edit["mills"] = to.ToUnixTimeMilliseconds();
        edit["dateString"] = Iso(to);
        if (moved == "type")
        {
            edit["type"] = "mbg";
            edit["mbg"] = 100;
            edit.Remove("sgv");
        }

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v1/entries/{id}", edit);

        var held = await UpstreamAsync(Kinds["sgv"] with { Query = "find[date][$gte]=0" });
        held.Should().HaveCount(2);
        held.Single(d => (string)d["_id"]! == (string)neighbour["_id"]!).ToJsonString().Should().Be(neighbour.ToJsonString());
        var other = held.Single(d => (string)d["_id"]! != (string)neighbour["_id"]!);
        ((long)other["date"]!).Should().Be(to.ToUnixTimeMilliseconds());
        ((string)other["type"]!).Should().Be(moved == "type" ? "mbg" : "sgv");
        if (origin == "pulled")
            ((string?)other["uploaderOnly"]).Should().Be("kept", "Nocturne does not store it, and the copy that held it is gone");
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            IQueryable<IWriteBackFingerprinted> movedRows = moved == "type"
                ? db.MeterGlucose.Where(r => r.Mgdl == 100)
                : db.SensorGlucose.Where(r => r.Mgdl == 100);
            var kept = await movedRows.Select(r => r.WriteBackSentFingerprint).SingleAsync();
            WriteBackFingerprint.Sends(kept!).First().Should().Equal(WriteBackFingerprint.Of(AsPulled<Entry>(other)));
        }

        var writes = _upstream.Writes.Count;
        await SyncAsync();
        _upstream.Writes.Should().HaveCount(writes);
        (await UpstreamAsync(Kinds["sgv"] with { Query = "find[date][$gte]=0" })).Should().HaveCount(2);
    }

    /// <summary>
    /// A move whose delete of the old copy failed leaves both copies at Nightscout. The old copy stays a send
    /// Nightscout may hold, so a pull of it, however late, is an echo and leaves the move.
    /// </summary>
    [Fact]
    public async Task AMoveWhoseOldCopyCouldNotBeDeleted_StaysWhenThatCopyIsPulledLate()
    {
        var kind = Kinds["sgv"];
        await WriteUpstreamAsync(kind, kind.Document(_at, 100));
        await SyncAsync();
        var original = await UpstreamAsync(kind);
        var edit = (await StoredAsync(kind)).Single();
        var to = _at.AddMinutes(7);
        edit["date"] = to.ToUnixTimeMilliseconds();
        edit["mills"] = to.ToUnixTimeMilliseconds();
        edit["dateString"] = Iso(to);
        _upstream.Refuses = write => write.Method == "DELETE";

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v1/entries/{(string)edit["_id"]!}", edit);

        _upstream.Refuses = null;
        (await UpstreamAsync(kind)).Should().HaveCount(2);
        await AgeKeptAsync();
        await PullAsync(kind, original);
        await SyncAsync();
        var stored = (await StoredAsync(kind)).Should().ContainSingle().Subject;
        ((long)stored["date"]!).Should().Be(to.ToUnixTimeMilliseconds());
        _upstream.Writes.Should().ContainSingle("the pull sends nothing");
    }

    /// <summary>
    /// An entry Nightscout holds twice, under its id and as the <c>identifier</c> of another copy. A refused edit
    /// that moves it off both keeps both as what Nightscout holds, each a send of its own and not the halves of a
    /// split, so a pull of either changes nothing and a later change made at Nightscout to one of them is applied.
    /// </summary>
    [Fact]
    public async Task AnEntryHeldTwice_WhoseEditNightscoutRefused_TakesALaterChangeAtNightscout()
    {
        var kind = Kinds["sgv"];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        var id = (string)(await UpstreamAsync(kind)).Single()["_id"]!;
        await WriteUpstreamAsync(kind, And(kind.Document(_at.AddMinutes(-1), 40), d => d["identifier"] = id));
        await SyncAsync();
        var edit = kind.With((await StoredAsync(kind)).Should().ContainSingle().Subject, 45);
        var to = _at.AddMinutes(7);
        edit["date"] = to.ToUnixTimeMilliseconds();
        edit["mills"] = to.ToUnixTimeMilliseconds();
        edit["dateString"] = Iso(to);
        _upstream.Refuses = _ => true;

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v1/entries/{id}", edit);

        _upstream.Refuses = null;
        var kept = (await KeptAsync()).Should().ContainSingle(k => k != null).Subject!;
        WriteBackFingerprint.SendAccepted(kept).Should().BeFalse();
        WriteBackFingerprint.Sends(kept).Should().HaveCount(3).And.OnlyContain(send => send.Length == 1);
        await SyncAsync();
        (await OneStoredAsync(kind)).Should().Be(45);
        var held = (await UpstreamAsync(kind)).Single(d => (string)d["_id"]! == id);
        await WriteUpstreamAsync(kind, Without(kind.With(held, 50), "_id"));

        await SyncAsync();

        (await OneStoredAsync(kind)).Should().Be(50);
        _upstream.Writes.Should().BeEmpty();
    }

    /// <summary>
    /// A send Nightscout refused leaves the edit in Nocturne, and the copy it was to replace is kept as what
    /// Nightscout holds. A pull of that copy, by any sync, is an echo and changes nothing. A change made at
    /// Nightscout is applied over the edit, and the next edit is sent.
    /// </summary>
    [Theory]
    [InlineData("sgv", "changed")]
    [InlineData("treatment", "changed")]
    [InlineData("activity", "changed")]
    [InlineData("sgv", "edited again")]
    [InlineData("treatment", "edited again")]
    [InlineData("activity", "edited again")]
    public async Task AnEditNightscoutRefused_StaysHere_UntilNightscoutChangesOrTheNextEditIsSent(string name, string then)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        _upstream.Refuses = _ => true;

        await EditAsync(kind, 45);

        _upstream.Refuses = null;
        (await OneUpstreamAsync(kind)).Should().Be(40);
        await SyncAsync();
        await SyncAsync(Sync.Ranged);
        (await OneStoredAsync(kind)).Should().Be(45);
        _upstream.Writes.Should().BeEmpty();

        if (then == "changed")
        {
            await ChangeUpstreamAsync(kind, 50);
            await SyncAsync();
            (await OneStoredAsync(kind)).Should().Be(50);
            _upstream.Writes.Should().BeEmpty();
        }
        else
        {
            await EditAsync(kind, 46);
            (await OneUpstreamAsync(kind)).Should().Be(46);
            Sent.Should().ContainSingle();
        }
    }
}

public sealed class OldestWriteBackNightscout() : WriteBackFingerprintNightscout("nightscout/cgm-remote-monitor:15.0.6");

[Collection(ApiIntegrationShards.Eight)]
public sealed class WriteBackPulledRecordsPinnedNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackPulledRecordsNightscoutIntegrationTests<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output);

[Collection(ApiIntegrationShards.Eight)]
public sealed class WriteBackPulledRecordsOldestNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, OldestWriteBackNightscout nightscout, ITestOutputHelper output)
    : WriteBackPulledRecordsNightscoutIntegrationTests<OldestWriteBackNightscout>(fixture, nightscout, output);
