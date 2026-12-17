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
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A profile document its user deleted, sent again through v1, a socket <c>dbAdd</c> or the shared create, is
/// refused whole: it leaves the stored default as it was, is announced to nothing, and reads back as nothing.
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

    private Task<string[]> DefaultsAsync() =>
        WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<ITherapySettingsRepository>().GetDefaultsAsync())
                .Select(row => row.LegacyId!).ToArray());

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:profile-refused-resend");

    private sealed class RecordedEvents : IDataEventSink<Profile>
    {
        public List<Profile> Created { get; } = [];

        public Task OnCreatedAsync(IReadOnlyList<Profile> items, CancellationToken ct = default)
        {
            Created.AddRange(items);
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
}
