using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// The per-person staff panel reads the team's managers and staff, their site rows, the sites' access,
/// the staff reach and the groups' people, so a write to any of them has to refresh it: a panel held
/// open or reopened from the cache would otherwise show who sees the person from before the change.
/// </summary>
[Trait("Category", "Unit")]
public class TeamPersonStaffInvalidationTests
{
    [Theory]
    [InlineData(nameof(TeamsController.AddGroupMembers))]
    [InlineData(nameof(TeamsController.RemoveGroupPerson))]
    [InlineData(nameof(TeamsController.RemoveGroupStaff))]
    [InlineData(nameof(TeamsController.DeleteGroup))]
    [InlineData(nameof(TeamsController.SetStaffReach))]
    [InlineData(nameof(TeamsController.UpdateStaff))]
    [InlineData(nameof(TeamsController.RemoveStaff))]
    [InlineData(nameof(TeamsController.RemoveManager))]
    [InlineData(nameof(TeamsController.AcceptStaffInvite))]
    [InlineData(nameof(TeamsController.AcceptInvite))]
    [InlineData(nameof(TeamsController.ApproveAccessLink))]
    [InlineData(nameof(TeamsController.RevokeAccessLink))]
    [InlineData(nameof(TeamsController.DeleteTeam))]
    public void EveryWriteThatChangesWhoSeesAPerson_RefreshesThePanel(string write)
    {
        RemoteAttributes.Command<TeamsController>(write).Invalidates
            .Should().Contain(nameof(TeamsController.GetTeamPersonStaff));
    }
}
