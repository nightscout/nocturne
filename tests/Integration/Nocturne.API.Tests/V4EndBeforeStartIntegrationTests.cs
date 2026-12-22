using System.Net;
using System.Text;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A V4 write that ends before it starts is answered with a 400 that names the property, whether it
/// comes alone, in a batch, or as an update.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class V4EndBeforeStartIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Session = """{"startTime":"2026-03-10T22:00:00Z","endTime":"2026-03-10T21:00:00Z"}""";
    private const string NoStart = """{"endTime":"2026-03-10T21:00:00Z"}""";
    private const string BadStage = """{"startTime":"2026-03-10T22:00:00Z","endTime":"2026-03-11T06:00:00Z","stages":[{"startTime":"2026-03-10T23:00:00Z","endTime":"2026-03-10T22:30:00Z"}]}""";
    private const string UntimedSample = """{"startTime":"2026-03-10T22:00:00Z","endTime":"2026-03-11T06:00:00Z","biometricSamples":[{"heartRate":52}]}""";
    private const string Period = """{"startDate":"2026-03-10","endDate":"2026-03-09"}""";
    private const string Activity = """{"mills":1773180000000,"type":"walk","duration":-30}""";

    [Theory]
    [InlineData("POST", "sleep/sessions", Session, "EndTime must not be before StartTime")]
    [InlineData("POST", "sleep/sessions/bulk", $"[{Session}]", "Sleep session at index 0 is invalid: EndTime: EndTime must not be before StartTime")]
    [InlineData("PUT", "sleep/sessions/{id}", Session, "EndTime must not be before StartTime")]
    [InlineData("POST", "sleep/sessions", NoStart, "Timestamp is required")]
    [InlineData("POST", "sleep/sessions/bulk", $"[{NoStart}]", "Sleep session at index 0 is invalid: StartTime: Timestamp is required")]
    [InlineData("PUT", "sleep/sessions/{id}", NoStart, "Timestamp is required")]
    [InlineData("POST", "sleep/sessions", BadStage, "Stages[0].EndTime must not be before StartTime")]
    [InlineData("POST", "sleep/sessions/bulk", $"[{BadStage}]", "Sleep session at index 0 is invalid: Stages[0].EndTime")]
    [InlineData("PUT", "sleep/sessions/{id}", BadStage, "Stages[0].EndTime must not be before StartTime")]
    [InlineData("POST", "sleep/sessions", UntimedSample, "BiometricSamples[0].Timestamp")]
    [InlineData("POST", "sleep/sessions/bulk", $"[{UntimedSample}]", "Sleep session at index 0 is invalid: BiometricSamples[0].Timestamp: Timestamp is required")]
    [InlineData("PUT", "sleep/sessions/{id}", UntimedSample, "BiometricSamples[0].Timestamp")]
    [InlineData("POST", "patient-record/devices", Period, "EndDate must not be before StartDate")]
    [InlineData("PUT", "patient-record/devices/{id}", Period, "EndDate must not be before StartDate")]
    [InlineData("POST", "patient-record/insulins", Period, "EndDate must not be before StartDate")]
    [InlineData("PUT", "patient-record/insulins/{id}", Period, "EndDate must not be before StartDate")]
    [InlineData("POST", "activity", $"[{Activity}]", "Activity at index 0 is invalid: Duration")]
    [InlineData("PUT", "activity/{id}", Activity, "Duration must be")]
    public async Task AWriteThatEndsBeforeItStarts_IsRefused(string method, string route, string body, string reason)
    {
        using var client = CreateAuthenticatedClient();
        using var message = new HttpRequestMessage(
            new HttpMethod(method), "/api/v4/" + route.Replace("{id}", Guid.NewGuid().ToString()))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        using var response = await client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(reason);
    }
}
