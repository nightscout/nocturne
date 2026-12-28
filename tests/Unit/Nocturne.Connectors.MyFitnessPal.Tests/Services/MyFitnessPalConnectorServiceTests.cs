using Nocturne.Core.Models.Connectors;
using System.Globalization;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Outbound;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

public class MyFitnessPalConnectorServiceTests
{
    /// <summary>
    /// A rejected food publish reports the shared per-type failure string and a count of 0 for its type, so
    /// the tenant's sync card shows which type failed rather than a connector-specific phrasing the rest
    /// of the platform does not use.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenFoodPublishIsRejected_ReportsTheSharedFailure()
    {
        var fixture = new ServiceFixture(new MyFitnessPalFakeHandler(), publishSucceeds: false);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse("a food batch that never reached the tenant is not a successful sync");
        result.Errors.Should().Contain("Food publish failed");
        result.ItemsSynced[SyncDataType.Food].Should().Be(0);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheGraphQlRequestIsRefused_LogsAtMost500CharactersOfTheBodyWithoutHalfAPair()
    {
        var logger = new ListLogger<MyFitnessPalConnectorService>();
        var handler = new MyFitnessPalFakeHandler { GraphQlRefusalBody = new string('b', 499) + "\U0001F600" + new string('x', 100) };
        var fixture = new ServiceFixture(handler, publishSucceeds: true, logger: logger);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        logger.Properties.Select(p => p.GetValueOrDefault("ResponseBody")).OfType<string>()
            .Should().ContainSingle().Which.Should().Be(new string('b', 499));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.BadRequest, ConnectorSyncReason.FetchFailed)]
    public async Task SyncDataAsync_WhenTheDiaryPageIsRefused_NamesItsCause(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        var handler = new MyFitnessPalFakeHandler { GraphQlRefusalBody = "{}", GraphQlRefusalStatus = status };
        var fixture = new ServiceFixture(handler, publishSucceeds: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
    }

    /// <summary>
    /// A diary request Nocturne did not send fails the run with its reason. The day's entries still
    /// import, without their meal names.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheDiaryRequestIsRefused_SendsItOnceAndReportsTheRefusal()
    {
        const string refusal = "Nocturne did not send a request. The 'mfp-user-id' header of the request has a character that Nocturne cannot send.";
        var handler = new MyFitnessPalFakeHandler { DiaryRefusal = refusal };
        var fixture = new ServiceFixture(handler, publishSucceeds: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        handler.DiaryRequests.Should().Be(1);
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(refusal);
        fixture.Published.Should().ContainSingle().Which.Should().ContainSingle();
    }

    /// <summary>
    /// An empty diary window records an explicit zero: the tenant's sync card renders a badge per
    /// key, so a missing key reads as "never checked" rather than "checked, found nothing".
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheDiaryWindowIsEmpty_RecordsAnExplicitZero()
    {
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler { HasDiaryEntry = false }, publishSucceeds: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.Secrets.Saved.Should().ContainSingle().Which.Should().ContainKeys("refreshToken", "userId");
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Food] = 0,
        });
    }

    /// <summary>
    /// The food diary has no stored record to resume from, so every scheduled run reads the diary's
    /// own lookback window, the second as the first, and nothing older.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_EachRunReadsOnlyTheLookbackWindow()
    {
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler { OlderEntryDaysAgo = 30 }, publishSucceeds: true);

        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();
        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();

        fixture.Published.Should().HaveCount(2)
            .And.OnlyContain(run => run.Count == 1, "the entry thirty days back is outside the seven-day lookback");
    }

    [Fact]
    public async Task SyncDataAsync_WhenPersistingTheConnectorStateTimesOut_StillSucceeds()
    {
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler(),
            publishSucceeds: true,
            onSaveSecrets: _ => throw new TaskCanceledException("The secrets store timed out."));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue("state that could not be saved is retried next run and costs no data");
    }

    [Fact]
    public async Task SyncDataAsync_WhenAPasswordIsSavedDuringTheSignIn_KeepsItAndStillReadsTheDiary()
    {
        var saved = new Dictionary<string, string> { ["password"] = "new-password" };
        var fixture = new ServiceFixture(new MyFitnessPalFakeHandler(), publishSucceeds: true);
        fixture.Secrets.Current = saved;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.Published.Should().ContainSingle();
        fixture.Secrets.Current.Should().BeSameAs(saved);
        fixture.TokenProvider.IsTokenExpired.Should().BeTrue("the next run signs in with what is stored");
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheSecretsStoreIsDownWhilePersistingTheConnectorState_StillSucceeds()
    {
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler(),
            publishSucceeds: true,
            onSaveSecrets: _ => throw new ConnectorStoreUnavailableException(
                "The database is down.", new InvalidOperationException("save failed")));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue("a refresh token that could not be saved is minted again next run and costs no data");
    }

    [Fact]
    public async Task SyncDataAsync_WhenPersistingTheConnectorStateFailsWithADefect_Propagates()
    {
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler(),
            publishSucceeds: true,
            onSaveSecrets: _ => throw new InvalidOperationException("Secret encryption is not configured."));

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheCallerCancelsWhilePersistingTheConnectorState_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new ServiceFixture(
            new MyFitnessPalFakeHandler(),
            publishSucceeds: true,
            onSaveSecrets: token =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            });

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Wires the connector service and a real token provider onto one fake handler.</summary>
    private sealed class ServiceFixture
    {
        internal MyFitnessPalConnectorService Service { get; }
        internal MyFitnessPalConnectorConfiguration Config { get; }
        internal List<List<ConnectorFoodEntryImport>> Published { get; }
        internal ConnectorSecretStore Secrets { get; }
        internal MyFitnessPalAuthTokenProvider TokenProvider { get; }

        internal ServiceFixture(
            MyFitnessPalFakeHandler handler,
            bool publishSucceeds,
            Action<CancellationToken>? onSaveSecrets = null,
            ILogger<MyFitnessPalConnectorService>? logger = null)
        {
            Published = [];
            Config = new MyFitnessPalConnectorConfiguration
            {
                Username = "user@example.com",
                Password = "secret",
            };

            var tenantAccessor = ResolvedTenant.Accessor();

            var serverResolver = new ConnectorServerResolver<MyFitnessPalConnectorConfiguration>(
                null, null, null);

            TokenProvider = new MyFitnessPalAuthTokenProvider(
                new HttpClient(handler),
                new ConnectorTokenCache(TimeProvider.System),
                serverResolver,
                tenantAccessor,
                NullLogger<MyFitnessPalAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);

            Secrets = new ConnectorSecretStore([]) { OnRuntimeSave = onSaveSecrets };
            Secrets.ReadInto(Config);

            var metadata = new Mock<IMetadataPublisher>();
            metadata.Setup(p => p.GetFoodEntriesByIdAsync(
                    It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            metadata
                .Setup(p => p.PublishConnectorFoodEntriesAsync(
                    It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(),
                    It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<ConnectorFoodEntryImport>, string, WriteOrigin, CancellationToken>(
                    (imports, _, _, _) => Published.Add(imports.ToList()))
                .ReturnsAsync(publishSucceeds ? new List<ConnectorFoodEntry>() : null);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);

            Service = new MyFitnessPalConnectorService(
                new HttpClient(handler),
                serverResolver,
                logger ?? NullLogger<MyFitnessPalConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                TokenProvider,
                Secrets.Service,
                TimeProvider.System,
                publisher.Object);
        }
    }

    /// <summary>
    /// Serves the OAuth token endpoint and one page of the GraphQL food diary. The legacy per-day
    /// diary is left to 404, which costs the day its meal names and nothing else.
    /// </summary>
    private sealed class MyFitnessPalFakeHandler : HttpMessageHandler
    {
        private static readonly string Today =
            DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        internal bool HasDiaryEntry { get; init; } = true;

        /// <summary>How many days before today a second entry is dated, or none.</summary>
        internal int? OlderEntryDaysAgo { get; init; }

        /// <summary>The message a diary request is refused with, or none.</summary>
        internal string? DiaryRefusal { get; init; }

        /// <summary>The body the GraphQL endpoint refuses a request with, or none.</summary>
        internal string? GraphQlRefusalBody { get; init; }

        internal HttpStatusCode GraphQlRefusalStatus { get; init; } = HttpStatusCode.BadRequest;

        internal int DiaryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path == MyFitnessPalConstants.Endpoints.Diary)
            {
                DiaryRequests++;
                if (DiaryRefusal is { } refusal)
                    throw new OutboundRefusedException(refusal, isFinal: true);
            }

            if (path == MyFitnessPalConstants.Endpoints.Token)
                return Task.FromResult(Json(
                    """{"access_token":"token","refresh_token":"refresh","expires_in":3600,"user_id":"u1"}"""));

            if (path == MyFitnessPalConstants.Endpoints.GraphQl && GraphQlRefusalBody is { } refusalBody)
                return Task.FromResult(new HttpResponseMessage(GraphQlRefusalStatus) { Content = new StringContent(refusalBody) });

            if (path == MyFitnessPalConstants.Endpoints.GraphQl)
                return Task.FromResult(Json(DiaryPage()));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private string DiaryPage()
        {
            var edges = HasDiaryEntry
                ? $$"""
                    {
                      "node": {
                        "__typename": "ActiveFoodDiaryEntry",
                        "id": "entry-1",
                        "date": "{{Today}}",
                        "consumedAt": "12:00:00",
                        "quantity": 1,
                        "consumedNutrientSet": { "totalCarbohydrates": 15 }
                      },
                      "syncEdgeInfo": { "operation": "UPSERT" }
                    }
                    """
                : "";

            if (OlderEntryDaysAgo is { } daysAgo)
            {
                var date = DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                edges += (edges.Length > 0 ? "," : "") + $$"""
                    {
                      "node": {
                        "__typename": "ActiveFoodDiaryEntry",
                        "id": "entry-old",
                        "date": "{{date}}",
                        "consumedAt": "12:00:00",
                        "quantity": 1,
                        "consumedNutrientSet": { "totalCarbohydrates": 15 }
                      },
                      "syncEdgeInfo": { "operation": "UPSERT" }
                    }
                    """;
            }

            return $$"""
                {
                  "data": {
                    "batchSync": {
                      "foodDiaryEntries": {
                        "edges": [{{edges}}],
                        "pageInfo": { "hasPreviousPage": false }
                      }
                    }
                  }
                }
                """;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
