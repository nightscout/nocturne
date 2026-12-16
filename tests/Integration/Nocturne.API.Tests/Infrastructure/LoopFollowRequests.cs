using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Integration.Infrastructure;

internal static class LoopFollowRequests
{
    // LoopFollow sends a read-only query token. Keep it off the uploader client for every request.
    internal static async Task<string> TokenAsync(ApiIntegrationTestFixture fixture, Guid owner, string slug)
    {
        var session = await AuthTestHelpers.IssueSessionTokenAsync(fixture, owner);
        using var client = AuthTestHelpers.CreateTenantBearerClient(
            fixture, slug, AuthTestHelpers.GetBaseDomain(fixture.ApiClient), session);
        var response = await client.PostAsJsonAsync("/api/auth/direct-grants", new
        {
            label = "LoopFollow",
            scopes = new[] { Scope.TherapyRead, Scope.DevicesRead, Scope.TreatmentsRead },
        });
        response.EnsureSuccessStatusCode();
        return Uri.EscapeDataString((await response.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>());
    }

    internal static Task<string> TokenAsync(ApiIntegrationTestFixture fixture) =>
        TokenAsync(fixture, fixture.OwnerSubjectId, ApiIntegrationTestFixture.TenantSlug);

    // LoopFollow's one-day WebLoadNSTreatments request uses UTC to the second without a zone suffix.
    internal static string TreatmentsQuery(DateTimeOffset now, string token) =>
        $"/api/v1/treatments.json?token={token}&count=5000"
        + $"&find[created_at][$gte]={now.AddDays(-1):yyyy-MM-ddTHH:mm:ss}"
        + $"&find[created_at][$lte]={now.AddHours(6):yyyy-MM-ddTHH:mm:ss}";
}
