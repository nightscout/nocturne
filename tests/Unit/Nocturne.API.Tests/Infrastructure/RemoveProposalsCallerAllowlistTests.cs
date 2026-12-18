using Microsoft.CodeAnalysis;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>IGoalRepository.RemoveProposalsAsync</c> soft-deletes a person's proposals with no event, so the record keeps no
/// trace that they were made or who ended them. Only the demo visitor reset may do that, to the proposals visitors made
/// on a demo clinic person's site; every other end of a proposal is a decline, which an owner makes and the record keeps.
/// The callers are listed here with their reason, and a new one is added deliberately or not at all.
/// </summary>
/// <remarks>
/// A caller is a member with a name the model binds to the method, on the interface or a type that implements it for
/// <c>RemoveProposalsAsync</c>, however the receiver's type is spelt. A method of the same name on another type is not one.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RemoveProposalsCallerAllowlistTests
{
    private sealed record Fence(string Rule, string Method, Func<ISymbol, bool> Matches, IReadOnlyDictionary<string, string> Allowed)
    {
        public MemberUses Callers { get; } = MemberUses.Of(
            RepoSources.Src.Select(source => RepoCompilation.Under("src").MembersUsing(source, [Method], Matches)));
    }

    private static readonly Lazy<Fence> Removers = new(() => new(
        "RemoveProposalsAsync erases proposals without a record; an owner declines a proposal instead",
        "RemoveProposalsAsync",
        IsRemoveProposals,
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoClinicSeeds.cs: DemoClinicSeeds.ResetGoalsAsync"] =
                "the demo visitor reset of one demo clinic person's site, for the proposals that are no row of the seed",
        }));

    private static readonly Lazy<Fence> Resetters = new(() => new(
        "ResetGoalsAsync removes proposals (RemoveProposalsAsync); only the demo visitor reset calls it",
        "ResetGoalsAsync",
        IsResetGoals,
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ResetVisitorStateAsync"] =
                "the demo visitor reset, on each demo clinic person's site under the host's clinic lock",
        }));

    public static TheoryData<string> Fences() => [nameof(Removers), nameof(Resetters)];

    [Theory]
    [MemberData(nameof(Fences))]
    public void Only_the_listed_members_call_it(string fence)
    {
        var f = Of(fence);
        f.Callers.Unbound.Should().BeEmpty($"a {f.Method} the scan cannot bind may be the one it fences");
        f.Callers.Members.Except(f.Allowed.Keys).Should().BeEmpty(f.Rule);
    }

    [Theory]
    [MemberData(nameof(Fences))]
    public void Every_listed_member_still_calls_it(string fence)
    {
        var f = Of(fence);
        f.Allowed.Keys.Except(f.Callers.Members).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Theory]
    [InlineData("using G = Nocturne.Core.Contracts.Reports.IGoalRepository;\nclass C { Task<int> M(G g) => g.RemoveProposalsAsync([], DateTime.UtcNow, default); }")]
    [InlineData("class C { Task<int> M(global::Nocturne.Core.Contracts.Reports.IGoalRepository g) => g.RemoveProposalsAsync([], DateTime.UtcNow, default); }")]
    [InlineData("class C { object M(Nocturne.Core.Contracts.Reports.IGoalRepository g) => (Func<IReadOnlyCollection<Guid>, DateTime, CancellationToken, Task<int>>)g.RemoveProposalsAsync; }")]
    public void The_guard_sees_a_removal_however_the_type_is_spelt(string source) =>
        Scan(source, "RemoveProposalsAsync", IsRemoveProposals).Members.Should().Equal(": C.M");

    [Theory]
    [InlineData("using S = Nocturne.API.Services.Demo.DemoClinicSeeds;\nclass C { Task<bool> M() => S.ResetGoalsAsync(); }")]
    [InlineData("using static Nocturne.API.Services.Demo.DemoClinicSeeds;\nclass C { Task<bool> M() => ResetGoalsAsync(); }")]
    public void The_guard_sees_a_reset_however_the_type_is_spelt(string source) =>
        Scan(source, "ResetGoalsAsync", IsResetGoals).Members.Should().Equal(": C.M");

    [Fact]
    public void A_method_of_the_same_name_on_another_type_is_not_a_call()
    {
        var scan = Scan(
            "class C { Task<bool> M(Other o) => o.ResetGoalsAsync(); }\nclass Other { public Task<bool> ResetGoalsAsync() => Task.FromResult(true); }",
            "ResetGoalsAsync",
            IsResetGoals);

        scan.Unbound.Should().BeEmpty();
        scan.Members.Should().BeEmpty("the name match counted every ResetGoalsAsync, whatever its type");
    }

    [Fact]
    public void A_call_the_scan_cannot_bind_is_reported() =>
        Scan("class C { object M(Missing m) => m.RemoveProposalsAsync(); }", "RemoveProposalsAsync", IsRemoveProposals)
            .Unbound.Should().ContainSingle();

    private const string Support = """
        namespace Nocturne.API.Services.Demo
        {
            internal static class DemoClinicSeeds
            {
                public static Task<bool> ResetGoalsAsync() => Task.FromResult(true);
            }
        }
        """;

    private static MemberUses Scan(string source, string method, Func<ISymbol, bool> matches)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.MembersUsing(RepoCompilation.SnippetTree(compilation), [method], matches);
    }

    private static bool IsRemoveProposals(ISymbol symbol) =>
        symbol.IsMemberOrImplementation("Nocturne.Core.Contracts.Reports.IGoalRepository", "RemoveProposalsAsync");

    private static bool IsResetGoals(ISymbol symbol) => symbol.IsMember("Nocturne.API.Services.Demo.DemoClinicSeeds", "ResetGoalsAsync");

    private static Fence Of(string fence) => fence == nameof(Removers) ? Removers.Value : Resetters.Value;
}
