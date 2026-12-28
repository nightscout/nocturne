using Nocturne.API.Services.Migration;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// An import reads every profile document the source holds (<see cref="NightscoutProfileHistory"/>):
/// Loop and Trio upload a whole document on every settings change, and a Nightscout read without a
/// <c>count</c> serves only the newest 10.
/// </summary>
public class MigrationProfileHistoryTests
{
    private static readonly DateTime HistoryStart = new(2022, 10, 16, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task An_import_takes_every_profile_document_the_source_holds_not_only_the_newest_ten()
    {
        var history = LegacyNightscoutProfiles.History(40, HistoryStart);

        var (status, imported, _) = await ImportAsync(new LegacyNightscoutProfiles(history));

        status.State.Should().Be(MigrationJobState.Completed);
        imported.Select(p => p.Id).Should().BeEquivalentTo(history.Select(h => h.Id),
            "the oldest profile documents are the settings the user had years ago");
    }

    [Fact]
    public async Task A_history_longer_than_a_page_is_imported_with_each_document_once()
    {
        var history = LegacyNightscoutProfiles.History(250, HistoryStart).ToList();
        var tie = history[^NightscoutProfileHistory.PageSize].StartDate;
        history[^(NightscoutProfileHistory.PageSize + 1)] = (history[^(NightscoutProfileHistory.PageSize + 1)].Id, tie);
        history[^(NightscoutProfileHistory.PageSize - 1)] = (history[^(NightscoutProfileHistory.PageSize - 1)].Id, tie);

        var (_, imported, site) = await ImportAsync(new LegacyNightscoutProfiles(history));

        imported.Select(p => p.Id).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(history.Select(h => h.Id));
        site.Requests.Count(r => r.StartsWith("/api/v1/profiles.json", StringComparison.Ordinal)).Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task A_source_without_the_profiles_route_is_imported_whole_through_profile_with_a_count()
    {
        var history = LegacyNightscoutProfiles.History(40, HistoryStart);

        var (status, imported, site) = await ImportAsync(new LegacyNightscoutProfiles(history, servesProfilesRoute: false));

        status.State.Should().Be(MigrationJobState.Completed);
        imported.Should().HaveCount(40);
        site.Requests.Should().Contain("/" + NightscoutProfileHistory.UnpagedPath);
    }

    [Fact]
    public async Task An_import_that_cannot_read_a_history_to_its_end_keeps_what_it_read_and_says_so()
    {
        var history = LegacyNightscoutProfiles.History(150, HistoryStart);
        var site = new LegacyNightscoutProfiles([.. history.Select(d => (d.Id, history[0].StartDate))]);

        var (status, imported, _) = await ImportAsync(site, fails: NightscoutProfileHistory.UnpagedPath);

        imported.Should().HaveCount(NightscoutProfileHistory.PageSize);
        status.CollectionProgress["profile"].DocumentsMigrated.Should().Be(NightscoutProfileHistory.PageSize);
        status.CollectionProgress["profile"].FailureCause.Should().NotBeNull();
    }

    private static async Task<(MigrationJobStatus Status, List<Profile> Imported, LegacyNightscoutProfiles Site)> ImportAsync(
        LegacyNightscoutProfiles site, string? fails = null)
    {
        var imported = new List<Profile>();
        await using var provider = MigrationJobHarness.BuildProvider(
            new MigrationJobHarness.RoutedNightscoutWithQuery(uri => uri.PathAndQuery == "/" + fails
                ? new HttpResponseMessage(System.Net.HttpStatusCode.GatewayTimeout)
                : site.Answer(uri)),
            profileOutcome: profile =>
            {
                imported.Add(profile);
                return new();
            });

        var status = await MigrationJobHarness.RunAsync(provider, "profile");
        return (status, imported, site);
    }
}
