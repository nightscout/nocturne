namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>IGoalRepository.RemoveProposalsAsync</c> soft-deletes a person's proposals with no event, so the record keeps no
/// trace that they were made or who ended them. Only the demo visitor reset may do that, to the proposals visitors made
/// on a demo clinic person's site; every other end of a proposal is a decline, which an owner makes and the record keeps.
/// The callers are listed here with their reason, and a new one is added deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RemoveProposalsCallerAllowlistTests
{
    private static readonly AllowlistFence Removers = new(
        "RemoveProposalsAsync erases proposals without a record; an owner declines a proposal instead",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoClinicSeeds.cs: DemoClinicSeeds.ResetGoalsAsync"] =
                "the demo visitor reset of one demo clinic person's site, for the proposals that are no row of the seed",
        },
        source => SourceMentions.Calling(source, ["RemoveProposalsAsync"]));

    private static readonly AllowlistFence Resetters = new(
        "ResetGoalsAsync removes proposals (RemoveProposalsAsync); only the demo visitor reset calls it",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ResetVisitorStateAsync"] =
                "the demo visitor reset, on each demo clinic person's site under the host's clinic lock",
        },
        source => SourceMentions.Calling(source, ["ResetGoalsAsync"]));

    public static TheoryData<string> Fences() => [nameof(Removers), nameof(Resetters)];

    [Theory]
    [MemberData(nameof(Fences))]
    public void Only_the_listed_members_call_it(string fence)
    {
        var f = Of(fence);
        f.Unlisted(RepoSources.Src).Should().BeEmpty(f.Rule);
    }

    [Theory]
    [MemberData(nameof(Fences))]
    public void Every_listed_member_still_calls_it(string fence) =>
        Of(fence).Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");

    private static AllowlistFence Of(string fence) => fence == nameof(Removers) ? Removers : Resetters;
}
