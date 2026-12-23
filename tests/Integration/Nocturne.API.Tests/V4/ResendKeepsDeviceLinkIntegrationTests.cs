using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// A record sent again without its device, after a second device made the match ambiguous, over HTTP.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ResendKeepsDeviceLinkIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddHours(-1);

    private static async Task<Guid> RegisterAsync(HttpClient client, string category, string model)
    {
        var response = await client.PostAsJsonAsync("/api/v4/patient-record/devices", new
        {
            deviceCategory = category,
            manufacturer = "Acme",
            model,
            startDate = DateOnly.FromDateTime(At.UtcDateTime.AddDays(-5)).ToString("yyyy-MM-dd"),
            isCurrent = true,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<(Guid Id, Guid? Device)> SendAsync(HttpClient client, string route, bool bulk, object record)
    {
        var response = bulk
            ? await client.PostAsJsonAsync($"/api/v4/{route}/bulk", new[] { record })
            : await client.PostAsJsonAsync($"/api/v4/{route}", record);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var written = bulk ? body.EnumerateArray().Single() : body;
        var id = written.GetProperty("id").GetGuid();

        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/v4/{route}/{id}");
        Guid? device = stored.TryGetProperty("patientDeviceId", out var link) && link.ValueKind == JsonValueKind.String
            ? link.GetGuid()
            : null;
        return (id, device);
    }

    [Theory]
    [InlineData("glucose/sensor", "CGM", false)]
    [InlineData("glucose/sensor", "CGM", true)]
    [InlineData("insulin/boluses", "InsulinPump", false)]
    [InlineData("insulin/boluses", "InsulinPump", true)]
    [InlineData("observations/device-events", "InsulinPump", false)]
    [InlineData("observations/device-events", "InsulinPump", true)]
    public async Task AResendAfterASecondDevice_KeepsTheLink_UntilTheUploaderSaysOtherwise(
        string route, string category, bool bulk)
    {
        using var client = CreateAuthenticatedClient();
        var worn = await RegisterAsync(client, category, "One");
        var record = new Dictionary<string, object>
        {
            ["timestamp"] = At,
            ["mgdl"] = 120,
            ["insulin"] = 1.5,
            ["eventType"] = "SiteChange",
            ["dataSource"] = "test-uploader",
            ["syncIdentifier"] = Guid.NewGuid().ToString(),
        };
        if (route != "glucose/sensor") record.Remove("mgdl");
        if (route != "insulin/boluses") record.Remove("insulin");
        if (route != "observations/device-events") record.Remove("eventType");

        var first = await SendAsync(client, route, bulk, record);
        first.Device.Should().Be(worn, "the only device worn that day is matched");

        var second = await RegisterAsync(client, category, "Two");
        (await SendAsync(client, route, bulk, record)).Should().Be((first.Id, (Guid?)worn));

        record["patientDeviceId"] = second;
        (await SendAsync(client, route, bulk, record)).Should().Be((first.Id, (Guid?)second));

        record["patientDeviceId"] = Guid.Empty;
        (await SendAsync(client, route, bulk, record)).Should().Be((first.Id, (Guid?)null));
    }
}
