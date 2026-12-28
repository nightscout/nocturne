using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

public class MyFitnessPalClockTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Token_ExpiresFiveMinutesBeforeItsLifetimeEnds()
    {
        var clock = new FakeTimeProvider(Now);
        var fixture = new Fixture(clock, []);

        await fixture.TokenProvider.GetValidTokenAsync(fixture.Config, CancellationToken.None);

        fixture.TokenProvider.TokenExpiresAt.Should().Be(Now.UtcDateTime.AddMinutes(115));
        clock.Advance(TimeSpan.FromMinutes(115) - TimeSpan.FromSeconds(1));
        fixture.TokenProvider.IsTokenExpired.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(2));
        fixture.TokenProvider.IsTokenExpired.Should().BeTrue();
    }

    [Fact]
    public async Task Sync_ImportsOnlyEntriesBetweenTheLookbackStartAndOneDayAhead()
    {
        var fixture = new Fixture(new FakeTimeProvider(Now),
        [
            ("before-window", "2026-07-12"),
            ("lookback-day", "2026-07-14"),
            ("later-today", "2026-07-20"),
            ("more-than-a-day-ahead", "2026-07-21"),
        ]);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        fixture.Imported.Select(e => e.ExternalEntryId).Should()
            .BeEquivalentTo("lookback-day", "later-today");
    }

    /// <summary>An open request is the scheduled catch-up, so it reads what the next poll reads.</summary>
    [Fact]
    public async Task Sync_OfAnOpenRequest_ImportsWhatTheScheduledPollImports()
    {
        IReadOnlyList<(string, string)> diary =
        [
            ("before-window", "2026-07-12"),
            ("lookback-day", "2026-07-14"),
            ("later-today", "2026-07-20"),
        ];
        var open = new Fixture(new FakeTimeProvider(Now), diary);
        var scheduled = new Fixture(new FakeTimeProvider(Now), diary);

        await open.Service.SyncDataAsync(new SyncRequest(), open.Config, CancellationToken.None);
        await scheduled.Service.SyncDataAsync(scheduled.Config, CancellationToken.None);

        scheduled.Imported.Select(e => e.ExternalEntryId).Should().BeEquivalentTo("lookback-day", "later-today");
        open.Imported.Select(e => e.ExternalEntryId).Should()
            .BeEquivalentTo(scheduled.Imported.Select(e => e.ExternalEntryId));
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task Sync_OfAWindowWithNoLowerBound_ImportsTheWholeDiaryUpToItsEnd(string shape)
    {
        var fixture = new Fixture(new FakeTimeProvider(Now),
        [
            ("years-back", "2019-03-01"),
            ("lookback-day", "2026-07-14"),
        ]);
        fixture.State.Resume[MyFitnessPalConstants.FullWalkStamp] = Now.UtcDateTime;

        await fixture.Service.SyncDataAsync(
            NoLowerBound.Request(shape, Now.UtcDateTime, [SyncDataType.Food]), fixture.Config, CancellationToken.None);

        fixture.Imported.Select(e => e.ExternalEntryId).Should()
            .BeEquivalentTo("years-back", "lookback-day");
        fixture.Imported.Single(e => e.ExternalEntryId == "years-back").MealName.Should().BeNull(
            "a day past the naming budget arrives unnamed, which keeps the name already stored");
    }

    [Fact]
    public async Task Sync_StampsTheFullWalkAtTheClockInstant()
    {
        var fixture = new Fixture(new FakeTimeProvider(Now), [("lookback-day", "2026-07-14")]);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        fixture.State.Resume[MyFitnessPalConstants.FullWalkStamp].Should().Be(Now.UtcDateTime);
    }

    internal sealed class Fixture
    {
        internal MyFitnessPalAuthTokenProvider TokenProvider { get; }
        internal MyFitnessPalConnectorService Service { get; }
        internal MyFitnessPalConnectorConfiguration Config { get; } = new()
        {
            Username = "user@example.com",
            Password = "secret",
            LookbackDays = 7,
        };

        internal List<ConnectorFoodEntryImport> Imported { get; } = [];

        internal InMemoryConnectorStateStore State { get; }

        internal ListLogger<MyFitnessPalConnectorService> Logger { get; } = new();

        internal Mock<IConnectorConfigurationService> ConfigService { get; } = new();

        /// <param name="publisher">
        ///     The publisher the service writes to; when null, one that records the imports in
        ///     <see cref="Imported"/> and keeps state in a fresh <see cref="State"/>.
        /// </param>
        /// <param name="source">MyFitnessPal's answers; when null, a <see cref="DiaryHandler"/> over <paramref name="entries"/>.</param>
        internal Fixture(
            TimeProvider clock,
            IReadOnlyList<(string Id, string Date)> entries,
            IConnectorPublisher? publisher = null,
            HttpMessageHandler? source = null,
            ITherapySettingsResolver? therapySettings = null,
            ITimezoneTimelineService? timezoneTimeline = null)
        {
            var http = new HttpClient(source ?? new DiaryHandler(entries));
            var tenant = ResolvedTenant.Accessor();
            var resolver = new ConnectorServerResolver<MyFitnessPalConnectorConfiguration>(null, null, null);

            TokenProvider = new MyFitnessPalAuthTokenProvider(
                http,
                new ConnectorTokenCache(clock),
                resolver,
                tenant,
                NullLogger<MyFitnessPalAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                clock);

            var configService = ConfigService;
            configService
                .Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string>());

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
                .Callback((IEnumerable<ConnectorFoodEntryImport> batch, string _, WriteOrigin _, CancellationToken _) =>
                    Imported.AddRange(batch))
                .ReturnsAsync(new List<ConnectorFoodEntry>());
            metadata
                .Setup(p => p.FindMissingConnectorFoodEntriesAsync(
                    It.IsAny<IEnumerable<string>>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            State = publisher?.State as InMemoryConnectorStateStore ?? new InMemoryConnectorStateStore();
            var recording = new Mock<IConnectorPublisher>();
            recording.Setup(p => p.IsAvailable).Returns(true);
            recording.Setup(p => p.Metadata).Returns(metadata.Object);
            recording.Setup(p => p.State).Returns(State);

            Service = new MyFitnessPalConnectorService(
                http,
                resolver,
                Logger,
                Mock.Of<IRetryDelayStrategy>(),
                TokenProvider,
                configService.Object,
                clock,
                publisher ?? recording.Object,
                therapySettings,
                timezoneTimeline);
        }
    }

    /// <param name="tokenAnswer">The token endpoint's status and body; when null, a token for user <c>u1</c>.</param>
    internal sealed class DiaryHandler(
        IReadOnlyList<(string Id, string Date)> entries,
        (HttpStatusCode Status, string Body)? tokenAnswer = null) : HttpMessageHandler
    {
        /// <summary>The days whose meal names were asked for.</summary>
        internal List<string> NamedDays { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path == MyFitnessPalConstants.Endpoints.Token)
                return Task.FromResult(tokenAnswer is { } answer
                    ? Json(answer.Body, answer.Status)
                    : Json("""{"access_token":"token","refresh_token":"refresh","expires_in":7200,"user_id":"u1"}"""));

            if (path == MyFitnessPalConstants.Endpoints.GraphQl)
                return Task.FromResult(Json(DiaryPage()));

            const string day = "?entry_date=";
            if (path == MyFitnessPalConstants.Endpoints.Diary && request.RequestUri.Query.StartsWith(day, StringComparison.Ordinal))
                NamedDays.Add(request.RequestUri.Query[day.Length..]);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private string DiaryPage()
        {
            var edges = string.Join(",", entries.Select(e => $$"""
                {
                  "node": {
                    "__typename": "ActiveFoodDiaryEntry",
                    "id": "{{e.Id}}",
                    "date": "{{e.Date}}",
                    "consumedAt": "12:00:00",
                    "quantity": 1,
                    "consumedNutrientSet": { "totalCarbohydrates": 15 }
                  },
                  "syncEdgeInfo": { "operation": "UPSERT" }
                }
                """));

            return "{\"data\":{\"batchSync\":{\"foodDiaryEntries\":{\"edges\":[" + edges
                + "],\"pageInfo\":{\"hasPreviousPage\":false}}}}}";
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
