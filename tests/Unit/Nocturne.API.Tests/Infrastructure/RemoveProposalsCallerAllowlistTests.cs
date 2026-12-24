using Nocturne.API.Services.Demo;
using Nocturne.Core.Contracts.Reports;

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
    private static readonly AllowlistFence Removers = new(
        "RemoveProposalsAsync erases proposals without a record; an owner declines a proposal instead",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoClinicSeeds.cs: DemoClinicSeeds.ResetGoalsAsync"] =
                "the demo visitor reset of one demo clinic person's site, for the proposals that are no row of the seed",
        },
        AllowlistFence.Using(typeof(IGoalRepository), nameof(IGoalRepository.RemoveProposalsAsync)));

    private static readonly AllowlistFence Resetters = new(
        "ResetGoalsAsync removes proposals (RemoveProposalsAsync); only the demo visitor reset calls it",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ResetVisitorStateAsync"] =
                "the demo visitor reset, on each demo clinic person's site under the host's clinic lock",
        },
        AllowlistFence.Using(typeof(DemoClinicSeeds), nameof(DemoClinicSeeds.ResetGoalsAsync)));

    private static readonly IReadOnlyDictionary<string, AllowlistFence> Fences = new Dictionary<string, AllowlistFence>
    {
        [nameof(Removers)] = Removers,
        [nameof(Resetters)] = Resetters,
    };

    public static TheoryData<string> FenceNames => new(Fences.Keys);

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void Only_the_listed_members_call_it(string fence) => Fences[fence].ShouldAdmitOnlyTheListed();

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void Every_listed_member_still_calls_it(string fence) => Fences[fence].ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("using G = Nocturne.Core.Contracts.Reports.IGoalRepository;\nclass C { Task<int> M(G g) => g.RemoveProposalsAsync([], DateTime.UtcNow, default); }")]
    [InlineData("class C { Task<int> M(global::Nocturne.Core.Contracts.Reports.IGoalRepository g) => g.RemoveProposalsAsync([], DateTime.UtcNow, default); }")]
    [InlineData("class C { object M(Nocturne.Core.Contracts.Reports.IGoalRepository g) => (Func<IReadOnlyCollection<Guid>, DateTime, CancellationToken, Task<int>>)g.RemoveProposalsAsync; }")]
    public void The_guard_sees_a_removal_however_the_type_is_spelt(string source) => Sees(Removers, source);

    [Theory]
    [InlineData("using S = Nocturne.API.Services.Demo.DemoClinicSeeds;\nclass C { Task<bool> M() => S.ResetGoalsAsync(null!, \"\", default, default, default, null!, default); }")]
    [InlineData("using static Nocturne.API.Services.Demo.DemoClinicSeeds;\nclass C { Task<bool> M() => ResetGoalsAsync(null!, \"\", default, default, default, null!, default); }")]
    public void The_guard_sees_a_reset_however_the_type_is_spelt(string source) => Sees(Resetters, source);

    [Fact]
    public void A_method_of_the_same_name_on_another_type_is_not_a_call()
    {
        var found = Resetters.FoundIn(new SourceFile(
            "src/X.cs",
            "class C { Task<bool> M(Other o) => o.ResetGoalsAsync(); }\nclass Other { public Task<bool> ResetGoalsAsync() => Task.FromResult(true); }"));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().BeEmpty();
    }

    [Fact]
    public void A_call_the_scan_cannot_bind_is_reported() =>
        Removers.FoundIn(new SourceFile("src/X.cs", "class C { object M(Missing m) => m.RemoveProposalsAsync(); }"))
            .Unbound.Should().ContainSingle();

    private static void Sees(AllowlistFence fence, string source)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal("src/X.cs: C.M");
    }
}
