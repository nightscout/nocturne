using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
///     A first sync, and a sync a caller bounded, reads every profile document the site holds; a
///     scheduled sync after that reads the newest few (<see cref="NightscoutProfileHistory"/>).
/// </summary>
public class NightscoutProfileHistoryTests
{
    private static readonly DateTime HistoryStart = new(2022, 10, 16, 0, 0, 0, DateTimeKind.Utc);

    private static readonly NightscoutConnectorConfiguration Config =
        new() { Url = "https://nscout.example.com/", ApiSecret = "secret" };

    private static SyncRequest CatchUp => new() { DataTypes = [SyncDataType.Profiles] };

    [Fact]
    public async Task A_first_sync_reads_every_profile_document_the_site_holds_not_only_the_newest_ten()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();

        var result = await SyncAsync(site, publisher, CatchUp);

        result.Success.Should().BeTrue(result.Message);
        publisher.Offered.Should().ContainKey("Profile")
            .WhoseValue.Should().Be(40, "the oldest profile documents are history the user asked to keep");
    }

    [Fact]
    public async Task A_history_longer_than_a_page_is_read_in_pages_with_each_document_once()
    {
        var history = LegacyNightscoutProfiles.History(250, HistoryStart).ToList();
        // Three documents share the startDate the first page break falls on.
        var tie = history[^NightscoutProfileHistory.PageSize].StartDate;
        history[^(NightscoutProfileHistory.PageSize + 1)] = (history[^(NightscoutProfileHistory.PageSize + 1)].Id, tie);
        history[^(NightscoutProfileHistory.PageSize - 1)] = (history[^(NightscoutProfileHistory.PageSize - 1)].Id, tie);
        var site = new LegacyNightscoutProfiles(history);
        var publisher = new StoringConnectorPublisher();

        await SyncAsync(site, publisher, CatchUp);

        publisher.Offered["Profile"].Should().Be(250);
        site.Requests.Where(r => r.StartsWith("/api/v1/profiles.json", StringComparison.Ordinal))
            .Should().HaveCountGreaterThan(2)
            .And.AllSatisfy(r => r.Should().Contain($"count={NightscoutProfileHistory.PageSize}"));
    }

    [Fact]
    public async Task A_site_without_the_profiles_route_is_read_whole_through_profile_with_a_count()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart), servesProfilesRoute: false);
        var publisher = new StoringConnectorPublisher();

        var result = await SyncAsync(site, publisher, CatchUp);

        result.Success.Should().BeTrue(result.Message);
        publisher.Offered["Profile"].Should().Be(40);
        site.Requests.Should().Contain("/" + NightscoutProfileHistory.UnpagedPath);
    }

    [Fact]
    public async Task A_site_that_refuses_the_profiles_route_is_read_whole_through_profile_with_a_count()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();
        var refusesPages = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath == "/api/v1/profiles.json"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                : site.Answer(uri),
        };

        var result = await NewService(refusesPages, publisher).SyncDataAsync(CatchUp, Config, CancellationToken.None);

        result.Success.Should().BeTrue(result.Message);
        publisher.Offered["Profile"].Should().Be(40);
    }

    /// <summary>Its pages all start at the same date, so the next page is the one just read.</summary>
    [Fact]
    public async Task The_read_of_a_history_with_more_documents_of_one_date_than_a_page_ends()
    {
        var date = LegacyNightscoutProfiles.Iso(HistoryStart);
        var site = new LegacyNightscoutProfiles([.. Enumerable.Range(0, NightscoutProfileHistory.PageSize + 1).Select(i => ($"{i:x24}", date))]);
        const int limit = 20;
        var endsAnEndlessRead = new RecordingHttpMessageHandler
        {
            Respond = uri => site.Requests.Count < limit
                ? site.Answer(uri)
                : new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden),
        };

        await NewService(endsAnEndlessRead, new StoringConnectorPublisher()).SyncDataAsync(CatchUp, Config, CancellationToken.None);

        site.Requests.Should().HaveCountLessThan(limit);
    }

    [Fact]
    public async Task A_scheduled_sync_after_the_history_was_read_reads_only_the_newest_documents()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();
        await SyncAsync(site, publisher, CatchUp);
        site.Requests.Clear();

        await SyncAsync(site, publisher, CatchUp);

        publisher.Offered["Profile"].Should().Be(40 + 10);
        site.Requests.Where(r => r.Contains("/api/v1/profile", StringComparison.Ordinal))
            .Should().Equal("/" + NightscoutProfileHistory.LatestPath);
    }

    [Fact]
    public async Task A_sync_a_caller_bounded_reads_the_whole_history_again()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();
        await SyncAsync(site, publisher, CatchUp);

        await SyncAsync(site, publisher, new SyncRequest
        {
            From = HistoryStart,
            To = HistoryStart.AddYears(2),
            DataTypes = [SyncDataType.Profiles],
        });

        publisher.Offered["Profile"].Should().Be(40 + 40);
    }

    [Fact]
    public async Task A_history_read_that_fails_is_tried_again_on_the_next_sync()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();
        var refusesProfiles = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath.Contains("/api/v1/profile", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                : site.Answer(uri),
        };
        var refused = await NewService(refusesProfiles, publisher).SyncDataAsync(CatchUp, Config, CancellationToken.None);
        refused.Success.Should().BeFalse("a read the site refused is not an answer of no profiles");
        refused.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
        refused.ItemsSynced.Should().BeEmpty();
        publisher.Offered.Should().NotContainKey("Profile");

        await SyncAsync(site, publisher, CatchUp);

        publisher.Offered["Profile"].Should().Be(40, "a read that served nothing does not count as the history read");
    }

    /// <summary>A site can answer 404 for a while, as when it is deployed again.</summary>
    [Fact]
    public async Task A_history_the_site_had_no_route_for_is_read_whole_once_it_has_one()
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var publisher = new StoringConnectorPublisher();
        var hasNoRoute = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath.Contains("/api/v1/profile", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : site.Answer(uri),
        };
        await NewService(hasNoRoute, publisher).SyncDataAsync(CatchUp, Config, CancellationToken.None);

        await SyncAsync(site, publisher, CatchUp);

        publisher.Offered["Profile"].Should().Be(40);
    }

    /// <summary>A reset forgets that the history was read, so a refusal in it leaves the whole history to read as well.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_history_the_store_refused_is_read_whole_by_the_next_sync(bool inAReset)
    {
        var site = new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(40, HistoryStart));
        var offered = new List<int>();
        var refuses = false;
        var publisher = PublisherOf(profiles =>
        {
            offered.Add(profiles.Count);
            return !refuses;
        });
        if (inAReset)
            await SyncAsync(site, publisher, CatchUp);

        refuses = true;
        var refused = await SyncAsync(site, publisher,
            inAReset ? SyncRequest.Reset(HistoryStart, HistoryStart.AddYears(2), [SyncDataType.Profiles]) : CatchUp);
        refused.Success.Should().BeFalse();
        offered.Clear();
        refuses = false;
        await SyncAsync(site, publisher, CatchUp);

        offered.Should().Equal(40);
    }

    /// <summary>
    /// A site can lack a route. It then answers 404, which is no failure. Every other failed read of a
    /// collection fails the run, after the history of a site was read as well as before.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Profiles, false, System.Net.HttpStatusCode.NotFound, true)]
    [InlineData(SyncDataType.Profiles, true, System.Net.HttpStatusCode.NotFound, true)]
    [InlineData(SyncDataType.Food, false, System.Net.HttpStatusCode.NotFound, true)]
    [InlineData(SyncDataType.Profiles, false, System.Net.HttpStatusCode.BadRequest, false)]
    [InlineData(SyncDataType.Profiles, true, System.Net.HttpStatusCode.BadRequest, false)]
    [InlineData(SyncDataType.Food, false, System.Net.HttpStatusCode.BadRequest, false)]
    public async Task A_collection_read_whole_fails_the_run_unless_the_site_lacks_its_route(
        SyncDataType type, bool historyRead, System.Net.HttpStatusCode status, bool succeeds)
    {
        var state = new InMemoryConnectorStateStore();
        var publisher = new StoringConnectorPublisher(state);
        var request = new SyncRequest { DataTypes = [type] };
        if (historyRead)
            await SyncAsync(new LegacyNightscoutProfiles(LegacyNightscoutProfiles.History(2, HistoryStart)), publisher, request);
        var handler = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath.Contains("/api/v1/profile", StringComparison.Ordinal)
                             || uri.AbsolutePath.Contains("/api/v1/food", StringComparison.Ordinal)
                ? new HttpResponseMessage(status)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") },
        };

        var result = await NewService(handler, publisher).SyncDataAsync(request, Config, CancellationToken.None);

        result.Success.Should().Be(succeeds, string.Join("; ", result.Errors));
        if (succeeds)
            result.ItemsSynced.Should().Contain(type, 0);
        else
            result.ItemsSynced.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_document_is_published_whole_with_every_store_and_one_that_cannot_be_read_is_counted()
    {
        var handler = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath.Contains("/api/v1/profile", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        [{"_id":"5f8d0c1e8a7b4c3d9e5f0001","defaultProfile":"Weekday","startDate":"2026-01-01T00:00:00.000Z",
                          "mills":1767225600000,"units":"mg/dl",
                          "store":{"Weekday":{"dia":4,"basal":[{"time":"00:00","value":1.0,"timeAsSeconds":0}]},
                                   "Weekend":{"dia":5,"basal":[{"time":"00:00","value":0.8,"timeAsSeconds":0}]},
                                   "Sick":{"dia":6,"basal":[{"time":"00:00","value":1.2,"timeAsSeconds":0}]}}},
                         {"_id":"5f8d0c1e8a7b4c3d9e5f0002","startDate":"2025-12-01T00:00:00.000Z","store":"synthetic text"}]
                        """,
                        System.Text.Encoding.UTF8,
                        "application/json"),
                }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") },
        };
        var published = new List<Profile>();
        var publisher = PublisherOf(profiles =>
        {
            published.AddRange(profiles);
            return true;
        });

        var result = await NewService(handler, publisher).SyncDataAsync(CatchUp, Config, CancellationToken.None);

        result.Success.Should().BeTrue(result.Message);
        result.ItemsUnreadable.Should().Be(1);
        var profile = published.Should().ContainSingle().Subject;
        profile.Id.Should().Be("5f8d0c1e8a7b4c3d9e5f0001");
        profile.Store.Keys.Should().BeEquivalentTo("Weekday", "Weekend", "Sick");
        profile.Store.Values.Should().AllSatisfy(store => store.Basal.Should().ContainSingle());
    }

    /// <summary>A publisher that answers each batch of profiles with whether <paramref name="takes"/> it.</summary>
    private static IConnectorPublisher PublisherOf(Func<IReadOnlyList<Profile>, bool> takes)
    {
        var metadata = new Mock<IMetadataPublisher>();
        metadata
            .Setup(m => m.PublishProfilesAsync(
                It.IsAny<IEnumerable<Profile>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> batch, string _, WriteOrigin _, CancellationToken _) => takes([.. batch]));
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(metadata.Object);
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        return publisher.Object;
    }

    private static Task<SyncResult> SyncAsync(LegacyNightscoutProfiles site, IConnectorPublisher publisher, SyncRequest request) =>
        NewService(new RecordingHttpMessageHandler { Respond = site.Answer }, publisher)
            .SyncDataAsync(request, Config, CancellationToken.None);

    private static NightscoutConnectorService NewService(HttpMessageHandler handler, IConnectorPublisher publisher)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        return new NightscoutConnectorService(
            new HttpClient(handler),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new NightscoutLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher);
    }
}
