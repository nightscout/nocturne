using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>Pins <see cref="Scope.CoveredBy"/>, which the permission views of the web app read.</summary>
[Trait("Category", "Unit")]
public class ScopeCoverageTests
{
    [Fact]
    public void A_scope_covers_exactly_what_holding_it_satisfies()
    {
        foreach (var held in Scope.PermissionAtoms)
        {
            Scope.CoveredBy(held).Should().BeEquivalentTo(
                Scope.PermissionAtoms.Where(atom => atom != held && Scope.Satisfies(held, atom)), held);
        }
    }

    [Theory]
    [InlineData(Scope.TenantSettings, Scope.ConnectorsRead, Scope.ConnectorsReadWrite)]
    [InlineData(Scope.AlertsReadWrite, Scope.AlertsRead, Scope.AlertsAcknowledge)]
    [InlineData(Scope.AuditManage, Scope.AuditRead)]
    [InlineData(Scope.GlucoseRead)]
    public void An_administrative_atom_covers_its_implications(string held, params string[] covered) =>
        Scope.CoveredBy(held).Should().BeEquivalentTo(covered);

    [Fact]
    public void A_health_alias_covers_the_scopes_it_expands_to()
    {
        Scope.CoveredBy(Scope.HealthRead).Should().BeEquivalentTo(Scope.HealthReadExpansion);
        Scope.CoveredBy(Scope.HealthReadWrite).Should().BeEquivalentTo(
            Scope.HealthReadWriteExpansion.Concat(Scope.HealthReadExpansion).Append(Scope.HealthRead));
    }

    [Fact]
    public void Full_access_covers_every_other_scope() =>
        Scope.CoveredBy(Scope.FullAccess).Should().BeEquivalentTo(
            Scope.MemberGrantableScopes.Where(scope => scope != Scope.FullAccess));

    /// <summary>A token is given by <see cref="Scope.DelegableWithin"/>, so its picker must not show another rule.</summary>
    [Fact]
    public void A_requestable_scope_covers_what_a_holder_of_it_can_delegate()
    {
        foreach (var held in Scope.ValidRequestScopes)
        {
            Scope.CoveredBy(held).Where(Scope.ValidRequestScopes.Contains).Should().BeEquivalentTo(
                Scope.DelegableWithin(Scope.Normalize([held])).Where(scope => scope != held), held);
        }
    }
}
