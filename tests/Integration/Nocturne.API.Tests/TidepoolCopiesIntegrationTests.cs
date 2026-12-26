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
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A dose that several apps uploaded to Tidepool, from the connector through the store to what a person reads.</summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TidepoolCopiesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds());

    private JsonObject Bolus(string id, double units = 2, string subType = "normal", int millisLater = 0) => new()
    {
        ["id"] = id,
        ["type"] = "bolus",
        ["subType"] = subType,
        ["normal"] = units,
        ["time"] = _at.AddMilliseconds(millisLater).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    private async Task<HttpClient> SignedInAsync()
    {
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(
            Fixture.CookieOrigin,
            new Cookie(".Nocturne.AccessToken", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId)));
        return Fixture.CreateHttpClient(handler);
    }

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:tidepool-copies");

    private async Task<T> PublishAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = OpenScope();
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    private async Task SyncAsync(params JsonObject[] boluses)
    {
        var handler = new Tidepool(new JsonArray([.. boluses]).ToJsonString());
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var result = await PublishAsync(store => new TidepoolConnectorService(
            new HttpClient(handler), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(handler), new ConnectorTokenCache(TimeProvider.System), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System),
            TimeProvider.System, store).SyncDataAsync(
                new SyncRequest { From = _at.UtcDateTime.AddDays(-1), To = DateTime.UtcNow, DataTypes = [SyncDataType.Boluses] },
                new TidepoolConnectorConfiguration { Username = "user@example.com", Password = "secret" }, CancellationToken.None));
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    /// <summary>The totals of a period without a reading are left out, and a dose on board needs an insulin.</summary>
    private async Task SetUpReadsAsync()
    {
        await SetPrimaryBolusInsulinAsync();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", Enumerable.Range(1, 12)
            .Select(i => new { type = "sgv", sgv = 100 + i, date = _at.AddMinutes(-5 * i).ToUnixTimeMilliseconds() }))).EnsureSuccessStatusCode();
    }

    private Task SyncNightscoutAsync() => PublishAsync(store => store.Treatments.PublishTreatmentsAsync(
        [
            new Treatment
            {
                Id = "5f00000000000000000000c1", EventType = "Correction Bolus", Mills = _at.ToUnixTimeMilliseconds(), Insulin = 2,
                DataSource = DataSources.NightscoutConnector,
            },
        ],
        DataSources.NightscoutConnector, WriteOrigin.Live));

    private async Task<JsonNode> GetAsync(string url) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;

    private async Task<JsonNode> ShouldCountAsync(double units)
    {
        var stored = (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray();
        stored.Should().ContainSingle();
        stored[0]!["insulin"]!.GetValue<double>().Should().Be(units);
        (await GetAsync("/api/v1/treatments?count=10")).AsArray().Should().ContainSingle()
            .Which!["insulin"]!.GetValue<double>().Should().Be(units);
        (await GetAsync("/api/v3/treatments?limit=10"))["result"]!.AsArray().Should().ContainSingle();
        var delivery = (await GetAsync("/api/v4/statistics/periods"))["lastDay"]!["insulinDelivery"]!;
        (delivery["automaticBolus"]!.GetValue<double>() + delivery["manualBolus"]!.GetValue<double>()).Should().BeApproximately(units, 1e-9);
        (await GetAsync("/api/v1/iob"))["iob"]!.GetValue<double>().Should().BeInRange(0.6 * units, units);
        return stored[0]!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseSeveralAppsUploaded_CountsOnce_OverManySyncs(bool? nightscoutFirst)
    {
        await SetUpReadsAsync();
        JsonObject[] Copies() => [Bolus("c1", subType: "automated"), Bolus("c2"), Bolus("c3")];
        if (nightscoutFirst is true)
            await SyncNightscoutAsync();

        await SyncAsync(Copies());
        var counted = (await ShouldCountAsync(2))["id"]!.GetValue<string>();
        if (nightscoutFirst is false)
            await SyncNightscoutAsync();
        await SyncAsync(Copies());
        await SyncAsync([Bolus("c0"), .. Copies()]);

        (await ShouldCountAsync(2))["id"]!.GetValue<string>().Should().Be(counted);
    }

    [Fact]
    public async Task ADoseAMillisecondLaterOrOfAnotherSize_CountsBesideIt()
    {
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3", millisLater: 1), Bolus("c4", units: 2.05));

        (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray()
            .Select(b => b!["insulin"]!.GetValue<double>()).Should().BeEquivalentTo([2, 2, 2.05]);
    }

    private async Task<double[]> CountedAsync() =>
        [.. (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray().Select(b => b!["insulin"]!.GetValue<double>()).Order()];

    [Fact]
    public async Task ACopyTidepoolCorrects_IsADoseOfItsOwnAsLongAsTheAmountsDiffer()
    {
        await SyncAsync(Bolus("c1"), Bolus("c2", units: 1.3));
        (await CountedAsync()).Should().Equal(1.3, 2);

        await SyncAsync(Bolus("c1"), Bolus("c2"));
        await ReconcileAsync();
        (await CountedAsync()).Should().Equal(2);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2"));
        (await CountedAsync()).Should().Equal(0.5, 2);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5));
        await ReconcileAsync();
        (await CountedAsync()).Should().Equal(0.5);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5, millisLater: 60_000));
        (await CountedAsync()).Should().Equal(0.5, 0.5);

        await SyncAsync(Bolus("c1", units: 0.5), Bolus("c2", units: 0.5, millisLater: 60_000), Bolus("c3", units: 0.5, millisLater: 60_000));
        (await CountedAsync()).Should().Equal([0.5, 0.5], "the new copy is one of the dose at its corrected time");
    }

    /// <summary>The reconcile leaves links younger than its lag to a later pass, so they are made older first.</summary>
    private async Task ReconcileAsync()
    {
        await using (var connection = await OpenPostgresAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE linked_records SET sys_created_at = sys_created_at - interval '5 minutes' WHERE tenant_id = @tenant";
            command.Parameters.AddWithValue("tenant", Fixture.TenantId);
            await command.ExecuteNonQueryAsync();
        }

        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IDuplicateReconciler>()
            .ReconcileNewLinksAsync(5000, 10, skipBatchAfterFailures: null, CancellationToken.None);
    }

    [Fact]
    public async Task ALateCopy_StaysBehindACorrection_AndDoesNotBringADeletedDoseBack()
    {
        using var person = await SignedInAsync();
        await SyncAsync(Bolus("c1"));
        var id = (await GetAsync("/api/v4/insulin/boluses"))["data"]![0]!["id"]!.GetValue<string>();

        (await person.PutAsJsonAsync($"/api/v4/insulin/boluses/{id}", new JsonObject { ["timestamp"] = _at, ["insulin"] = 1 }))
            .EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"));
        (await CountedAsync()).Should().Equal(1);

        (await person.DeleteAsync($"/api/v4/insulin/boluses/{id}")).EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3"), Bolus("c4", units: 3));
        (await CountedAsync()).Should().Equal(3);

        (await person.PostAsync($"/api/v4/insulin/boluses/{id}/restore", null)).EnsureSuccessStatusCode();
        await SyncAsync(Bolus("c1"), Bolus("c2"), Bolus("c3"), Bolus("c4", units: 3));
        (await CountedAsync()).Should().Equal(1, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditOrADelete_ActsOnTheDose_AlsoAfterTheNextSyncs(bool delete)
    {
        await SetUpReadsAsync();
        JsonObject[] Copies() => [Bolus("c1"), Bolus("c2"), Bolus("c3")];
        await SyncAsync(Copies());
        var id = (await ShouldCountAsync(2))["id"]!.GetValue<string>();
        using var person = await SignedInAsync();
        (delete
            ? await person.DeleteAsync($"/api/v4/insulin/boluses/{id}")
            : await person.PutAsJsonAsync($"/api/v4/insulin/boluses/{id}", new JsonObject { ["timestamp"] = _at, ["insulin"] = 1 }))
            .EnsureSuccessStatusCode();

        await SyncAsync(Copies());
        if (!delete)
            await SyncNightscoutAsync();
        await SyncAsync(Copies());

        if (delete)
            (await GetAsync("/api/v4/insulin/boluses"))["data"]!.AsArray().Should().BeEmpty();
        else
            (await ShouldCountAsync(1))["id"]!.GetValue<string>().Should().Be(id);
    }

    private sealed class Tidepool(string boluses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var login = request.RequestUri!.AbsolutePath == "/auth/login";
            var bolus = Uri.UnescapeDataString(request.RequestUri.Query).Contains("type=bolus", StringComparison.Ordinal);
            var answer = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(login ? """{"userid":"u1"}""" : bolus ? boluses : "[]", Encoding.UTF8, "application/json"),
            };
            if (login)
                answer.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
            return Task.FromResult(answer);
        }
    }
}
