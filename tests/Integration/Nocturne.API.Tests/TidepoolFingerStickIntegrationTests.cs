using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>Finger sticks of Tidepool that were stored as sensor readings, from the connector's run to what the APIs serve.</summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TidepoolFingerStickIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static JsonObject Stick(string id, DateTimeOffset at, double mgdl, string? subType = null, string device = "meter") => new()
    {
        ["id"] = id,
        ["type"] = "smbg",
        ["subType"] = subType,
        ["deviceId"] = device,
        ["time"] = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        ["units"] = "mg/dL",
        ["value"] = mgdl,
    };

    private async Task<T> PublishAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:tidepool-finger-sticks");
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    private Task StoreReadingsAsync(params (string Id, DateTimeOffset At, double Mgdl)[] readings) => PublishAsync(store =>
        store.Glucose.PublishSensorGlucoseAsync(
            readings.Select(reading => new SensorGlucose
            {
                LegacyId = $"tidepool_{reading.Id}",
                Timestamp = reading.At.UtcDateTime,
                Mgdl = reading.Mgdl,
                Device = DataSources.TidepoolConnector,
                DataSource = DataSources.TidepoolConnector,
            }), DataSources.TidepoolConnector, WriteOrigin.Live));

    private async Task SyncAsync(params JsonObject[] sticks)
    {
        var handler = new Tidepool(new JsonArray([.. sticks.Select(stick => stick.DeepClone())]).ToJsonString());
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var result = await PublishAsync(store => new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, store).SyncDataAsync(
                new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None));
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    private async Task<JsonNode> GetAsync(string url) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;

    private async Task<IEnumerable<double>> ReadingsAsync() =>
        (await GetAsync("/api/v1/entries.json?count=50&find[date][$gte]=0")).AsArray().Select(entry => entry!["sgv"]!.GetValue<double>());

    private async Task<IEnumerable<(double Glucose, string? Type)>> ChecksAsync() =>
        (await GetAsync("/api/v1/treatments.json?count=50&find[created_at][$gte]=2000-01-01")).AsArray()
            .Where(treatment => treatment!["eventType"]!.GetValue<string>() == "BG Check")
            .Select(treatment => (treatment!["glucose"]!.GetValue<double>(), treatment["glucoseType"]?.GetValue<string>()));

    [Fact]
    public async Task StoredFingerSticks_LeaveTheReadings_AndAreServedAsBgChecks()
    {
        var old = _now.AddYears(-1);
        var recent = _now.AddHours(-2);
        await StoreReadingsAsync(("old", old, 90), ("recent", recent, 140), ("sensor", recent.AddMinutes(5), 150));
        (await ReadingsAsync()).Should().BeEquivalentTo([90d, 140, 150]);
        JsonObject[] sticks =
        [
            Stick("old", old, 90), Stick("recent", recent, 140), Stick("copy", recent.AddMinutes(2), 140, "linked", "pump"),
            Stick("scan", _now.AddHours(-1), 160, "scanned"),
        ];

        await SyncAsync(sticks);
        await SyncAsync(sticks);

        (await ReadingsAsync()).Should().Equal(150);
        (await ChecksAsync()).Should().BeEquivalentTo([(90d, "Finger"), (140d, "Finger"), (160d, "Sensor")]);
    }

    [Fact]
    public async Task AFingerStickAPersonDeleted_DoesNotComeBackAsACheck()
    {
        var at = _now.AddHours(-2);
        await StoreReadingsAsync(("wrong", at, 40), ("right", at.AddMinutes(-30), 140));
        var id = (await GetAsync("/api/v4/glucose/sensor"))["data"]!.AsArray()
            .Single(reading => reading!["mgdl"]!.GetValue<double>() == 40)!["id"]!.GetValue<string>();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/glucose/sensor/{id}")).EnsureSuccessStatusCode();

        await SyncAsync(Stick("wrong", at, 40), Stick("right", at.AddMinutes(-30), 140));

        (await ReadingsAsync()).Should().BeEmpty();
        (await ChecksAsync()).Select(check => check.Glucose).Should().Equal(140);
    }

    /// <summary>The meter is uploaded after the pump that has a copy of its test.</summary>
    [Fact]
    public async Task ACopyThatIsStored_GoesWhenItsOriginalArrives()
    {
        var copy = Stick("copy", _now.AddHours(-2), 140, "linked", "pump");
        await SyncAsync(copy);
        (await ChecksAsync()).Should().ContainSingle();

        await SyncAsync(copy, Stick("meter", _now.AddHours(-2).AddMinutes(-3), 140));

        (await GetAsync("/api/v4/observations/bg-checks"))["data"]!.AsArray().Should().ContainSingle()
            .Which!["mills"]!.GetValue<long>().Should().Be(_now.AddHours(-2).AddMinutes(-3).ToUnixTimeMilliseconds());
    }

    private sealed class Tidepool(string sticks) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var signIn = request.RequestUri!.AbsolutePath == "/auth/login";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    signIn ? """{"userid":"user-1"}""" : request.RequestUri.Query.Contains("type=smbg") ? sticks : "[]",
                    Encoding.UTF8, "application/json"),
            };
            if (signIn)
                response.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
            return Task.FromResult(response);
        }
    }
}
