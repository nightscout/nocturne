using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A dose a sync could not read stands on its connector and in the owner's bell, until a later sync reads it or the
/// owner dismisses it.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ConnectorUnreadRecordsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly UnreadRecord Dose = new(UnreadRecordKind.Insulin, "bolus:1", DateTime.UtcNow.AddHours(-1));

    private async Task SyncAsync(IReadOnlyCollection<UnreadRecord> leftOut, params string[] read)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:unread-records");
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationRepository>()
            .SaveConfigurationAsync("glooko", "{}", null, "test", CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Unread
            .KeepAsync(DataSources.GlookoConnector, leftOut, read);
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var token = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId);
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(Fixture.CookieOrigin, new Cookie(".Nocturne.AccessToken", token));
        return Fixture.CreateHttpClient(handler);
    }

    private static async Task<JsonElement?> NoteAsync(HttpClient client)
    {
        var statuses = await client.GetFromJsonAsync<JsonElement>("/api/v4/connectors/status");
        var glooko = statuses.EnumerateArray().Single(s => s.GetProperty("id").GetString() == "glooko");
        return glooko.TryGetProperty("unread", out var unread) && unread.ValueKind == JsonValueKind.Object ? unread : null;
    }

    private static async Task<int> InBellAsync(HttpClient client)
    {
        var notifications = await client.GetFromJsonAsync<JsonElement>("/api/v4/notifications");
        return notifications.EnumerateArray().Count(n => n.GetProperty("type").GetString() == "connector.insulin_unread");
    }

    [Fact]
    public async Task ADoseLeftOutIsShownAndTold_UntilASyncReadsIt()
    {
        using var client = await SignedInAsync();
        await SyncAsync([Dose]);
        await SyncAsync([Dose]);

        (await NoteAsync(client))!.Value.GetProperty("doses").GetInt32().Should().Be(1);
        (await InBellAsync(client)).Should().Be(1);

        await SyncAsync([], Dose.Key);

        (await NoteAsync(client)).Should().BeNull();
        (await InBellAsync(client)).Should().Be(0);
    }

    [Fact]
    public async Task DeletingTheConnectorTakesTheNoteOutOfTheBell()
    {
        using var client = await SignedInAsync();
        await SyncAsync([Dose]);
        (await InBellAsync(client)).Should().Be(1);

        (await client.DeleteAsync("/api/v4/connectors/config/glooko")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await InBellAsync(client)).Should().Be(0);
    }

    [Fact]
    public async Task ADismissedNoteDoesNotComeBackForTheSameDose()
    {
        using var client = await SignedInAsync();
        await SyncAsync([Dose]);
        var through = (await NoteAsync(client))!.Value.GetProperty("through").GetString();

        var dismissed = await client.PostAsJsonAsync("/api/v4/connectors/glooko/unread/dismiss", new { through });

        dismissed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await SyncAsync([Dose]);
        (await NoteAsync(client)).Should().BeNull();
        (await InBellAsync(client)).Should().Be(0);
    }
}
