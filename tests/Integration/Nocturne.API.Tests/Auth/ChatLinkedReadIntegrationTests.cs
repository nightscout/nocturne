using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// What a chat account reads through its link is what the linked member may read now: the bot's
/// instance key, which reads everything, decides nothing.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ChatLinkedReadIntegrationTests : ApiIntegrationTestBase
{
    private const string Platform = "discord";

    public ChatLinkedReadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("glucose.read", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData("alerts.read", HttpStatusCode.Forbidden, HttpStatusCode.OK)]
    [InlineData("glucose.read alerts.read", HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData("", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task Each_read_needs_the_members_own_permission_for_it(
        string permissions, HttpStatusCode glucose, HttpStatusCode alerts)
    {
        await WriteReadingAsync(DateTimeOffset.UtcNow.AddMinutes(-5), 202);
        var link = await LinkMemberAsync(permissions.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        using var bot = BotClient();

        using var glucoseResponse = await bot.GetAsync(link.Path("glucose"));
        using var alertsResponse = await bot.GetAsync(link.Path("alerts"));

        glucoseResponse.StatusCode.Should().Be(glucose);
        alertsResponse.StatusCode.Should().Be(alerts);
        if (glucose == HttpStatusCode.OK)
            (await ReadingAsync(glucoseResponse)).Should().Be(202);
    }

    [Theory]
    [InlineData(false, 101)]
    [InlineData(true, null)]
    public async Task A_member_limited_to_24_hours_reads_no_older_reading(bool limited, int? expected)
    {
        await WriteReadingAsync(DateTimeOffset.UtcNow.AddDays(-3), 101);
        var link = await LinkMemberAsync(["glucose.read"], limited);
        using var bot = BotClient();

        using var response = await bot.GetAsync(link.Path("glucose"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadingAsync(response)).Should().Be(expected);
    }

    [Fact]
    public async Task A_member_who_left_reads_nothing_through_the_link_they_kept()
    {
        await WriteReadingAsync(DateTimeOffset.UtcNow.AddMinutes(-5), 202);
        var link = await LinkMemberAsync(["glucose.read", "alerts.read"]);
        using var bot = BotClient();
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(Fixture.TenantId);
            await conn.ExecuteAsync("DELETE FROM tenant_members WHERE subject_id = @subject", ("subject", link.SubjectId));
        }

        foreach (var read in new[] { "glucose", "alerts" })
        {
            using var response = await bot.GetAsync(link.Path(read));
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_link_is_read_only_for_the_chat_account_on_it_and_only_by_the_bot()
    {
        var link = await LinkMemberAsync(["glucose.read", "alerts.read"]);
        using var bot = BotClient();

        foreach (var read in new[] { "glucose", "alerts" })
        {
            using var other = await bot.GetAsync((link with { Account = "someone-else" }).Path(read));
            other.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var person = await AuthenticatedClient.GetAsync(link.Path(read));
            person.IsSuccessStatusCode.Should().BeFalse();
        }
    }

    private sealed record Link(Guid Id, Guid SubjectId, string Account)
    {
        public string Path(string read) =>
            $"/api/v4/chat-identity/directory/links/{Id}/{read}?platform={Platform}&platformUserId={Account}";
    }

    private async Task<Link> LinkMemberAsync(string[] permissions, bool limitTo24Hours = false)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, "Chat Member", permissions);
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync(
            "UPDATE tenant_members SET limit_to_24_hours = @limited WHERE subject_id = @subject;",
            ("subject", subjectId), ("limited", limitTo24Hours));

        var link = new Link(Guid.CreateVersion7(), subjectId, $"chat-{subjectId:N}");
        await conn.ExecuteAsync(
            """
            INSERT INTO chat_identity_directory
                (id, platform, platform_user_id, tenant_id, nocturne_user_id, label, display_name, is_default, created_at)
            VALUES (@id, @platform, @account, @tenant, @subject, 'home', 'Home', true, now());
            """,
            ("id", link.Id), ("platform", Platform), ("account", link.Account),
            ("tenant", Fixture.TenantId), ("subject", subjectId));
        return link;
    }

    private async Task WriteReadingAsync(DateTimeOffset at, int sgv)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new
            {
                type = "sgv", sgv, direction = "Flat",
                date = at.ToUnixTimeMilliseconds(), dateString = at.UtcDateTime.ToString("o"),
            },
        });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private static async Task<int?> ReadingAsync(HttpResponseMessage response) =>
        (int?)(await response.Content.ReadFromJsonAsync<JsonObject>())!["reading"]?["sgv"]?.GetValue<double>();

    private HttpClient BotClient()
    {
        var client = Fixture.CreateHttpClient("nocturne-api", "http");
        client.DefaultRequestHeaders.Add("X-Instance-Key", HashUtils.Sha256Hex(ApiIntegrationTestFixture.InstanceKey));
        client.DefaultRequestHeaders.Add("X-Instance-Service", "bot");
        return client;
    }
}
