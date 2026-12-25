using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="TeamRepository.LockProvisionedRemovalAsync"/> removes whatever team it is given, asking no manager, so it
/// is limited to the members listed here, each with the reason the team it removes is one the instance keeps itself. An
/// entry names the file and the member the call sits in, so a new member in an allowlisted file is not covered by its
/// neighbour. A new caller is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ProvisionedTeamRemovalAllowlistTests
{
    private const string Method = nameof(TeamRepository.LockProvisionedRemovalAsync);

    private static readonly string[] Allowed =
    [
        // The world reset removes the demo clinic's team, read from the demo host's own config, under the clinic lock.
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.RemoveClinicTeamAsync",
    ];

    private static readonly AllowlistFence Callers = new(
        $"{Method} removes any team with no manager's say", Allowed, AllowlistFence.Using(typeof(TeamRepository), Method));

    [Fact]
    public void OnlyTheAllowlistRemovesAProvisionedTeam() => Callers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillCallsIt() => Callers.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class C { Task M(DbUnitOfWork u) => TeamRepository.LockProvisionedRemovalAsync(u, default, default); }", "C.M")]
    [InlineData("class C { object M() => (Func<DbUnitOfWork, CancellationToken, Task>)(async (u, t) => await TeamRepository.LockProvisionedRemovalAsync(u, default, t)); }", "C.M")]
    [InlineData("using static Nocturne.Infrastructure.Data.Repositories.TeamRepository;\nclass C { object M() => (Func<DbUnitOfWork, Guid, CancellationToken, object>)LockProvisionedRemovalAsync; }", "C.M")]
    [InlineData("using T = Nocturne.Infrastructure.Data.Repositories.TeamRepository;\nclass C { Task M(DbUnitOfWork u) => T.LockProvisionedRemovalAsync(u, default, default); }", "C.M")]
    [InlineData("class C { Task M(DbUnitOfWork u) => TeamRepository.LockTeamDeletionAsync(u); }", null)]
    [InlineData("class Other { public void LockProvisionedRemovalAsync() { } } class C { void M(Other o) => o.LockProvisionedRemovalAsync(); }", null)]
    public void FindsTheCallingMember(string source, string? expected)
    {
        var found = Callers.FoundIn(new SourceFile("src/X.cs", source), Support);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"src/X.cs: {expected}"]);
    }

    private const string Support = "global using Nocturne.Infrastructure.Data; global using Nocturne.Infrastructure.Data.Repositories;";
}
