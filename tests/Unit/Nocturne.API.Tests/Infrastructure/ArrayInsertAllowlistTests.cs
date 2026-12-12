namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>ArrayInsertScope</c> moves every insert site that checks it from the change tracker's save to an array insert,
/// which writes no mutation audit row. Only the sample-data seed opens it, and only the sites listed here check it or
/// insert by arrays. A new member of any of them is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ArrayInsertAllowlistTests
{
    private static readonly AllowlistFence Opens = new(
        "opens ArrayInsertScope",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteAsync"] =
                "the seed's readings, treatments and device statuses, written by a system-attributed scope",
            ["src/API/Nocturne.API/Services/Seeding/SampleDataHistoryWriter.cs: SampleDataHistoryWriter.WriteActivityAsync"] =
                "the seed's heart rates and step counts, written by a system-attributed scope",
        },
        source => SourceMentions.Reading(source, "ArrayInsertScope", "Open"));

    private static readonly Dictionary<string, string> Sites = new()
    {
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/BulkInsertExtensions.cs: BulkInsertExtensions.InsertUnblockedAsync"] =
            "the V4 records' bulk create, after its blocking filter",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertAsync"] =
            "the health series' new rows, after the sync-key and id matches",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.LinkChunkAsync"] =
            "the duplicate links of the records a bulk create inserted",
    };

    private static readonly AllowlistFence Inserts = new(
        "inserts by arrays", Sites, source => SourceMentions.Calling(source, ["InsertByArraysAsync"]));

    private static readonly AllowlistFence Checks = new(
        "checks ArrayInsertScope.IsOpen", Sites, source => SourceMentions.Reading(source, "ArrayInsertScope", "IsOpen"));

    [Fact]
    public void OnlyTheSeedOpensTheScope()
    {
        Opens.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Opens.Rule}");
        Opens.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void OnlyTheListedSitesCheckTheScope()
    {
        Checks.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Checks.Rule}");
        Checks.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future check in that member");
    }

    [Fact]
    public void OnlyTheListedSitesInsertByArrays()
    {
        Inserts.Unlisted(RepoSources.Src).Should().BeEmpty($"only the allowlisted members may be the code that {Inserts.Rule}");
        Inserts.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }
}
