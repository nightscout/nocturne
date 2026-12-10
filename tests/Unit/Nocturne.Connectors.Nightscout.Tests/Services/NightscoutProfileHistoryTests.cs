using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Models;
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
        await NewService(refusesProfiles, publisher).SyncDataAsync(CatchUp, Config, CancellationToken.None);
        publisher.Offered.Should().NotContainKey("Profile");

        await SyncAsync(site, publisher, CatchUp);

        publisher.Offered["Profile"].Should().Be(40, "a read that served nothing does not count as the history read");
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
            publisher);
    }
}
