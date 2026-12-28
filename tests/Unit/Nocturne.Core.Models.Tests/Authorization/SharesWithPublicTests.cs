using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>
/// A public link shares alerts only when its owner switched them on, not through a role or a broad
/// grant its Public membership held before alerts could be shared.
/// </summary>
public class SharesWithPublicTests
{
    [Fact]
    public void Alerts_NeedADirectGrant()
    {
        Scope.SharesWithPublic(Scope.AlertsRead, [Scope.GlucoseRead, Scope.AlertsRead]).Should().BeTrue();
        Scope.SharesWithPublic(Scope.AlertsRead, [Scope.GlucoseRead]).Should().BeFalse();
        Scope.SharesWithPublic(Scope.AlertsRead, [Scope.FullAccess]).Should().BeFalse();
        Scope.SharesWithPublic(Scope.AlertsRead, null).Should().BeFalse();
    }

    [Fact]
    public void EveryOtherCategory_FollowsTheResolvedGrant()
    {
        Scope.PublicShareScopes.Where(s => s != Scope.AlertsRead)
            .Should().OnlyContain(s => Scope.SharesWithPublic(s, null));
    }

    [Theory]
    [InlineData(Scope.TreatmentsRead)]
    [InlineData(Scope.TreatmentsReadWrite)]
    [InlineData("api:treatments:read")]
    public void PublicShareOf_CountsEveryGrantThatCoversACategory(string held)
    {
        Scope.PublicShareOf([held], null).Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    public void PublicShareOf_FullAccess_IsEveryCategoryButAlerts()
    {
        Scope.PublicShareOf([Scope.FullAccess], null)
            .Should().BeEquivalentTo(Scope.PublicShareScopes.Where(s => s != Scope.AlertsRead));
    }

    [Fact]
    public void PublicShareOf_LeavesOutWhatNoLinkShares()
    {
        Scope.PublicShareOf([Scope.GlucoseRead, Scope.TherapyRead, Scope.MembersManage], null)
            .Should().Equal(Scope.GlucoseRead);
        Scope.PublicShareOf([], null).Should().BeEmpty();
    }
}
