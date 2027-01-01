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
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A real Nightscout and the connector between it and Nocturne, for the classes that write on one side and look at the
/// other. Each runs against more than one Nightscout release.
/// </summary>
[Trait("Category", "Integration")]
public abstract class WriteBackNightscoutTestBase<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output), IClassFixture<TNightscout>
    where TNightscout : WriteBackFingerprintNightscout
{
    private protected const string Connector = "nightscout";
    private protected const string OtherApp = "other-app";
    private protected const string Pump = "pump-connector";
    private protected const string Boluses = "insulin/boluses";
    private protected const string Carbs = "nutrition/carbs";
    private protected const string AnyCreatedAt = "find[created_at][$gte]=2000-01-01T00:00:00.000Z";

    private protected readonly InMemoryConnectorStateStore _state = new();
    private protected readonly DateTimeOffset _at = new(DateTimeOffset.UtcNow.AddHours(-3).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
    private protected RecordingNightscout _upstream = null!;

    private protected NightscoutContainer Nightscout => nightscout.Container;

    private protected static bool IsOldest => typeof(TNightscout) == typeof(OldestWriteBackNightscout);

    private protected static Kind Treatments => Kinds["treatment"];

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

    private protected AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:write-back-pulled-records");

    /// <summary>One kind of record, as another app writes it and as each side serves it.</summary>
    /// <param name="Collection">The v1 collection, on both sides.</param>
    /// <param name="Query">What narrows a read of the collection to the kind's records.</param>
    /// <param name="Value">The field a test changes, as a path of property names.</param>
    private protected sealed record Kind(string Collection, string Query, string[] Value, Func<DateTimeOffset, double, JsonObject> Document)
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

    private protected static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private protected static JsonObject Entry(DateTimeOffset at, string type) => new()
    {
        ["type"] = type,
        ["date"] = at.ToUnixTimeMilliseconds(),
        ["dateString"] = Iso(at),
        ["device"] = OtherApp,
    };

    private protected static JsonObject Dated(DateTimeOffset at) => new() { ["created_at"] = Iso(at), ["enteredBy"] = OtherApp };

    private protected static T And<T>(T document, Action<T> fill)
    {
        fill(document);
        return document;
    }

    private protected static readonly IReadOnlyDictionary<string, Kind> Kinds = new Dictionary<string, Kind>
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

    private protected static JsonArray Schedule(double value) =>
        [new JsonObject { ["time"] = "00:00", ["timeAsSeconds"] = 0, ["value"] = value }];

    private protected async Task<List<JsonObject>> ReadAsync(HttpClient client, Kind kind)
    {
        var query = kind.Query.Length > 0 ? $"?{kind.Query}&count=100" : "";
        var body = await client.GetStringAsync($"/api/v1/{kind.Collection}.json{query}");
        return [.. JsonNode.Parse(body)!.AsArray().Select(d => d!.AsObject())];
    }

    private protected async Task<List<JsonObject>> UpstreamAsync(Kind kind)
    {
        await UpstreamSendsHandler.EndedAsync(Fixture.TenantId);
        return await ReadAsync(Nightscout.Client, kind);
    }

    /// <summary>
    /// Holds what <paramref name="write"/> sends before it reaches Nightscout until <paramref name="meanwhile"/> is done:
    /// the write is answered without it. Returns once it has been sent.
    /// </summary>
    private protected async Task HoldingTheSendAsync(Func<Task> write, Func<Task> meanwhile)
    {
        var (held, released) = (new TaskCompletionSource(), new TaskCompletionSource());
        _upstream.WhileWriting = _ =>
        {
            held.TrySetResult();
            return released.Task;
        };
        try
        {
            await WithoutWaitingAsync();
        }
        finally
        {
            released.SetResult();
        }

        await UpstreamSendsHandler.EndedAsync(Fixture.TenantId);

        async Task WithoutWaitingAsync()
        {
            UpstreamSendsHandler.WaitForNone();
            await write();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await meanwhile();
        }
    }

    private protected Task<List<JsonObject>> StoredAsync(Kind kind) => ReadAsync(AuthenticatedClient, kind);

    private protected async Task<double?> OneUpstreamAsync(Kind kind) => kind.Read((await UpstreamAsync(kind)).Should().ContainSingle().Subject);

    private protected async Task<double?> OneStoredAsync(Kind kind) => kind.Read((await StoredAsync(kind)).Should().ContainSingle().Subject);

    private protected static async Task SendAsync(HttpClient client, HttpMethod method, string path, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        await BodyOfSuccessAsync(response);
    }

    /// <remarks>
    /// Not with FluentAssertions: two requests at once then share the state that a <c>ContainSingle().Subject</c> before
    /// them left in their flow, and one can fail for an answer that succeeded.
    /// </remarks>
    private static async Task<string> BodyOfSuccessAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} answered {(int)response.StatusCode} {body}");
        return body;
    }

    /// <summary>Another app writes a document at Nightscout, past Nocturne.</summary>
    private protected Task WriteUpstreamAsync(Kind kind, JsonObject document) => SendAsync(
        Nightscout.Client, HttpMethod.Post, $"/api/v1/{kind.Collection}",
        kind.Collection is "food" or "profile" ? document.DeepClone() : new JsonArray(document.DeepClone()));

    private protected static JsonObject Without(JsonObject document, string name)
    {
        var copy = document.DeepClone().AsObject();
        copy.Remove(name);
        return copy;
    }

    /// <summary>
    /// A sync of everything the connector pulls, its hourly reconcile due: the one it runs on its own, one a
    /// person starts a day back, or one of a chosen range.
    /// </summary>
    private protected async Task SyncAsync(Sync run = Sync.Scheduled)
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
        await UpstreamSendsHandler.EndedAsync(Fixture.TenantId);
    }

    /// <summary>A client changes the one record of <paramref name="kind"/> it reads from Nocturne, naming it by its id.</summary>
    private protected async Task EditAsync(Kind kind, double value)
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

    private protected static T AsPulled<T>(JsonObject document) =>
        JsonSerializer.Deserialize<T>(document.ToJsonString(), UpstreamIdentityJson.ReadOptions)!;

    /// <summary>Publishes copies Nightscout served earlier, as a pull that read them then and stores them only now.</summary>
    private protected async Task PullAsync(Kind kind, List<JsonObject> served)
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

    private protected enum Sync
    {
        Scheduled,
        FromYesterday,
        Ranged,
    }

    private protected IEnumerable<RecordedUpstreamWrite> Sent => _upstream.Writes.Where(w => w.Method != "DELETE");

    private protected async Task<string> UploadAsync(Kind kind, double value, string? id = null)
    {
        var document = kind.Document(_at, value);
        if (id is not null)
            document["_id"] = id;
        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));
        (await OneUpstreamAsync(kind)).Should().Be(value);
        return (string)(await StoredAsync(kind)).Should().ContainSingle().Subject["_id"]!;
    }

    private protected async Task DeleteAsync(string path)
    {
        using var response = await AuthenticatedClient.DeleteAsync(path);
        await BodyOfSuccessAsync(response);
    }

    private protected Task<List<JsonObject>> TreatmentsUpstreamAsync() => UpstreamAsync(Treatments);

    private protected async Task<JsonObject> TreatmentUpstreamAsync() => (await TreatmentsUpstreamAsync()).Should().ContainSingle().Subject;

    private protected async Task<JsonObject> V4Async(HttpMethod method, string route, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, $"/api/v4/{route}") { Content = JsonContent.Create(body) };
        using var response = await AuthenticatedClient.SendAsync(request);
        var text = await BodyOfSuccessAsync(response);
        return text.Length == 0 ? [] : JsonNode.Parse(text) as JsonObject ?? [];
    }

    private protected async Task<string> CreateV4Async(string route, JsonObject body) => (string)(await V4Async(HttpMethod.Post, route, body))["id"]!;

    private protected JsonObject V4(Action<JsonObject> fill, int minutes = 0) => And(new JsonObject { ["timestamp"] = Iso(_at.AddMinutes(minutes)) }, fill);

    private protected JsonObject BolusOf(double units, Guid? group = null) => V4(d =>
    {
        d["insulin"] = units;
        d["correlationId"] = group?.ToString();
    });

    private protected JsonObject CarbsOf(double grams, Guid? group = null) => V4(d =>
    {
        d["carbs"] = grams;
        d["correlationId"] = group?.ToString();
    });

    private protected static double? Number(JsonObject document, string name) =>
        document[name] is { } value ? double.Parse(value.ToString(), System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>A pull of what was sent changes nothing and sends nothing.</summary>
    private protected async Task AssertPullsBackAsEchoAsync()
    {
        var stored = await StoredAsync(Treatments);
        var writes = _upstream.Writes.Count;

        await SyncAsync();

        (await StoredAsync(Treatments)).Select(d => d.ToJsonString()).Should().Equal(stored.Select(d => d.ToJsonString()));
        _upstream.Writes.Should().HaveCount(writes);
    }

    private protected async Task<JsonObject> OneV4Async(string route) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray().Should().ContainSingle().Subject!.AsObject();

    private protected static (double Insulin, double Carbs) DoseOf(JsonObject document) => (Number(document, "insulin") ?? 0, Number(document, "carbs") ?? 0);

    private protected async Task<List<(double Insulin, double Carbs)>> HeldAsync() => [.. (await TreatmentsUpstreamAsync()).Select(DoseOf)];

    private protected Task ReportFromPumpAsync(double insulin) => WithTenantScopeAsync(services =>
        services.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = _at.UtcDateTime.AddSeconds(5), Insulin = insulin, LegacyId = "pump-copy", DataSource = Pump, Device = Pump },
            WriteOrigin.Live));

    /// <summary>Every combination of a value of each of <paramref name="axes"/>.</summary>
    private protected static IEnumerable<object[]> Cross(params object[][] axes) =>
        axes.Aggregate(Enumerable.Repeat(Array.Empty<object>(), 1), (rows, axis) => rows.SelectMany(row => axis.Select(value => (object[])[.. row, value])));

    /// <summary>Deletes the one record of <paramref name="kind"/> reads serve.</summary>
    private protected async Task DeleteTheOneStoredAsync(Kind kind, string api = "v1")
    {
        var id = (string)(await StoredAsync(kind)).Should().ContainSingle().Subject["_id"]!;
        if (api != "v4")
        {
            await DeleteAsync($"/api/{api}/{kind.Collection}/{id}");
        }
        else
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var row = await db.Boluses.Where(b => !b.IsDuplicate).Select(b => b.Id).SingleAsync();
            await DeleteAsync($"/api/v4/{Boluses}/{row}");
        }

        (await StoredAsync(kind)).Should().BeEmpty();
    }
}
