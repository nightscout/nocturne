using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>AddMemberAsync</c> refuses a subject who holds a membership for any reason, so a path that lets a
/// person in directly (an invite, a request, a manager) and called it would refuse a team's staff
/// member. Those paths call <c>AddDirectMemberAsync</c>; the callers left are listed here with their
/// reason, and a new one is added deliberately or not at all.
/// </summary>
/// <remarks>
/// The callers of <see cref="ITenantService.AddMemberAsync"/>, a manager's direct add that goes through
/// <c>AddDirectMemberAsync</c> itself, are listed too.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class AddMemberCallerAllowlistTests
{
    private const string Method = nameof(ITenantMembershipRepository.AddMemberAsync);

    private static readonly string[] Allowed =
    [
        // ITenantService.AddMemberAsync, a manager's direct add.
        "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.EnsureMemberAsync",
        "src/API/Nocturne.API/Controllers/V4/PlatformAdmin/TenantController.cs: TenantController.AddMember",
        // Setup makes the first owner of a tenant nobody else can reach yet.
        "src/API/Nocturne.API/Controllers/V4/SetupController.cs: SetupController.EnsureOwnerSubjectAsync",
        // The demo member is a system member of the demo tenant.
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.EnsureDemoMemberAsync",
        // A demo clinic person's owner: a new demo subject with no passkey, for whom no session is issued.
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.EnsurePersonOwnerAsync",
        // A new tenant's owner, which no team can hold a reason on before the tenant exists.
        "src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.CreateOwnedTenantAsync",
        "src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.ProvisionWithOwnerAsync",
        // The Public system member.
        "src/API/Nocturne.API/Services/Identity/TenantService.cs: TenantService.CreatePublicSubjectMembershipAsync",
    ];

    private static readonly AllowlistFence Callers = new(
        $"{Method} refuses a team's staff member; a path that lets a person in directly calls AddDirectMemberAsync",
        Allowed,
        AllowlistFence.Using(
            [Method],
            symbol => symbol.IsMemberOrImplementation(typeof(ITenantMembershipRepository), Method)
                || symbol.IsMemberOrImplementation(typeof(ITenantService), Method)));

    [Fact]
    public void OnlyTheAllowlistAddsAMemberWithoutAskingForADirectReason() => Callers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillCallsIt() => Callers.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("using M = Nocturne.Core.Contracts.Multitenancy.ITenantMembershipRepository;\nclass C { Task<bool> M(M m, NewTenantMember n) => m.AddMemberAsync(n, default); }")]
    [InlineData("class C { Func<NewTenantMember, CancellationToken, Task<bool>> M(Nocturne.Infrastructure.Data.Repositories.TenantMembershipRepository m) => m.AddMemberAsync; }")]
    [InlineData("class C { Task<bool>? M(ITenantService? t) => t?.AddMemberAsync(default, default, [], null); }")]
    public void TheGuardSeesACallHoweverTheTypeIsSpelt(string source) =>
        Callers.Unlisted(new SourceFile("src/X.cs", source), Support).Should().Equal("src/X.cs: C.M");

    [Fact]
    public void AMethodOfTheSameNameOnAnotherTypeIsNotACall()
    {
        var found = Callers.FoundIn(new SourceFile(
            "src/X.cs", "class Other { public Task AddMemberAsync() => Task.CompletedTask; } class C { Task M(Other o) => o.AddMemberAsync(); }"));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().BeEmpty();
    }

    private const string Support = "global using Nocturne.Core.Contracts.Multitenancy;";
}
