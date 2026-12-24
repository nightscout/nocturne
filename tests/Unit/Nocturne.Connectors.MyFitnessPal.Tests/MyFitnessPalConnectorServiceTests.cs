using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Core.Contracts.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.MyFitnessPal.Tests;

public class MyFitnessPalConnectorServiceTests
{
    /// <summary>
    /// The legacy diary is the second host this connector talks to, and it rejects a revoked token
    /// the same way the GraphQL host does. A token left cached after that is re-sent for its full
    /// 30-day nominal lifetime. Only a 401 drops it: a 403 from this host is more likely a WAF
    /// block, and re-minting a token every cycle risks rate-limiting the login itself.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task SyncDataAsync_DropsTheCachedToken_OnlyWhenTheDiaryHostRejectsIt(
        HttpStatusCode diaryStatus, bool expectTokenDropped)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var handler = new MfpStubHandler(today, diaryStatus);
        var fixture = new ServiceFixture(handler);

        await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.Food],
                From = DateTime.UtcNow.AddDays(-1),
                To = DateTime.UtcNow.AddDays(1),
            },
            fixture.Config,
            CancellationToken.None);

        handler.DiaryRequests.Should().Be(1, "the day with entries must have been read");

        var session = await fixture.TokenProvider.GetCachedSessionAsync();
        (session == null).Should().Be(expectTokenDropped);
    }

    /// <summary>The GraphQL host refuses the run's first request, so the diary host is never asked.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task SyncDataAsync_DropsTheCachedToken_OnlyWhenTheGraphQlHostRejectsIt(
        HttpStatusCode graphStatus, bool expectTokenDropped)
    {
        var handler = new MfpStubHandler(new DateOnly(2026, 7, 18), HttpStatusCode.OK, graphStatus: graphStatus);
        var fixture = new ServiceFixture(handler);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        handler.DiaryRequests.Should().Be(0);
        var session = await fixture.TokenProvider.GetCachedSessionAsync();
        (session == null).Should().Be(expectTokenDropped);
    }

    [Theory]
    [InlineData("null", 1)]
    [InlineData("0", 0)]
    public async Task SyncDataAsync_CountsAnEntryWithNoCarbsValue(string carbs, int unreadable)
    {
        var handler = new MfpStubHandler(DateOnly.FromDateTime(DateTime.UtcNow), HttpStatusCode.OK, carbs);
        var fixture = new ServiceFixture(handler);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.Food],
                From = DateTime.UtcNow.AddDays(-2),
                To = DateTime.UtcNow.AddDays(2),
            },
            fixture.Config,
            CancellationToken.None);

        result.ItemsUnreadable.Should().Be(unreadable);
    }

    /// <summary>
    /// A scheduled run with food switched off has nothing to fetch, so it succeeds and makes no call,
    /// not even a sign-in.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_FoodOff_SucceedsWithoutAVendorCall()
    {
        var handler = new MfpStubHandler(DateOnly.FromDateTime(DateTime.UtcNow), HttpStatusCode.OK);
        var fixture = new ServiceFixture(handler);
        fixture.Config.SyncFood = false;

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        handler.Requests.Should().Be(0);
    }

    private sealed class ServiceFixture
    {
        internal MyFitnessPalConnectorService Service { get; }
        internal MyFitnessPalAuthTokenProvider TokenProvider { get; }

        internal MyFitnessPalConnectorConfiguration Config { get; } = new()
        {
            Username = "user@example.com",
            Password = "secret",
        };

        internal ServiceFixture(MfpStubHandler handler)
        {
            var tenantAccessor = ResolvedTenant.Accessor();

            var configService = new Mock<IConnectorConfigurationService>();
            configService
                .Setup(c => c.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string>());

            var resolver = new ConnectorServerResolver<MyFitnessPalConnectorConfiguration>(null, null, null);
            var http = new HttpClient(handler);

            TokenProvider = new MyFitnessPalAuthTokenProvider(
                http,
                new ConnectorTokenCache(TimeProvider.System),
                resolver,
                tenantAccessor,
                NullLogger<MyFitnessPalAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);

            Service = new MyFitnessPalConnectorService(
                http,
                resolver,
                NullLogger<MyFitnessPalConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                TokenProvider,
                configService.Object, timeProvider: TimeProvider.System);
        }
    }

    /// <summary>
    /// Serves the token endpoint and, with <paramref name="graphStatus"/>, a single-page GraphQL diary
    /// holding one entry for <paramref name="entryDate"/>, then answers the legacy per-day diary with
    /// <paramref name="diaryStatus"/>.
    /// </summary>
    private sealed class MfpStubHandler(
        DateOnly entryDate, HttpStatusCode diaryStatus, string carbs = "15", HttpStatusCode graphStatus = HttpStatusCode.OK)
        : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        internal int DiaryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var url = request.RequestUri!.ToString();

            if (url.Contains(MyFitnessPalConstants.Endpoints.Token, StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, """
                    {"access_token":"access-1","refresh_token":"refresh-1","expires_in":2592000,"user_id":"user-1"}
                    """));

            if (url.Contains(MyFitnessPalConstants.Endpoints.GraphQl, StringComparison.Ordinal))
                return Task.FromResult(Json(graphStatus, DiaryPage()));

            if (url.Contains(MyFitnessPalConstants.Endpoints.Diary, StringComparison.Ordinal))
            {
                DiaryRequests++;
                return Task.FromResult(Json(diaryStatus, "{}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private string DiaryPage() => $$"""
            {
              "data": { "batchSync": { "foodDiaryEntries": {
                "edges": [ {
                  "node": {
                    "__typename": "ActiveFoodDiaryEntry",
                    "id": "entry-1",
                    "date": "{{entryDate:yyyy-MM-dd}}",
                    "consumedAt": "{{entryDate:yyyy-MM-dd}}T08:30:00Z",
                    "quantity": 1,
                    "servingSize": { "amount": 1, "nutritionMultiplier": 1, "isFraction": false, "unit": "slice" },
                    "food": { "__typename": "IndividualFood", "id": "food-1", "description": "Wholemeal Bread" },
                    "consumedNutrientSet": { "calories": 90, "protein": 4, "totalCarbohydrates": {{carbs}}, "fat": 1 }
                  },
                  "syncEdgeInfo": { "operation": "UPSERT" }
                } ],
                "pageInfo": { "hasPreviousPage": false, "hasNextPage": false }
              } } }
            }
            """;

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
