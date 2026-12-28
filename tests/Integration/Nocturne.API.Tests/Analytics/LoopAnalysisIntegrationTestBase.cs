using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>The tenant, callers and reads every Loop Analysis endpoint's integration tests share.</summary>
public abstract class LoopAnalysisIntegrationTestBase(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    /// <summary>2024-06-10 in Sydney (UTC+10, no DST in June) begins at this instant.</summary>
    protected static readonly DateTime WeekStart = new(2024, 6, 9, 14, 0, 0, DateTimeKind.Utc);
    protected static readonly DateTime PreviousWeekStart = WeekStart.AddDays(-7);

    /// <summary>The local week from <see cref="WeekStart"/>, as query parameters.</summary>
    protected const string Week = "startDate=2024-06-10&endDate=2024-06-16";

    /// <summary>The last <paramref name="days"/> local days in Sydney, through today, as query parameters.</summary>
    protected static string RecentDays(int days, int endDaysAgo = 0)
    {
        var end = SydneyToday().AddDays(-endDaysAgo);
        return $"startDate={end.AddDays(1 - days):yyyy-MM-dd}&endDate={end:yyyy-MM-dd}";
    }

    /// <summary>Today in Sydney.</summary>
    protected static DateOnly SydneyToday() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
        DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney")));

    /// <summary>A scope whose database contexts write as the fixture's tenant.</summary>
    protected IServiceScope TenantScope()
    {
        var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, "loop-analysis", "Loop analysis", true, false));
        return scope;
    }

    protected async Task SeedProfileAsync(string timezone)
    {
        static object[] Values(double value) => [new { time = "00:00", value }];
        var document = new
        {
            defaultProfile = "Default",
            startDate = "2024-01-01T00:00:00.000Z",
            mills = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            units = "mg/dl",
            store = new Dictionary<string, object>
            {
                ["Default"] = new
                {
                    dia = 4,
                    carbs_hr = 20,
                    timezone,
                    units = "mg/dl",
                    basal = Values(1.0),
                    carbratio = Values(10),
                    sens = Values(50),
                    target_low = Values(90),
                    target_high = Values(140),
                },
            },
        };
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A visitor of a new share link of <paramref name="scopes"/>: glucose, treatments and reports when none are given.</summary>
    protected async Task<HttpClient> CreateShareClientAsync(bool fullHistory = true, params string[] scopes)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = scopes.Length > 0 ? scopes : [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.ReportsRead] }))
            .EnsureSuccessStatusCode();
        (await owner.PutAsJsonAsync("/api/v4/share/full-history", new { fullHistory }))
            .EnsureSuccessStatusCode();

        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = new Uri(link.GetProperty("url").GetString()!).Authority;
        return client;
    }

    /// <summary>A guest who has opened a new guest link of <paramref name="scopes"/>.</summary>
    protected async Task<HttpClient> CreateGuestClientAsync(bool fullHistory, params string[] scopes)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsJsonAsync("/api/v4/guest-links", new { label = "Analytics guest", scopes }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        if (!fullHistory)
        {
            await using var conn = await OpenPostgresAsync();
            await conn.PinTenantAsync(Fixture.TenantId);
            await conn.ExecuteAsync(
                "UPDATE oauth_grants SET limit_to_24_hours = true WHERE id = @id",
                ("id", link.GetProperty("info").GetProperty("id").GetGuid()));
        }

        var guest = Fixture.CreateHttpClient(new HttpClientHandler { UseCookies = true });
        (await guest.PostAsJsonAsync("/api/v4/guest-links/activate", new { code = link.GetProperty("code").GetString() }))
            .EnsureSuccessStatusCode();
        return guest;
    }

    protected async Task<HttpClient> CreateTokenClientAsync(params string[] scopes)
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Loop analysis member");
        var accessToken = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);

        using var member = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, accessToken);
        var response = await member.PostAsJsonAsync("/api/auth/direct-grants", new { label = "loop-analysis", scopes });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        var token = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("token").GetString()!;
        return AuthTestHelpers.CreateBearerClient(Fixture, token);
    }

    protected static async Task<JsonElement> GetOkAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    protected static bool Absent(JsonElement element, string property) =>
        !element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null;
}
