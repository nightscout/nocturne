using Microsoft.CodeAnalysis.CSharp;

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
    private const string Repository = "Nocturne.Core.Contracts.Reports.IGoalRepository";

    private const string Seeds = "Nocturne.API.Services.Demo.DemoClinicSeeds";

    private static CSharpCompilation Compilation => RepoCompilation.Under("src");

    private static readonly AllowlistFence Removers = new(
        "RemoveProposalsAsync erases proposals without a record; an owner declines a proposal instead",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoClinicSeeds.cs: DemoClinicSeeds.ResetGoalsAsync"] =
                "the demo visitor reset of one demo clinic person's site, for the proposals that are no row of the seed",
        },
        source => Compilation.Reaching(source, Repository, "RemoveProposalsAsync").Members(source));

    private static readonly AllowlistFence Resetters = new(
        "ResetGoalsAsync removes proposals (RemoveProposalsAsync); only the demo visitor reset calls it",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ResetVisitorStateAsync"] =
                "the demo visitor reset, on each demo clinic person's site under the host's clinic lock",
        },
        source => Compilation.Reaching(source, Seeds, "ResetGoalsAsync").Members(source));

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

    [Fact]
    public void No_call_is_left_unbound()
    {
        var unbound = RepoSources.Src.SelectMany(source =>
            Compilation.Reaching(source, Repository, "RemoveProposalsAsync").UnboundMembers(source)
                .Concat(Compilation.Reaching(source, Seeds, "ResetGoalsAsync").UnboundMembers(source))).ToList();

        unbound.Should().BeEmpty("a call the scan cannot bind proves nothing about what it removes");
    }

    [Theory]
    [InlineData("class C { Task M(IGoalRepository g) => g.RemoveProposalsAsync([], default, default); }", 1)]
    [InlineData("class C { Task M(Nocturne.Core.Contracts.Reports.IGoalRepository g) => g.RemoveProposalsAsync([], default, default); }", 1)]
    [InlineData("using Goals = Nocturne.Core.Contracts.Reports.IGoalRepository;\nclass C { Task M(Goals g) => g.RemoveProposalsAsync([], default, default); }", 1)]
    [InlineData("class C { Task? M(IGoalRepository? g) => g?.RemoveProposalsAsync([], default, default); }", 1)]
    [InlineData("class C { Func<IReadOnlyCollection<Guid>, DateTime, CancellationToken, Task<int>> M(IGoalRepository g) => g.RemoveProposalsAsync; }", 1)]
    [InlineData("class C { Task M(Impl g) => g.RemoveProposalsAsync([], default, default); }", 1)]
    [InlineData("class C { Task M(Other g) => g.RemoveProposalsAsync(); }\nclass Other { public Task RemoveProposalsAsync() => Task.CompletedTask; }", 0)]
    public void The_guard_sees_a_call_however_it_is_reached(string source, int expected)
    {
        const string impl = "\nclass Impl : IGoalRepository { public Task<int> RemoveProposalsAsync(IReadOnlyCollection<Guid> goalIds, DateTime now, CancellationToken ct) => Task.FromResult(0); }";
        var compilation = RepoCompilation.OfSnippet("using Nocturne.Core.Contracts.Reports;\n" + source + (source.Contains("Impl g", StringComparison.Ordinal) ? impl : ""));
        var snippet = SourceFile.Of(RepoCompilation.SnippetTree(compilation));
        var reached = compilation.Reaching(snippet, Repository, "RemoveProposalsAsync");

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    private static AllowlistFence Of(string fence) => fence == nameof(Removers) ? Removers : Resetters;
}
