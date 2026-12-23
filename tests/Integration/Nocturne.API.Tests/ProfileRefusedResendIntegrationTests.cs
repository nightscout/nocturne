using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A profile document sent again through v1, a socket <c>dbAdd</c> or a v3 array replaces the stored one, under the
/// id it was served as too. One its user deleted is refused whole, under either id: it leaves the stored default
/// as it was, is announced to nothing, and reads back as nothing.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class ProfileRefusedResendIntegrationTests : ApiIntegrationTestBase
{
    private const string Gone = "5f8d0c1e8a7b4c3d9e5f0a01";
    private const string Kept = "5f8d0c1e8a7b4c3d9e5f0a02";

    public ProfileRefusedResendIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static object StoreData() => new
    {
        dia = 3,
        carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
        sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
        basal = new[] { new { time = "00:00", value = 1.0, timeAsSeconds = 0 } },
        target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
        target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
        units = "mg/dl",
        timezone = "UTC",
    };

    private static JsonObject Document(string id, TimeSpan startedAgo, params string[] stores)
    {
        var startDate = Now - startedAgo;
        return JsonSerializer.SerializeToNode(new
        {
            _id = id,
            defaultProfile = stores[0],
            startDate = startDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            mills = startDate.ToUnixTimeMilliseconds(),
            store = stores.ToDictionary(store => store, _ => StoreData()),
        })!.AsObject();
    }

    private static JsonObject GoneAgain() => Document(Gone, TimeSpan.FromHours(1), "Default");

    /// <summary>
    /// A document its user deleted, and a live one older than it that holds the default, so a re-send of the
    /// deleted one is the newest document sent.
    /// </summary>
    private async Task<HttpClient> SeedAsync()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", GoneAgain())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{Gone}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
        return client;
    }

    public enum CreatePath
    {
        V1Post,
        SocketDbAdd,
        V3Array,
    }

    private async Task SendAsync(CreatePath path, HttpClient client, JsonObject document)
    {
        switch (path)
        {
            case CreatePath.V1Post:
                (await client.PostAsJsonAsync("/api/v1/profile", document)).StatusCode.Should().Be(HttpStatusCode.OK);
                break;
            case CreatePath.V3Array:
                (await client.PostAsJsonAsync("/api/v3/profile", new[] { document })).StatusCode
                    .Should().Be(HttpStatusCode.Created);
                break;
            default:
                await WithTenantScopeAsync(async services =>
                    await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                        .AddAsync(document, CancellationToken.None));
                break;
        }
    }

    private Task<Dictionary<string, string[]>> StoredStoresAsync() =>
        WithTenantScopeAsync(async services =>
        {
            var repository = services.GetRequiredService<ITherapySettingsRepository>();
            var documents = await repository.GetDocumentRowsAsync(await repository.GetDocumentIdsAsync());
            return documents.ToDictionary(
                document => document.Key,
                document => document.Value.Select(row => row.ProfileName).Order(StringComparer.Ordinal).ToArray());
        });

    private const string UuidId = "0192f3a4-5b6c-7d8e-9fa0-b1c2d3e4f5a6";
    private const string NonHexId = "profile-1A2B3C";

    private static string ServedAs(string id) => MongoObjectId.Coerce(id)!;

    public static TheoryData<CreatePath, string, bool> ReplacedDocuments()
    {
        var cases = new TheoryData<CreatePath, string, bool>();
        foreach (var path in Enum.GetValues<CreatePath>())
        {
            cases.Add(path, Gone, false);
            cases.Add(path, UuidId, false);
            cases.Add(path, UuidId, true);
            cases.Add(path, NonHexId, true);
        }

        return cases;
    }

    public static TheoryData<CreatePath, string> DeletedDocuments()
    {
        var cases = new TheoryData<CreatePath, string>();
        foreach (var path in Enum.GetValues<CreatePath>())
        {
            cases.Add(path, UuidId);
            cases.Add(path, NonHexId);
        }

        return cases;
    }

    private Task<string[]> DefaultsAsync() =>
        WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<ITherapySettingsRepository>().GetDefaultsAsync())
                .Select(row => row.LegacyId!).ToArray());

    private static async Task<string> CreateV4RowAsync(HttpClient client, string? legacyId = null)
    {
        var response = await client.PostAsJsonAsync("/api/v4/profile/settings", new
        {
            timestamp = (DateTimeOffset.UtcNow - TimeSpan.FromHours(5)).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            profileName = "Default",
            dia = 4,
            legacyId,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task EraseAsync(HttpClient client, string id) =>
        (await client.DeleteAsync($"/api/v3/profile/{id}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:profile-refused-resend");

    private sealed class RecordedEvents : IDataEventSink<Profile>
    {
        public List<Profile> Created { get; } = [];

        public List<Profile> Updated { get; } = [];

        public Task OnCreatedAsync(IReadOnlyList<Profile> items, CancellationToken ct = default)
        {
            Created.AddRange(items);
            return Task.CompletedTask;
        }

        public Task OnUpdatedAsync(Profile item, CancellationToken ct = default)
        {
            Updated.Add(item);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AV1PostOfADeletedDocument_EchoesIt_WritesNothing_AndLeavesTheDefault()
    {
        var client = await SeedAsync();

        var response = await client.PostAsJsonAsync("/api/v1/profile", GoneAgain());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement[]>())!.Select(p => p.GetProperty("_id").GetString())
            .Should().Equal(Gone);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
        (await client.GetAsync($"/api/v3/profile/{Gone}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await client.GetAsync($"/api/v3/profile/{Kept}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ASharedCreateOfADeletedDocument_IsAnnouncedToNothing_AndWarnsOfNothing()
    {
        await SeedAsync();
        var events = new RecordedEvents();
        var logger = new ListLogger<ProfileWriteService>();
        await using var scope = OpenTenantScope();
        var service = ActivatorUtilities.CreateInstance<ProfileWriteService>(
            scope.ServiceProvider, (IDataEventSink<Profile>)events, (Microsoft.Extensions.Logging.ILogger<ProfileWriteService>)logger);
        var sent = NightscoutJsonBody.ReadObject<Profile>(JsonSerializer.SerializeToElement(GoneAgain()))!;

        var written = await service.CreateProfilesAsync([sent]);

        written.SkippedDeleted.Should().Be(1);
        written.Should().ContainSingle().Which.Should().BeSameAs(sent);
        events.Created.Should().BeEmpty("nothing of the document was written, so write-back has nothing to send");
        logger.Warnings.Should().BeEmpty();
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Fact]
    public async Task ASocketDbAddOfADeletedDocument_IsAckedWithNothing_AndLeavesTheDefault()
    {
        await SeedAsync();

        var stored = await WithTenantScopeAsync(async services =>
            await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                .AddAsync(GoneAgain(), CancellationToken.None));

        stored.Should().BeEmpty("the user's delete blocks the add, as it blocks a treatment's");
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Fact]
    public async Task AV3ArrayCreateOfADeletedDocument_EchoesIt_AndLeavesTheDefault()
    {
        var client = await SeedAsync();

        var response = await client.PostAsJsonAsync("/api/v3/profile", new[] { GoneAgain() });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await response.Content.ReadFromJsonAsync<JsonElement[]>())!.Select(p => p.GetProperty("_id").GetString())
            .Should().Equal(Gone);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [MemberData(nameof(ReplacedDocuments))]
    public async Task AResentDocument_ReplacesTheStoredOne_DroppingTheStoresItNoLongerHas(
        CreatePath path, string storedId, bool underServedId)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(storedId, TimeSpan.FromHours(3), "Default", "Weekend")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(path, client, Document(underServedId ? ServedAs(storedId) : storedId, TimeSpan.FromHours(2), "Default"));

        var stored = await StoredStoresAsync();
        stored.Keys.Should().BeEquivalentTo([storedId], "the resent document is the stored one, not a second copy");
        stored[storedId].Should().Equal("Default");
    }

    [Theory]
    [MemberData(nameof(DeletedDocuments))]
    public async Task AResentDocument_UnderTheIdADeletedOneWasServedAs_RecreatesNothing(CreatePath path, string deletedId)
    {
        var client = await SeedAsync();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(deletedId, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{ServedAs(deletedId)}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(path, client, Document(ServedAs(deletedId), TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(UuidId)]
    [InlineData(NonHexId)]
    public async Task APutUnderTheIdADeletedDocumentWasServedAs_IsRefused_AndInsertsNoCopy(string deletedId)
    {
        var client = await SeedAsync();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(deletedId, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{ServedAs(deletedId)}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = Document(ServedAs(deletedId), TimeSpan.FromHours(1), "Default");

        var v1 = await client.PutAsJsonAsync("/api/v1/profile", sent);
        var v3 = await client.PutAsJsonAsync($"/api/v3/profile/{ServedAs(deletedId)}", sent);

        v1.StatusCode.Should().Be(HttpStatusCode.Conflict);
        v3.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task AResentDocumentWhoseDefaultStoreWasRefused_LeavesTheStoredDefaultAsItWas(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default", "Weekend")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var refusedRow = await WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<ITherapySettingsRepository>().GetDocumentRowsAsync(Gone))
                .Single(row => row.ProfileName == "Default"));
        (await client.DeleteAsync($"/api/v4/profile/settings/{refusedRow.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");

        await SendAsync(path, client, Document(Gone, TimeSpan.FromHours(1), "Default", "Weekend"));

        (await StoredStoresAsync())[Gone].Should().Equal("Weekend");
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData("/api/v1/profile", HttpStatusCode.OK)]
    [InlineData("/api/v3/profile/5f8d0c1e8a7b4c3d9e5f0a01", HttpStatusCode.OK)]
    public async Task APutOfALiveDocumentOneStoreOfWhichItsUserDeleted_WritesTheOthers_AndLeavesTheDeletedOne(
        string path, HttpStatusCode expected)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default", "Weekend")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var refusedRow = await WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<ITherapySettingsRepository>().GetDocumentRowsAsync(Gone))
                .Single(row => row.ProfileName == "Default"));
        (await client.DeleteAsync($"/api/v4/profile/settings/{refusedRow.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var put = await client.PutAsJsonAsync(path, Document(Gone, TimeSpan.FromHours(1), "Default", "Weekend", "Night"));

        put.StatusCode.Should().Be(expected);
        (await StoredStoresAsync())[Gone].Should().Equal("Night", "Weekend");
    }

    [Fact]
    public async Task AV1PutOfAnInvalidDocument_DeletesTheStoredOne_AsAV1PostDoes()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = Document(Gone, TimeSpan.FromHours(1), "Default");
        sent["isValid"] = false;

        var put = await client.PutAsJsonAsync("/api/v1/profile", sent);

        put.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredStoresAsync()).Keys.Should().NotContain(Gone);
    }

    [Theory]
    [InlineData("/api/v1/profile", false)]
    [InlineData("/api/v1/profile", true)]
    [InlineData("/api/v3/profile/5f8d0c1e8a7b4c3d9e5f0a01", false)]
    [InlineData("/api/v3/profile/5f8d0c1e8a7b4c3d9e5f0a01", true)]
    public async Task APutWithNoStoreToWrite_Answers400_AndLeavesTheStoredDocumentAsItWas(string path, bool switchStoresOnly)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default", "Weekend")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = Document(Gone, TimeSpan.FromHours(1), "Default");
        sent["store"] = switchStoresOnly
            ? new JsonObject { ["Default@@@@@1700000000000"] = JsonSerializer.SerializeToNode(StoreData()) }
            : new JsonObject();

        var put = await client.PutAsJsonAsync(path, sent);

        put.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await put.Content.ReadAsStringAsync()).Should().Contain(ProfileUpdate.NothingToWriteMessage);
        (await StoredStoresAsync())[Gone].Should().Equal("Default", "Weekend");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task AResentDocument_WrittenThroughV4AndDeleted_UnderItsServedId_RecreatesNothing(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        var rowId = await CreateV4RowAsync(client);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v4/profile/settings/{rowId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await SendAsync(path, client, Document(ServedAs(rowId), TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post, "Default,Weekend")]
    [InlineData(CreatePath.V1Post, "Weekend")]
    [InlineData(CreatePath.SocketDbAdd, "Default,Weekend")]
    [InlineData(CreatePath.SocketDbAdd, "Weekend")]
    [InlineData(CreatePath.V3Array, "Default,Weekend")]
    [InlineData(CreatePath.V3Array, "Weekend")]
    public async Task AResentDocument_ThatDroppedAStoreBeforeItsUserDeletedIt_RecreatesNothing(CreatePath path, string stores)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default", "Weekend")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{Gone}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(path, client, Document(Gone, TimeSpan.FromHours(1), stores.Split(',')));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task ADeletedDocument_SentWithANewStore_RecreatesNothing(CreatePath path)
    {
        var client = await SeedAsync();

        await SendAsync(path, client, Document(Gone, TimeSpan.FromMinutes(30), "Default", "Extra"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Fact]
    public async Task APutOfADeletedDocument_SentWithANewStore_IsRefused_AndWritesNothing()
    {
        var client = await SeedAsync();

        var put = await client.PutAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromMinutes(30), "Extra"));

        put.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post, true)]
    [InlineData(CreatePath.V1Post, false)]
    [InlineData(CreatePath.SocketDbAdd, true)]
    [InlineData(CreatePath.SocketDbAdd, false)]
    [InlineData(CreatePath.V3Array, true)]
    [InlineData(CreatePath.V3Array, false)]
    public async Task AResentDocument_ThatWasErased_RecreatesNothing_UnderItsServedIdOrItsStoredIdWithANewStore(
        CreatePath path, bool underServedId)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(UuidId, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v3/profile/{ServedAs(UuidId)}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(
            path, client,
            underServedId
                ? Document(ServedAs(UuidId), TimeSpan.FromHours(1), "Default")
                : Document(UuidId, TimeSpan.FromHours(1), "Default", "Extra"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Fact]
    public async Task AServedIdThatIsADeletedDocumentsOwnId_ResolvesThatDocument_NotOneItIsTheServedFormOf()
    {
        var client = CreateAuthenticatedClient();
        var served = ServedAs(UuidId);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(served, TimeSpan.FromHours(4), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(UuidId, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var invalid = Document(UuidId, TimeSpan.FromHours(5), "Default");
        invalid["isValid"] = false;
        (await client.PostAsJsonAsync("/api/v1/profile", invalid)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{served}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(CreatePath.V1Post, client, Document(served, TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task AResentDocument_WrittenThroughV4AndErased_UnderItsServedId_RecreatesNothing(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        var rowId = await CreateV4RowAsync(client);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await EraseAsync(client, ServedAs(rowId));

        await SendAsync(path, client, Document(ServedAs(rowId), TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task AResentDocument_WrittenThroughV4AndDeleted_UnderTheUpperCaseOfItsId_RecreatesNothing(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        var rowId = await CreateV4RowAsync(client);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v4/profile/settings/{rowId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await SendAsync(path, client, Document(rowId.ToUpperInvariant(), TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
        (await DefaultsAsync()).Should().Equal($"{Kept}:Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task ANewProfile_SentUnderTheLegacyIdOfAnErasedTreatment_IsWritten(CreatePath path)
    {
        const string shared = "5f8d0c1e8a7b4c3d9e5f0a03";
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/treatments", new
        {
            _id = shared,
            eventType = "Carb Correction",
            carbs = 14,
            created_at = DateTimeOffset.UtcNow.AddHours(-6).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v3/treatments/{shared}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/v3/treatments/{shared}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await SendAsync(path, client, Document(shared, TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync())[shared].Should().Equal("Default");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task AResentDocument_WhoseRowHadALegacyIdWithNoColon_AndWasErased_RecreatesNothing(CreatePath path)
    {
        const string plain = "plainid";
        var client = CreateAuthenticatedClient();
        await CreateV4RowAsync(client, plain);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Kept, TimeSpan.FromHours(3), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await EraseAsync(client, plain);

        await SendAsync(path, client, Document(plain, TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Keys.Should().BeEquivalentTo([Kept]);
    }

    [Fact]
    public async Task ADocumentSentUnderAServedForm_OfTwoDeletedDocuments_ResolvesToTheOrdinalFirst_ThatIsTheDashedId()
    {
        const string dashless = "0192f3a45b6c7d8e9fa0b1c2d3e4f5a6";
        ServedAs(dashless).Should().Be(ServedAs(UuidId), "both ids are one document's served form");
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(UuidId, TimeSpan.FromHours(5), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/v1/profile/{UuidId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/v1/profile", Document(dashless, TimeSpan.FromHours(4), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var invalid = Document(dashless, TimeSpan.FromHours(4), "Default");
        invalid["isValid"] = false;
        (await client.PostAsJsonAsync("/api/v1/profile", invalid)).StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(CreatePath.V1Post, client, Document(ServedAs(UuidId), TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Should().BeEmpty(
            "the dashed id sorts before the dashless one, so the served form is the dashed document, which its user deleted; "
            + "the dashless one only the system deleted would be written again");
    }

    [Theory]
    [InlineData(CreatePath.V1Post, true)]
    [InlineData(CreatePath.SocketDbAdd, true)]
    [InlineData(CreatePath.V3Array, true)]
    [InlineData(CreatePath.V1Post, false)]
    [InlineData(CreatePath.SocketDbAdd, false)]
    [InlineData(CreatePath.V3Array, false)]
    public async Task AUuidDocumentDeletedByItsUser_IsOneDocumentWhicheverCaseItIsSentIn_AndIsNotWrittenAgain(
        CreatePath path, bool storedUpper)
    {
        var (stored, resent) = storedUpper ? (UuidId.ToUpperInvariant(), UuidId) : (UuidId, UuidId.ToUpperInvariant());
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(stored, TimeSpan.FromHours(5), "Default", "Other")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredStoresAsync()).Should().ContainKey(UuidId, "the document id is stored in lower case whichever case it was sent in");
        (await client.DeleteAsync($"/api/v1/profile/{stored}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredStoresAsync()).Should().BeEmpty("precondition: the user deleted the document");

        await SendAsync(path, client, Document(resent, TimeSpan.FromHours(1), "Default", "Other"));

        (await StoredStoresAsync()).Should().BeEmpty("the other case names the document its user deleted");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task ALiveUuidDocument_SentAgainInAnotherCase_ReplacesTheStoredOne_AndKeepsTheCaseOfItsStoreNames(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(UuidId.ToUpperInvariant(), TimeSpan.FromHours(5), "Default", "Weekday-ABC")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await SendAsync(path, client, Document(UuidId, TimeSpan.FromHours(1), "Default", "Weekday-ABC"));

        (await StoredStoresAsync()).Should().BeEquivalentTo(
            new Dictionary<string, string[]> { [UuidId] = ["Default", "Weekday-ABC"] });
    }

    /// <summary>A therapy settings row a build before the document id was stored in lower case wrote, which the backfill has not reached.</summary>
    private async Task InsertUpperCaseRowAsync(string key, bool deletedByUser)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO therapy_settings (id, tenant_id, timestamp, profile_name, legacy_id, deleted_at, deleted_by_user,
                                          dia, delay, is_default, is_externally_managed)
            VALUES (gen_random_uuid(), @tenant, now() - interval '5 hours', 'Default', @key,
                    CASE WHEN @deleted THEN now() END, @deleted, 3, 0, false, false)
            """,
            ("tenant", Fixture.TenantId), ("key", key), ("deleted", deletedByUser));
    }

    private static readonly string[] ProfileTableNames =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    /// <summary>One row of each profile table under an upper-case document id, as a build before the lower-casing wrote them.</summary>
    private async Task InsertUpperCaseDocumentAsync(string documentId)
    {
        await using var conn = await OpenPostgresAsync();
        foreach (var table in ProfileTableNames)
        {
            var settings = table == "therapy_settings";
            await conn.ExecuteAsync(
                $"""
                INSERT INTO {table} (id, tenant_id, timestamp, profile_name, legacy_id{(settings ? ", dia, delay, is_default, is_externally_managed" : ", entries_json")})
                VALUES (gen_random_uuid(), @tenant, now() - interval '5 hours', 'Default', @key{(settings ? ", 3, 0, false, false" : ", '[]'")})
                """,
                ("tenant", Fixture.TenantId), ("key", documentId.ToUpperInvariant() + ":Default"));
        }
    }

    private async Task<long> LiveProfileRowsAsync()
    {
        long live = 0;
        await using var conn = await OpenPostgresAsync();
        foreach (var table in ProfileTableNames)
        {
            live += (await conn.QueryAsync(
                $"SELECT count(*) FROM {table} WHERE tenant_id = @tenant AND deleted_at IS NULL",
                r => r.GetInt64(0), ("tenant", Fixture.TenantId))).Single();
        }

        return live;
    }

    private async Task InsertSettingsRowAsync(string key, int hoursAgo)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO therapy_settings (id, tenant_id, timestamp, profile_name, legacy_id, dia, delay, is_default, is_externally_managed)
            VALUES (gen_random_uuid(), @tenant, now() - make_interval(hours => @hours), split_part(@key, ':', 2), @key, 3, 0, false, false)
            """,
            ("tenant", Fixture.TenantId), ("key", key), ("hours", hoursAgo));
    }

    [Fact]
    public async Task DocumentsHeldInUpperLowerAndMixedCase_AreListedPagedAndCountedAsOneEach_BeforeTheBackfillRuns()
    {
        const string objectId = "507F1F77BCF86CD799439011";
        var (a, b) = (UuidId, "0192f3a4-5b6c-7d8e-9fa0-b1c2d3e4f5a7");
        await InsertSettingsRowAsync(a.ToUpperInvariant() + ":Default", 1);
        await InsertSettingsRowAsync(a + ":Night", 2);
        await InsertSettingsRowAsync("0192F3a4-5B6c-7d8E-9fA0-b1C2d3E4f5A7:Default", 3);
        await InsertSettingsRowAsync(b.ToUpperInvariant() + ":Night", 3);
        await InsertSettingsRowAsync(objectId + ":Default", 4);

        var (ids, count, pages) = await WithTenantScopeAsync(async services =>
        {
            var repository = services.GetRequiredService<ITherapySettingsRepository>();
            var pages = new List<IReadOnlyList<IReadOnlyList<Nocturne.Core.Models.V4.TherapySettings>>>();
            for (var offset = 0; offset < 4; offset++)
                pages.Add(await repository.GetDocumentsAsync(limit: 1, offset, descending: true));
            return (await repository.GetDocumentIdsAsync(), await repository.CountDocumentsAsync(), pages);
        });

        ids.Should().Equal(a, b, objectId);
        count.Should().Be(3);
        pages[0].Single().Should().HaveCount(2, "the upper-case and the lower-case copy of one document list together");
        pages[1].Single().Should().HaveCount(2, "so do the mixed-case and the upper-case copy of the next");
        pages[2].Single().Should().ContainSingle().Which.LegacyId.Should().Be(objectId + ":Default");
        pages[3].Should().BeEmpty();
    }

    [Fact]
    public async Task ADocumentUnderUpperCaseKeysTheBackfillHasNotLowered_IsReadByTheObjectIdFormItWasServedUnder()
    {
        await InsertUpperCaseDocumentAsync(UuidId);

        var read = await WithTenantScopeAsync(async services =>
            await services.GetRequiredService<IProfileProjectionService>().GetStoredProfilesByIdAsync([ServedAs(UuidId)]));

        read.Keys.Should().Equal(ServedAs(UuidId));
        read[ServedAs(UuidId)].Id.Should().Be(UuidId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADocumentUnderUpperCaseKeysTheBackfillHasNotLowered_IsDeletedInEveryTable_ByItsLowerCaseId(bool viaSocket)
    {
        var client = CreateAuthenticatedClient();
        await InsertUpperCaseDocumentAsync(UuidId);
        (await LiveProfileRowsAsync()).Should().Be(ProfileTableNames.Length, "precondition: one live row in each profile table");

        if (!viaSocket)
            (await client.DeleteAsync($"/api/v1/profile/{UuidId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        else
            await WithTenantScopeAsync(async services =>
            {
                await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                    .RemoveAsync(UuidId, CancellationToken.None);
                return true;
            });

        (await LiveProfileRowsAsync()).Should().Be(0, "a delete by the lower-case id reaches rows stored in upper case");
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task ADocumentDeletedByItsUser_UnderAnUpperCaseKeyTheBackfillHasNotLowered_IsNotWrittenAgainInLowerCase(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        await InsertUpperCaseRowAsync(UuidId.ToUpperInvariant() + ":Default", deletedByUser: true);

        await SendAsync(path, client, Document(UuidId, TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(CreatePath.V1Post)]
    [InlineData(CreatePath.SocketDbAdd)]
    [InlineData(CreatePath.V3Array)]
    public async Task ALiveDocument_UnderAnUpperCaseKeyTheBackfillHasNotLowered_IsReplacedInLowerCase_NotWrittenBesideIt(CreatePath path)
    {
        var client = CreateAuthenticatedClient();
        await InsertUpperCaseRowAsync(UuidId.ToUpperInvariant() + ":Default", deletedByUser: false);
        (await StoredStoresAsync()).Should().ContainKey(UuidId, "a read finds the document under its stored form");

        await SendAsync(path, client, Document(UuidId, TimeSpan.FromHours(1), "Default"));

        (await StoredStoresAsync()).Should().BeEquivalentTo(new Dictionary<string, string[]> { [UuidId] = ["Default"] });
    }

    [Fact]
    public async Task TheUserDeletedLookup_AnswersOnlyForTheDocumentsAsked()
    {
        var client = await SeedAsync();
        (await client.PostAsJsonAsync("/api/v1/profile", Document(Gone, TimeSpan.FromHours(1), "Default")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await EraseAsync(client, Gone);

        var forKept = await WithTenantScopeAsync(async services =>
            await services.GetRequiredService<ITherapySettingsRepository>().GetUserDeletedDocumentIdsAsync([Kept]));
        var forGone = await WithTenantScopeAsync(async services =>
            await services.GetRequiredService<ITherapySettingsRepository>().GetUserDeletedDocumentIdsAsync([Gone, Kept]));

        forKept.Should().BeEmpty("the erased document was not asked about");
        forGone.Should().BeEquivalentTo([Gone]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoVersionsOfADocument_AreAnnouncedOnce_AsTheVersionThatWasWritten(bool replace)
    {
        var events = new RecordedEvents();
        await using var scope = OpenTenantScope();
        var service = ActivatorUtilities.CreateInstance<ProfileWriteService>(
            scope.ServiceProvider, (IDataEventSink<Profile>)events);
        Profile Version(params string[] stores) =>
            NightscoutJsonBody.ReadObject<Profile>(JsonSerializer.SerializeToElement(Document(Kept, TimeSpan.FromHours(2), stores)))!;
        var withStores = Version("Default", "Weekend");
        var last = Version("Default");

        var written = !replace
            ? await service.CreateProfilesAsync([withStores, last])
            : await service.ReplaceProfilesAsync([withStores, last], RemoteControlStamp.DocumentTime);

        written.Should().HaveCount(2);
        events.Created.Should().ContainSingle("the document is new here, and its two versions are written as one")
            .Which.Store.Keys.Should().Equal(["Default"], "the event carries the document as stored, the last version");
        events.Updated.Should().BeEmpty();
        (await StoredStoresAsync())[Kept].Should().Equal("Default");

        var noStore = Version("Default");
        noStore.Store.Clear();
        var announced = new RecordedEvents();
        var second = ActivatorUtilities.CreateInstance<ProfileWriteService>(
            scope.ServiceProvider, (IDataEventSink<Profile>)announced);
        var kept = Version("Default");
        await second.CreateProfilesAsync([kept, noStore]);
        announced.Created.Should().BeEmpty("the document is stored, so a create of it settles as an update");
        announced.Updated.Should().ContainSingle().Which.Store.Keys.Should().Equal(["Default"]);
    }

    [Fact]
    public async Task ASocketDbAddWithIsValidFalse_UnderAStoredId_DeletesTheDocument_AsAnInvalidNewOneIsAnswered()
    {
        await SeedAsync();
        JsonObject Invalid(string id)
        {
            var invalid = Document(id, TimeSpan.FromHours(2), "Default");
            invalid["isValid"] = false;
            return invalid;
        }

        var forNew = await WithTenantScopeAsync(async services =>
            await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                .AddAsync(Invalid("5f8d0c1e8a7b4c3d9e5f0a09"), CancellationToken.None));
        var forStored = await WithTenantScopeAsync(async services =>
            await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                .AddAsync(Invalid(Kept), CancellationToken.None));

        (await StoredStoresAsync()).Should().BeEmpty();
        forStored.Select(a => a.Written).Should().Equal(forNew.Select(a => a.Written));
        forStored.Should().HaveCount(forNew.Count);
    }
}
