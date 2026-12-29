using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_history_that_pages_do_not_reach_the_end_of_is_read_whole(bool oneDate)
    {
        var history = LegacyNightscoutProfiles.History(150, HistoryStart).ToList();
        if (oneDate)
            history = [.. history.Select(d => (d.Id, history[0].StartDate))];
        var site = new LegacyNightscoutProfiles(history, ignoresFilter: !oneDate);
        var publisher = new StoringConnectorPublisher();

        (await SyncAsync(site, publisher, CatchUp)).Success.Should().BeTrue();

        publisher.Offered["Profile"].Should().Be(150);
        site.Requests.Where(r => r.StartsWith("/api/v1/profiles.json", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    private static System.Text.Json.JsonElement Document(int id, string? startDate = "2024-01-01T00:00:00.000Z", bool named = true) =>
        System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string?>
        {
            [named ? "_id" : "name"] = $"{id:x24}",
            ["startDate"] = startDate,
        });

    /// <summary>A full page with no date to go on from, and documents without an id, which are never known as read before.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("2024-01-01T00:00:00.000Z", false)]
    public async Task A_full_page_that_gives_no_next_page_is_followed_by_the_read_without_pages(string? startDate, bool named)
    {
        System.Text.Json.JsonElement[] all = [.. Enumerable.Range(0, 130).Select(i => Document(i, startDate, named))];

        var read = await NightscoutProfileHistory.ReadAllAsync(
            (path, _) => Task.FromResult<System.Text.Json.JsonElement[]?>(
                path == NightscoutProfileHistory.UnpagedPath ? all : all[..NightscoutProfileHistory.PageSize]),
            CancellationToken.None);

        read!.Documents.Should().HaveCount(130);
    }

    [Fact]
    public async Task A_page_that_is_not_served_loses_none_of_those_before_it()
    {
        var pages = 0;
        var read = await NightscoutProfileHistory.ReadAllAsync(
            (path, _) => path == NightscoutProfileHistory.UnpagedPath
                ? throw new HttpRequestException("no")
                : Task.FromResult<System.Text.Json.JsonElement[]?>(pages++ == 0
                    ? [.. Enumerable.Range(0, NightscoutProfileHistory.PageSize).Select(i => Document(i, "2024-01-02T00:00:00.000Z"))]
                    : null),
            CancellationToken.None);

        read!.Documents.Should().HaveCount(NightscoutProfileHistory.PageSize);
        read.Cut.Should().BeOfType<HttpRequestException>();
    }

    /// <summary>A site can limit the read without pages, or not have it, so what the pages brought is kept.</summary>
    [Theory]
    [InlineData(null, 100)]
    [InlineData(10, 110)]
    public async Task Documents_the_pages_brought_stay_beside_what_the_read_without_pages_brings(int? unpaged, int expected)
    {
        System.Text.Json.JsonElement[] page = [.. Enumerable.Range(0, NightscoutProfileHistory.PageSize).Select(i => Document(i))];
        System.Text.Json.JsonElement[]? whole = unpaged is { } count ? [.. Enumerable.Range(1000, count).Select(i => Document(i)), page[0]] : null;

        var read = await NightscoutProfileHistory.ReadAllAsync(
            (path, _) => Task.FromResult(path == NightscoutProfileHistory.UnpagedPath ? whole : page), CancellationToken.None);

        read!.Documents.Select(d => d.GetProperty("_id").GetString()).Should().OnlyHaveUniqueItems().And.HaveCount(expected);
    }

    [Fact]
    public async Task A_page_no_older_than_the_last_ends_the_read()
    {
        var read = await ReadPagesAsync((page, i) => ($"{page}-{i}", "2026-01-01T00:00:00.000Z", ""));

        read.Pages.Should().Be(3, "two pages show the same bound, then the read without pages follows");
        read.CutAt.Should().BeNull();
    }

    [Fact]
    public async Task A_history_ends_at_the_most_documents_a_read_keeps()
    {
        var read = await ReadPagesAsync((page, i) => ($"{page}-{i}", LegacyNightscoutProfiles.Iso(HistoryStart.AddMinutes(-page)), ""));

        read.Documents.Should().HaveCount(NightscoutProfileHistory.UnpagedCount);
        read.Documents[0].GetProperty("_id").GetString().Should().Be("0-0", "the newest are the ones kept");
        read.CutAt.Should().Be(NightscoutProfileHistory.UnpagedCount);
    }

    [Fact]
    public async Task A_history_ends_at_the_most_text_a_read_keeps()
    {
        var name = new string('a', 1024 * 1024);

        var read = await ReadPagesAsync((page, i) => ($"{page}-{i}", LegacyNightscoutProfiles.Iso(HistoryStart.AddMinutes(-page)), i == 0 ? name : ""), repeatFirst: true);

        read.Pages.Should().Be((int)(NightscoutProfileHistory.MaxBytes / (name.Length * NightscoutProfileHistory.PageSize)) + 1);
    }

    /// <summary>
    ///     Reads a site whose every page is full. With <paramref name="repeatFirst"/> each document of a page is its
    ///     first one without an id, so a page counts as long without holding the memory.
    /// </summary>
    private static async Task<(IReadOnlyList<JsonElement> Documents, int Pages, int? CutAt)> ReadPagesAsync(
        Func<int, int, (string Id, string StartDate, string Name)> document, bool repeatFirst = false)
    {
        var pages = 0;
        int? cutAt = null;
        var documents = await NightscoutProfileHistory.ReadAllAsync((_, _) =>
        {
            var page = pages++;
            pages.Should().BeLessThan(200, "the read has to end by itself");
            JsonElement Of(int i)
            {
                var (id, startDate, name) = document(page, i);
                return JsonSerializer.SerializeToElement(new { _id = repeatFirst ? null : id, startDate, defaultProfile = name });
            }

            return Task.FromResult<JsonElement[]?>(repeatFirst
                ? [.. Enumerable.Repeat(Of(0), NightscoutProfileHistory.PageSize)]
                : [.. Enumerable.Range(0, NightscoutProfileHistory.PageSize).Select(Of)]);
        }, CancellationToken.None, count => cutAt = count);

        return (documents!.Documents, pages, cutAt);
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

    /// <summary>The site fails to serve its whole history at once. Asking for it at every sync would not help it.</summary>
    [Fact]
    public async Task A_read_without_pages_that_fails_keeps_what_the_pages_brought_and_is_made_again_later()
    {
        var history = LegacyNightscoutProfiles.History(150, HistoryStart).ToList();
        var site = new LegacyNightscoutProfiles([.. history.Select(d => (d.Id, history[0].StartDate))]);
        var publisher = new StoringConnectorPublisher();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var lookups = new RecordLookups();
        var fails = true;
        async Task<int> OfferedAsync()
        {
            var before = publisher.Offered.GetValueOrDefault("Profile");
            var handler = new RecordingHttpMessageHandler
            {
                Respond = uri => fails && uri.PathAndQuery == "/" + NightscoutProfileHistory.UnpagedPath
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.GatewayTimeout)
                    : site.Answer(uri),
            };
            (await NewService(handler, publisher, lookups, clock).SyncDataAsync(CatchUp, Config, CancellationToken.None))
                .Success.Should().BeTrue();
            return publisher.Offered["Profile"] - before;
        }

        (await OfferedAsync()).Should().Be(100);
        clock.Advance(TimeSpan.FromHours(1));
        (await OfferedAsync()).Should().Be(10, "the newest are still read");
        fails = false;
        clock.Advance(TimeSpan.FromHours(6));
        (await OfferedAsync()).Should().Be(150);
        clock.Advance(TimeSpan.FromHours(7));
        (await OfferedAsync()).Should().Be(10);
    }

    private static Task<SyncResult> SyncAsync(LegacyNightscoutProfiles site, IConnectorPublisher publisher, SyncRequest request) =>
        NewService(new RecordingHttpMessageHandler { Respond = site.Answer }, publisher)
            .SyncDataAsync(request, Config, CancellationToken.None);

    private static NightscoutConnectorService NewService(
        HttpMessageHandler handler, IConnectorPublisher publisher, RecordLookups? lookups = null, TimeProvider? clock = null)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        return new NightscoutConnectorService(
            new HttpClient(handler),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            lookups ?? new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            clock ?? TimeProvider.System,
            publisher);
    }
}
