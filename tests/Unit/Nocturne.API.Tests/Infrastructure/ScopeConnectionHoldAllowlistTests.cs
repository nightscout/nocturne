using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="ScopeConnection.HoldConnectionAsync"/> runs a scope's contexts on one session written once, so it is
/// limited to the members listed here, each with the reason it meets the preconditions in the
/// <see cref="ScopeConnection"/> remarks. An entry names the file and the member the call sits in, so a new call in a
/// listed file is not covered by its neighbour. A new caller is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ScopeConnectionHoldAllowlistTests
{
    private static readonly AllowlistFence Holders = new(
        $"{nameof(ScopeConnection.HoldConnectionAsync)} shares one session across a scope's contexts",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Identity/TenantOverviewService.cs: TenantOverviewService.ReadPersonAsync"] =
                "one person's reads, for the overview build and for GetPersonAsync, each in a scope from "
                + "TenantJobScope.OpenFor; they run one at a time, write nothing and release the hold before the person "
                + "is judged",
            ["src/API/Nocturne.API/Services/Analytics/ReviewFiguresReader.cs: ReviewFiguresReader.ReadAsync"] =
                "one person's review figures, in the scope TenantOverviewService opens with TenantJobScope.OpenFor; "
                + "the reads run one at a time and write nothing",
            ["src/API/Nocturne.API/Services/Treatments/OneConnectionProjectionService.cs: OneConnectionProjectionService.ReadPageAsync"] =
                "one page of treatments, in a scope opened for it with TenantJobScope.OpenFor and the request's reader; the "
                + "tables and lookups are read one at a time and write nothing",
        },
        source => SourceMentions.Calling(source, [nameof(ScopeConnection.HoldConnectionAsync)]));

    [Fact]
    public void OnlyTheAllowlistHoldsAScopeConnection()
    {
        Holders.Unlisted(RepoSources.Src).Should().BeEmpty($"{Holders.Rule}; allowlist a new caller here deliberately");
    }

    [Fact]
    public void EveryAllowlistEntryStillHoldsIt()
    {
        Holders.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void AnUnlistedHolderIsReported()
    {
        var elsewhere = new SourceFile(
            "src/API/Nocturne.API/Services/Elsewhere.cs",
            "class Elsewhere { async Task M(ScopeConnection c) { await using var held = await c.HoldConnectionAsync(ct); } }");

        Holders.Unlisted([elsewhere]).Should().Equal("src/API/Nocturne.API/Services/Elsewhere.cs: Elsewhere.M");
    }
}
