using Microsoft.CodeAnalysis;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A change to a person's direct membership takes the owner change locks, reads the member again, writes, and brings the
/// person's team reasons into line in one commit, and <c>DirectMembership.CommitAsync</c> is the one place that does it.
/// A second place that takes those locks or runs that sync is a second copy of the protocol, which can leave a step out:
/// a new kind of change is a method of <c>DirectMembership</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class OwnerChangeProtocolCallerAllowlistTests
{
    private const string Protocol = "src/API/Nocturne.API/Services/Identity/DirectMembership.cs: DirectMembership.CommitAsync";

    [Theory]
    [InlineData("Nocturne.Infrastructure.Data.Repositories.TenantMembershipRepository", "LockOwnerChangeAsync")]
    [InlineData("Nocturne.API.Services.Identity.TeamReasonWrites", "SyncOwnerChangeAsync")]
    public void Only_the_direct_membership_module_runs_each_step(string type, string method)
    {
        var callers = MemberUses.Of(
            RepoSources.Src.Select(source => RepoCompilation.Under("src").MembersUsing(source, [method], symbol => symbol.IsMember(type, method))));

        callers.Unbound.Should().BeEmpty($"a {method} the scan cannot bind may be the one it fences");
        callers.Members.Should().Equal([Protocol], "a change to a direct membership goes through DirectMembership");
    }
}
