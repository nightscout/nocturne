using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Bolus = Nocturne.Core.Models.V4.Bolus;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An edit of a stored treatment, raised by <see cref="TreatmentService"/> against Postgres and
/// written back through <see cref="NightscoutTreatmentWriteBackSink"/> to a model of a 15.0.8
/// Nightscout (<see cref="FakeNightscoutTreatments"/>), leaves one copy of the dose upstream (#1804).
/// Every treatment here is years old: Nightscout's treatment finds default to the last four days.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class TreatmentWriteBackEditIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string UpstreamUrl = "https://nightscout.example.com";

    /// <summary>A slot no other test writes a bolus into, since the fixture's tenant is shared.</summary>
    private static DateTimeOffset UniqueSlot() =>
        new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(Random.Shared.Next(0, 150_000) * 20);

    private static string At(DateTimeOffset slot) => slot.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:treatment-write-back");

    /// <summary>Runs <paramref name="act"/> on the tenant's treatment service, writing back to <paramref name="upstream"/>.</summary>
    private async Task WithWriteBackAsync(HttpMessageHandler upstream, Func<ITreatmentService, Task> act)
    {
        await using var scope = OpenTenantScope();

        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NightscoutConnectorConfiguration
        {
            Url = UpstreamUrl,
            ApiSecret = "integration-secret-0001",
            WriteBackEnabled = true,
            WriteBackBatchSize = 50,
        });
        var sink = new NightscoutTreatmentWriteBackSink(
            new HttpClient(upstream, disposeHandler: false),
            loader.Object,
            new NightscoutCircuitBreaker(TimeProvider.System),
            Mock.Of<ITenantAccessor>(),
            scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>(),
            NullLogger<NightscoutTreatmentWriteBackSink>.Instance);

        await act(ActivatorUtilities.CreateInstance<TreatmentService>(scope.ServiceProvider, (IDataEventSink<Treatment>)sink));
    }

    private async Task<List<(Guid Id, double Insulin)>> LiveBolusesAsync(DateTimeOffset slot)
    {
        var from = Uri.EscapeDataString(slot.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(slot.AddMinutes(1).ToString("O"));
        var body = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/insulin/boluses?limit=50&from={from}&to={to}");
        return body.GetProperty("data").EnumerateArray()
            .Select(r => (r.GetProperty("id").GetGuid(), r.GetProperty("insulin").GetDouble()))
            .ToList();
    }

    private static IEnumerable<(string? Identifier, double Insulin)> Copies(FakeNightscoutTreatments upstream) =>
        upstream.Documents.Select(d => ((string?)d.Document["identifier"], (double)d.Document["insulin"]!));

    public static TheoryData<string> KeyShapes => new() { "objectid", "uuid", "other" };

    private static string NewKey(string shape) => shape switch
    {
        "objectid" => MongoObjectId.NewObjectId(),
        "uuid" => Guid.NewGuid().ToString(),
        _ => $"integration-tr-{Guid.NewGuid():N}",
    };

    /// <summary>
    /// A treatment uploaded through v1 is answered with the id reads serve it by, the id a client
    /// edits it by, and an earlier write-back left its copy upstream under the coercion of its key as
    /// both <c>_id</c> and <c>identifier</c>. A v1 edit of it, years later, lands on that copy.
    /// </summary>
    [Theory]
    [MemberData(nameof(KeyShapes))]
    public async Task AnEditOfATreatmentOlderThanFourDays_LandsOnItsOneCopyUpstream(string shape)
    {
        var slot = UniqueSlot();
        var legacyId = NewKey(shape);
        var wire = MongoObjectId.Coerce(legacyId)!;
        var upload = new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) };

        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { upload });
        created.IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        (await created.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("_id").GetString()
            .Should().Be(MongoObjectId.FromGuid(bolus));

        var upstream = new FakeNightscoutTreatments("15.0.8");
        using (var client = new HttpClient(upstream, disposeHandler: false))
        {
            (await client.PostAsJsonAsync($"{UpstreamUrl}/api/v1/treatments", new[]
            {
                new JsonObject { ["_id"] = wire, ["identifier"] = wire, ["eventType"] = "Correction Bolus", ["insulin"] = 0.7, ["created_at"] = At(slot) },
            })).IsSuccessStatusCode.Should().BeTrue();
        }

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(
            MongoObjectId.FromGuid(bolus),
            new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 1.1, CreatedAt = At(slot) }));

        Copies(upstream).Should().Equal((wire, 1.1));
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.1));
    }

    /// <summary>
    /// A client that created a treatment by its ObjectId PATCHes it by that id, the one the create
    /// answered with. The edit goes upstream under the key the create went under, onto its copy.
    /// </summary>
    [Fact]
    public async Task APatchByTheRawLegacyObjectId_IsWrittenBackUnderTheKeyTheCreateWasWrittenBackUnder()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
            [new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 0.7, CreatedAt = At(slot) }]));
        var createdUnder = (string?)upstream.Documents.Single().Document["identifier"];
        createdUnder.Should().Be(legacyId);
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;

        await WithWriteBackAsync(upstream, service => service.PatchTreatmentAsync(
            legacyId, JsonSerializer.Deserialize<JsonElement>("""{"insulin":1.3}""")));

        Copies(upstream).Should().Equal((createdUnder, 1.3));
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.3));
    }

    private async Task<Guid> LiveTempBasalAsync(DateTimeOffset slot)
    {
        var from = Uri.EscapeDataString(slot.AddMinutes(-1).UtcDateTime.ToString("O"));
        var to = Uri.EscapeDataString(slot.AddMinutes(1).UtcDateTime.ToString("O"));
        var body = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/insulin/temp-basals?limit=50&from={from}&to={to}");
        return body.GetProperty("data").EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private static async Task PostUpstreamAsync(FakeNightscoutTreatments upstream, JsonObject doc)
    {
        using var client = new HttpClient(upstream, disposeHandler: false);
        (await client.PostAsJsonAsync($"{UpstreamUrl}/api/v1/treatments", new JsonArray(doc))).IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>
    /// The identifier each release left a treatment's copy under, given its legacy id and its
    /// record's uuid: the raw key (v0.0.1 to v0.2.3), the record's uuid prefix (temp basals with a
    /// legacy id that is not an ObjectId from v0.2.4 to v0.2.7, every create on main after #1960),
    /// and the coerced key (this release).
    /// </summary>
    private static string SentUnder(string release, string legacyId, Guid recordId) => release switch
    {
        "v0.2.3" => legacyId,
        "v0.2.7" or "#1960" => MongoObjectId.FromGuid(recordId),
        _ => MongoObjectId.Coerce(legacyId)!,
    };

    /// <summary>
    /// A temp basal uploaded through v1 with a legacy id that is not an ObjectId, written back by an
    /// earlier release under the form that release used, is shortened in Nocturne (as AAPS cancels
    /// one early). The edit lands on that copy, on 15.0.8 and 15.0.6, and leaves one temp basal.
    /// </summary>
    [Theory]
    [InlineData("15.0.8", "v0.2.3")]
    [InlineData("15.0.8", "v0.2.7")]
    [InlineData("15.0.8", "current")]
    [InlineData("15.0.6", "v0.2.3")]
    [InlineData("15.0.6", "v0.2.7")]
    [InlineData("15.0.6", "current")]
    public async Task AnEditOfATempBasal_LandsOnTheCopyTheReleaseThatWroteItBackLeft(string version, string release)
    {
        var slot = UniqueSlot();
        var legacyId = $"integration-tb-{Guid.NewGuid():N}";
        var upload = new { _id = legacyId, eventType = "Temp Basal", duration = 30, absolute = 1.2, rate = 1.2, created_at = At(slot) };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { upload })).IsSuccessStatusCode.Should().BeTrue();
        var tempBasal = await LiveTempBasalAsync(slot);

        var sentUnder = SentUnder(release, legacyId, tempBasal);
        var upstream = new FakeNightscoutTreatments(version);
        await PostUpstreamAsync(upstream, new JsonObject
        {
            ["_id"] = sentUnder,
            ["identifier"] = sentUnder,
            ["eventType"] = "Temp Basal",
            ["duration"] = 30.0,
            ["absolute"] = 1.2,
            ["created_at"] = At(slot),
        });

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(
            tempBasal.ToString(),
            new Treatment { Id = legacyId, EventType = "Temp Basal", Duration = 12, Absolute = 1.2, Rate = 1.2, CreatedAt = At(slot) }));

        upstream.Documents.Select(d => ((string?)d.Document["identifier"], (double)d.Document["duration"]!)).Should().Equal((sentUnder, 12d));
        upstream.Refusals.Should().Be(0);
        (await LiveTempBasalAsync(slot)).Should().Be(tempBasal);
    }

    /// <summary>
    /// A correction bolus an earlier release wrote back under its raw key (v0.0.1 to v0.2.3) or its
    /// record's uuid prefix (main after #1960) is edited in Nocturne: the edit lands on that copy.
    /// </summary>
    [Theory]
    [InlineData("15.0.8", "v0.2.3")]
    [InlineData("15.0.8", "#1960")]
    [InlineData("15.0.6", "v0.2.3")]
    [InlineData("15.0.6", "#1960")]
    public async Task AnEditOfABolus_LandsOnTheCopyTheReleaseThatWroteItBackLeft(string version, string release)
    {
        var slot = UniqueSlot();
        var legacyId = $"integration-tr-{Guid.NewGuid():N}";
        var upload = new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { upload })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;

        var sentUnder = SentUnder(release, legacyId, bolus);
        var upstream = new FakeNightscoutTreatments(version);
        await PostUpstreamAsync(upstream, new JsonObject
        {
            ["_id"] = sentUnder,
            ["identifier"] = sentUnder,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 0.7,
            ["created_at"] = At(slot),
        });

        await WithWriteBackAsync(upstream, service => service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(bolus), JsonSerializer.Deserialize<JsonElement>("""{"insulin":1.4}""")));

        Copies(upstream).Should().Equal((sentUnder, 1.4));
        upstream.Refusals.Should().Be(0);
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.4));
    }

    /// <summary>
    /// A treatment edited while upstream held no copy of it, then uploaded again (a client's resend),
    /// leaves one copy: the edit went up as a create does, under both keys, so the create's identifier
    /// upsert lands on it.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task ATreatmentEditedWhileNothingWasUpstream_ThenUploadedAgain_LeavesOneCopy(string version)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) },
        })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        var upstream = new FakeNightscoutTreatments(version);

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(
            MongoObjectId.FromGuid(bolus),
            new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 1.1, CreatedAt = At(slot) }));
        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
            [new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 1.1, CreatedAt = At(slot) }]));

        Copies(upstream).Should().Equal((legacyId, 1.1));
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.1));
    }

    /// <summary>
    /// A treatment upstream holds under its ObjectId with no identifier (the original a Nightscout
    /// migration imported, or the same record uploaded to both), or under the raw key v0.2.3 sent,
    /// is uploaded to Nocturne again. The upload updates the stored record, so it is written back as
    /// the edit it is, onto that copy: sent as a create, 15.0.8 would match neither and store a second
    /// copy, and 15.0.6 would refuse the raw-key copy's changed <c>_id</c>.
    /// </summary>
    [Theory]
    [InlineData("15.0.8", "objectid")]
    [InlineData("15.0.6", "objectid")]
    [InlineData("15.0.8", "v0.2.3")]
    [InlineData("15.0.6", "v0.2.3")]
    public async Task AReuploadOfAStoredTreatment_LandsOnTheCopyUpstreamHolds(string version, string held)
    {
        var slot = UniqueSlot();
        var legacyId = held == "objectid" ? MongoObjectId.NewObjectId() : $"integration-tr-{Guid.NewGuid():N}";
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) },
        })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        var upstream = new FakeNightscoutTreatments(version);
        var original = new JsonObject { ["_id"] = legacyId, ["eventType"] = "Correction Bolus", ["insulin"] = 0.7, ["created_at"] = At(slot) };
        if (held == "objectid")
            upstream.Seed(original, asObjectId: true);
        else
        {
            original["identifier"] = legacyId;
            await PostUpstreamAsync(upstream, original);
        }

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
            [new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 1.1, CreatedAt = At(slot) }]));

        Copies(upstream).Should().Equal((held == "objectid" ? null : legacyId, 1.1));
        if (held == "objectid")
            upstream.Documents.Single().Should().Match<FakeNightscoutTreatments.Stored>(d => d.Id == legacyId && d.IsObjectId);
        upstream.Refusals.Should().Be(0);
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.1));
    }

    /// <summary>
    /// A connector treatment written back on its create is republished under another id, naming its
    /// stored record only by its sync key. The republish updates that record, which keeps
    /// the key it went upstream under, so write-back looks the copy up before writing and lands on
    /// it: sent as a create under the new id, 15.0.8 would store a second copy beside it.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AConnectorRepublishMatchedBySyncKey_IsLookedUpBeforeItIsWritten_AndLeavesOneCopy(string version)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var syncIdentifier = $"integration-sync-{Guid.NewGuid():N}";
        var upstream = new FakeNightscoutTreatments(version);

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
        [
            new Treatment
            {
                Id = legacyId, EventType = "Correction Bolus", Insulin = 0.7, CreatedAt = At(slot),
                DataSource = DataSources.GlookoConnector, SyncIdentifier = syncIdentifier,
            },
        ]));
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        var readsBefore = upstream.Reads.Count;
        var writesBefore = upstream.Writes.Count;

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
        [
            new Treatment
            {
                Id = MongoObjectId.NewObjectId(), EventType = "Correction Bolus", Insulin = 1.1, CreatedAt = At(slot),
                DataSource = DataSources.GlookoConnector, SyncIdentifier = syncIdentifier,
            },
        ]));

        upstream.Reads.Count.Should().BeGreaterThan(readsBefore);
        upstream.Writes.Count.Should().Be(writesBefore + 1);
        Copies(upstream).Should().Equal((legacyId, 1.1));
        upstream.Refusals.Should().Be(0);
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.1));
    }

    /// <summary>
    /// A connector changes the amount and the sync key of a bolus that was written back. The change lands on the one
    /// copy upstream, and pulling that copy back adds no second dose.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AChangeAConnectorMadeInPlace_MovesTheOneCopyUpstream_AndComesBackAsNoSecondDose(string version)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var (oldKey, newKey) = ($"integration-sync-{Guid.NewGuid():N}", $"integration-sync-{Guid.NewGuid():N}");
        var upstream = new FakeNightscoutTreatments(version);

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
        [
            new Treatment
            {
                Id = legacyId, EventType = "Correction Bolus", Insulin = 0.7, CreatedAt = At(slot),
                DataSource = DataSources.GlookoConnector, SyncIdentifier = oldKey,
            },
        ]));
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;

        IReadOnlyList<Guid> changed;
        await using (var scope = OpenTenantScope())
        {
            changed = await scope.ServiceProvider.GetRequiredService<IBolusRepository>().ReplaceChangedAsync(
                DataSources.GlookoConnector,
                [new ChangedRecord<Bolus>([oldKey], 0.7, new Bolus
                {
                    Timestamp = slot.UtcDateTime, Insulin = 1.1, DataSource = DataSources.GlookoConnector,
                    LegacyId = newKey, SyncIdentifier = newKey,
                })],
                WriteOrigin.Live);
        }

        changed.Should().Equal(bolus);
        await WithWriteBackAsync(upstream, service => service.AnnounceSentRecordsChangedAsync(changed));

        Copies(upstream).Should().Equal((legacyId, 1.1));
        upstream.Refusals.Should().Be(0);

        var pulled = JsonSerializer.Deserialize<Treatment>(upstream.Documents.Single().Document.ToJsonString())!;
        pulled.UpstreamIdentifier = legacyId;
        pulled.DataSource = DataSources.NightscoutConnector;
        await using (var scope = OpenTenantScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishTreatmentsAsync([pulled], DataSources.NightscoutConnector, WriteOrigin.Live)).Should().BeTrue();
        }

        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.1));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync(row => row.Timestamp == slot.UtcDateTime)).Should().Be(1);
    }

    public static TheoryData<string, string> SpanReuploads => new()
    {
        { "15.0.8", "Temporary Override" },
        { "15.0.6", "Temporary Override" },
        { "15.0.8", "Temporary Target" },
        { "15.0.6", "Temporary Target" },
        { "15.0.8", "Profile Switch" },
        { "15.0.6", "Profile Switch" },
    };

    /// <summary>
    /// A treatment Nocturne stores as a span (an override, a temporary target, a profile switch),
    /// whose original upstream holds under its ObjectId with no identifier, is uploaded again with a
    /// change. The upload updates the span, so it is written back as the edit it is, looked up first
    /// and onto that original: sent as a create, 15.0.8 would store a second copy and 15.0.6 would
    /// refuse the changed <c>_id</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(SpanReuploads))]
    public async Task AReuploadOfAStoredSpanTreatment_LandsOnTheCopyUpstreamHolds(string version, string eventType)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        JsonObject Document(double duration) => new()
        {
            ["_id"] = legacyId,
            ["eventType"] = eventType,
            ["duration"] = duration,
            ["created_at"] = At(slot),
            ["profile"] = "Default",
            ["targetTop"] = 120.0,
            ["targetBottom"] = 100.0,
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(Document(30))))
            .IsSuccessStatusCode.Should().BeTrue();
        var upstream = new FakeNightscoutTreatments(version);
        upstream.Seed(Document(30), asObjectId: true);

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync(
        [
            new Treatment
            {
                Id = legacyId, EventType = eventType, Duration = 45, CreatedAt = At(slot),
                Profile = "Default", TargetTop = 120, TargetBottom = 100,
            },
        ]));

        upstream.Reads.Should().NotBeEmpty();
        upstream.Documents.Select(d => (d.Id, d.IsObjectId, (double)d.Document["duration"]!))
            .Should().Equal((legacyId, true, 45d));
        upstream.Refusals.Should().Be(0);
    }

    /// <summary>
    /// The original of a treatment a Nightscout migration imported from an uploader that sent its own
    /// id, held under that id as a string <c>_id</c> with no identifier, is edited in Nocturne: the
    /// edit lands on it, on 15.0.8 and 15.0.6, with no refusal.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AnEditOfAnOriginalHeldUnderAStringId_LandsOnIt(string version)
    {
        var slot = UniqueSlot();
        var legacyId = $"integration-imported-{Guid.NewGuid():N}";
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) },
        })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        var upstream = new FakeNightscoutTreatments(version);
        upstream.Seed(new JsonObject { ["_id"] = legacyId, ["eventType"] = "Correction Bolus", ["insulin"] = 0.7, ["created_at"] = At(slot) }, asObjectId: false);

        await WithWriteBackAsync(upstream, service => service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(bolus), JsonSerializer.Deserialize<JsonElement>("""{"insulin":1.2}""")));
        await WithWriteBackAsync(upstream, service => service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(bolus), JsonSerializer.Deserialize<JsonElement>("""{"insulin":1.3}""")));

        upstream.Documents.Select(d => (d.Id, d.IsObjectId, (string?)d.Document["identifier"], (double)d.Document["insulin"]!))
            .Should().Equal((legacyId, false, legacyId, 1.3));
        upstream.Refusals.Should().Be(0);
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.3));
    }

    /// <summary>
    /// Up to v0.2.3 an edit went upstream under the record's full uuid, which 15.0.7 and later kept
    /// as the identifier of a copy under a minted ObjectId. A later edit lands on that copy.
    /// </summary>
    [Fact]
    public async Task AnEditLandsOnTheCopyAV023EditLeftUnderTheRecordsFullUuid()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) },
        })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        var upstream = new FakeNightscoutTreatments("15.0.8");
        using (var client = new HttpClient(upstream, disposeHandler: false))
        {
            (await client.PutAsJsonAsync($"{UpstreamUrl}/api/v1/treatments", new JsonObject
            {
                ["_id"] = bolus.ToString(),
                ["identifier"] = bolus.ToString(),
                ["eventType"] = "Correction Bolus",
                ["insulin"] = 0.7,
                ["created_at"] = At(slot),
            })).IsSuccessStatusCode.Should().BeTrue();
        }

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(
            MongoObjectId.FromGuid(bolus),
            new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 1.4, CreatedAt = At(slot) }));

        Copies(upstream).Should().Equal((bolus.ToString(), 1.4));
        (await LiveBolusesAsync(slot)).Should().Equal((bolus, 1.4));
    }

    /// <summary>
    /// A treatment the user deleted, uploaded again, is not stored, and so is not written back:
    /// upstream would otherwise hold a dose Nocturne does not.
    /// </summary>
    [Fact]
    public async Task ACreateTheUsersDeletionWithholds_IsNotWrittenBack()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upload = new Treatment { Id = legacyId, EventType = "Correction Bolus", Insulin = 0.7, CreatedAt = At(slot) };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = legacyId, eventType = "Correction Bolus", insulin = 0.7, created_at = At(slot) },
        })).IsSuccessStatusCode.Should().BeTrue();
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{MongoObjectId.FromGuid(bolus)}")).IsSuccessStatusCode.Should().BeTrue();
        var upstream = new FakeNightscoutTreatments("15.0.8");

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync([upload]));

        upstream.Writes.Should().BeEmpty();
        (await LiveBolusesAsync(slot)).Should().BeEmpty();
    }

    /// <summary>
    /// A meal with a preBolus goes upstream as a v1 POST stores it, its bolus at its own time and its
    /// carbs at <c>created_at + preBolus</c> (#2356), whether Nocturne holds it as one record or, posted
    /// through v1, split. An edit moves both documents, and pulled back, each lands on its own record.
    /// </summary>
    [Theory]
    [InlineData(false, false, "objectid")]
    [InlineData(false, false, "other")]
    [InlineData(false, true, "objectid")]
    [InlineData(true, false, "objectid")]
    [InlineData(true, false, "other")]
    [InlineData(true, true, "other")]
    public async Task AMealWithAPreBolus_GoesUpstreamAsItsBolusAndItsCarbs_AndComesBackOntoItsRecords(
        bool v15_0_8, bool storedSplit, string shape)
    {
        var slot = UniqueSlot();
        var legacyId = NewKey(shape);
        var upstream = new PreBolusSplittingNightscout(v15_0_8);
        Treatment Meal(double carbs, double preBolus) => new()
        {
            Id = legacyId,
            EventType = "Meal Bolus",
            Insulin = 2,
            Carbs = carbs,
            PreBolus = preBolus,
            CreatedAt = At(slot),
        };

        await WithWriteBackAsync(upstream, service =>
            storedSplit ? service.CreateV1TreatmentsAsync([Meal(30, 15)]) : service.CreateTreatmentsAsync([Meal(30, 15)]));
        ShouldHoldTheMeal(upstream, slot, preBolus: 15, carbs: 30);

        var carbs = (slot.AddMinutes(15), 30d);
        if (!storedSplit)
        {
            var bolus = (await LiveBolusesAsync(slot)).Single().Id;
            await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(MongoObjectId.FromGuid(bolus), Meal(45, 20)));
            ShouldHoldTheMeal(upstream, slot, preBolus: 20, carbs: 45);
            carbs = (slot, 45d);
        }

        await PullBackAsync(upstream);

        (await LiveBolusesAsync(slot)).Should().ContainSingle().Which.Insulin.Should().Be(2);
        (await CarbIntakesAsync(slot)).Should().Equal(carbs);
    }

    /// <summary>
    /// A meal held as one record and written back split, then posted again through v1 with its
    /// preBolus, leaves its bolus and its carbs upstream, and pulled back, its one carb intake. Up to
    /// 15.0.6 the carbs record's create is refused by the carbs the write-back split off, which the
    /// meal's legacy id on the carbs record lets the sink remove.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWrittenBackMealPostedAgainThroughV1_KeepsItsCarbsUpstream(bool v15_0_8)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new PreBolusSplittingNightscout(v15_0_8);
        Treatment Meal() => new()
        {
            Id = legacyId,
            EventType = "Meal Bolus",
            Insulin = 2,
            Carbs = 30,
            PreBolus = 15,
            CreatedAt = At(slot),
        };
        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync([Meal()]));

        await WithWriteBackAsync(upstream, service => service.CreateV1TreatmentsAsync([Meal()]));

        ShouldHoldTheMeal(upstream, slot, preBolus: 15, carbs: 30);
        await PullBackAsync(upstream);
        (await LiveBolusesAsync(slot)).Should().ContainSingle().Which.Insulin.Should().Be(2);
        (await CarbIntakesAsync(slot)).Should().Equal((slot.AddMinutes(15), 30d));
    }

    /// <summary>The live carb intakes from <paramref name="slot"/> to half an hour after it.</summary>
    private async Task<List<(DateTimeOffset, double)>> CarbIntakesAsync(DateTimeOffset slot)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.CarbIntakes.AsNoTracking()
                .Where(c => c.Timestamp >= slot.UtcDateTime && c.Timestamp <= slot.AddMinutes(30).UtcDateTime)
                .Select(c => new { c.Timestamp, c.Carbs })
                .ToListAsync())
            .Select(c => (new DateTimeOffset(c.Timestamp, TimeSpan.Zero), c.Carbs))
            .ToList();
    }

    private static void ShouldHoldTheMeal(PreBolusSplittingNightscout upstream, DateTimeOffset slot, int preBolus, double carbs) =>
        upstream.Documents.Select(d => ((string?)d["created_at"], (double?)d["insulin"], (double?)d["carbs"]))
            .Should().BeEquivalentTo(new (string?, double?, double?)[] { (At(slot), 2, null), (At(slot.AddMinutes(preBolus)), null, carbs) });

    /// <summary>Publishes what <paramref name="upstream"/> serves as the Nightscout connector's pull does.</summary>
    private async Task PullBackAsync(PreBolusSplittingNightscout upstream)
    {
        var pulled = JsonNode.Parse(upstream.Served())!.AsArray().Select(document =>
        {
            var treatment = JsonSerializer.Deserialize<Treatment>(document!.ToJsonString())!;
            treatment.UpstreamIdentifier = (string?)document["identifier"];
            treatment.DataSource = DataSources.NightscoutConnector;
            return treatment;
        }).ToList();

        await using var scope = OpenTenantScope();
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTreatmentsAsync(pulled, DataSources.NightscoutConnector, WriteOrigin.Live)).Should().BeTrue();
    }

    /// <summary>
    /// An edit that removes a one-record meal's preBolus removes the carbs its earlier write-back split
    /// off, and the treatment comes back as its one carb intake.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditRemovingAMealsPreBolus_LeavesItsOneDocumentUpstream(bool v15_0_8)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new PreBolusSplittingNightscout(v15_0_8);
        Treatment Meal(double carbs, double preBolus) => new()
        {
            Id = legacyId,
            EventType = "Meal Bolus",
            Insulin = 2,
            Carbs = carbs,
            PreBolus = preBolus,
            CreatedAt = At(slot),
        };
        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync([Meal(30, 15)]));
        var bolus = (await LiveBolusesAsync(slot)).Single().Id;

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(MongoObjectId.FromGuid(bolus), Meal(60, 0)));

        upstream.Documents.Select(d => ((string?)d["created_at"], (double?)d["insulin"], (double?)d["carbs"]))
            .Should().Equal((At(slot), 2d, 60d));
        await PullBackAsync(upstream);
        (await CarbIntakesAsync(slot)).Should().Equal((slot, 60d));
    }

    /// <summary>
    /// A dose a pump uploaded and the Nightscout connector also pulled is one group led by the
    /// pump's copy. An edit of the group lands on the document the connector pulled, whichever copy
    /// arrived first, rather than writing the dose upstream a second time.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfABolusGroupNightscoutRelayed_LandsOnTheDocumentTheConnectorPulled(bool relayFirst)
    {
        var (slot, upstreamId, upstream, servedId) = await SeedRelayedBolusGroupAsync(relayFirst);

        await WithWriteBackAsync(upstream, service => service.UpdateTreatmentAsync(
            servedId, new Treatment { EventType = "Correction Bolus", Insulin = 3, CreatedAt = At(slot) }));

        upstream.Documents.Select(d => (d.Id, (double?)d.Document["insulin"])).Should().Equal((upstreamId, 3d));
    }

    /// <summary>
    /// A v1 PUT of a meal with a preBolus is written as a create under the stored record's key, and is
    /// announced as the update it is. Its bolus lands on the document the connector pulled.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMealPutOfABolusGroupNightscoutRelayed_LandsOnTheDocumentTheConnectorPulled(bool relayFirst)
    {
        var (slot, upstreamId, upstream, servedId) = await SeedRelayedBolusGroupAsync(relayFirst);

        await WithWriteBackAsync(upstream, service => service.UpdateV1TreatmentAsync(
            servedId, new Treatment { EventType = "Meal Bolus", Insulin = 3, Carbs = 30, PreBolus = 15, CreatedAt = At(slot) }));

        upstream.Documents.Where(d => d.Document["insulin"] is not null)
            .Select(d => (d.Id, (double?)d.Document["insulin"])).Should().Equal((upstreamId, 3d));
    }

    /// <summary>A v1 POST that sends a served id again updates the group, and lands on the document the connector pulled.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARepostOfABolusGroupNightscoutRelayed_LandsOnTheDocumentTheConnectorPulled(bool relayFirst)
    {
        var (slot, upstreamId, upstream, servedId) = await SeedRelayedBolusGroupAsync(relayFirst);

        await WithWriteBackAsync(upstream, service => service.CreateV1TreatmentsAsync(
            [new Treatment { Id = servedId, EventType = "Correction Bolus", Insulin = 3, CreatedAt = At(slot) }]));

        upstream.Documents.Select(d => (d.Id, (double?)d.Document["insulin"])).Should().Equal((upstreamId, 3d));
    }

    /// <summary>
    /// A bolus the Nightscout connector pulled and a pump's copy of it, linked as one group in the given
    /// arrival order, and upstream holding the pulled document. Returns the id v1 serves the group under.
    /// </summary>
    private async Task<(DateTimeOffset Slot, string UpstreamId, FakeNightscoutTreatments Upstream, string ServedId)>
        SeedRelayedBolusGroupAsync(bool relayFirst)
    {
        var slot = UniqueSlot();
        var upstreamId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        upstream.Add(upstreamId, slot, d =>
        {
            d["eventType"] = "Correction Bolus";
            d["insulin"] = 2.5;
        });
        var relay = new BolusEntity
        {
            Timestamp = slot.UtcDateTime,
            Insulin = 2.5,
            DataSource = DataSources.NightscoutConnector,
            LegacyId = upstreamId,
        };
        var device = new BolusEntity
        {
            Timestamp = slot.UtcDateTime.AddSeconds(30),
            Insulin = 2.45,
            DataSource = DataSources.DexcomConnector,
            LegacyId = $"pump-bolus-{Guid.NewGuid():N}",
        };
        foreach (var row in relayFirst ? new[] { relay, device } : [device, relay])
        {
            row.Id = Guid.CreateVersion7();
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            db.Boluses.Add(row);
            await db.SaveChangesAsync();
        }

        await using (var link = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await DuplicateGroups.LinkAsync(link, RecordType.Bolus, device.Id, relay.Id);
        }

        return (slot, upstreamId, upstream, MongoObjectId.FromGuid((relayFirst ? relay : device).Id));
    }

    /// <summary>
    /// AAPS re-sends a site change with only a new <c>location</c>. Its event row holds what it held, but
    /// the placement moved, so the treatment is announced as an update and its copy upstream moves too.
    /// </summary>
    [Fact]
    public async Task A_resent_site_change_with_only_a_new_location_moves_its_copy_upstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        Treatment SiteChange(string location) => new()
        {
            Id = legacyId,
            EventType = "Site Change",
            CreatedAt = At(slot),
            EnteredBy = "openaps://AAPS",
            Location = location,
            Arrow = "Up Left",
        };
        var upstream = new FakeNightscoutTreatments("15.0.8");

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync([SiteChange("Front Left Lower Abdomen")]));
        upstream.Documents.Should().ContainSingle().Which.Document["location"]!.GetValue<string>()
            .Should().Be("Front Left Lower Abdomen");

        await WithWriteBackAsync(upstream, service => service.CreateTreatmentsAsync([SiteChange("Side Right Upper Thigh")]));

        var copy = upstream.Documents.Should().ContainSingle().Subject.Document;
        ((string?)copy["location"], (string?)copy["arrow"]).Should().Be(("Side Right Upper Thigh", "Up Left"));
    }
}
