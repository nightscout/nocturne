using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientInsulinPrimaryRuleTests
{
    [Fact]
    public void AnInsulinBecomesPrimaryWhenNothingIsRecorded()
    {
        Insulin(InsulinRole.Bolus).TakesPrimaryAmong([]).Should().BeTrue();
    }

    [Fact]
    public void AnInsulinWithNoActionTimeNeverBecomesPrimary()
    {
        Insulin(InsulinRole.Bolus, dia: 0).TakesPrimaryAmong([]).Should().BeFalse();
    }

    [Fact]
    public void AnInsulinThatIsNotCurrentNeverBecomesPrimary()
    {
        Insulin(InsulinRole.Bolus, current: false).TakesPrimaryAmong([]).Should().BeFalse();
    }

    [Theory]
    [InlineData(InsulinRole.Bolus, InsulinRole.Bolus)]
    [InlineData(InsulinRole.Bolus, InsulinRole.Both)]
    [InlineData(InsulinRole.Both, InsulinRole.Basal)]
    [InlineData(InsulinRole.Basal, InsulinRole.Both)]
    public void ACurrentPrimarySharingItsRoleKeepsIt(InsulinRole role, InsulinRole primaryRole)
    {
        Insulin(role).TakesPrimaryAmong([Insulin(primaryRole, primary: true)]).Should().BeFalse();
    }

    [Fact]
    public void APrimaryOfTheOtherRoleDoesNotBlockIt()
    {
        Insulin(InsulinRole.Bolus).TakesPrimaryAmong([Insulin(InsulinRole.Basal, primary: true)]).Should().BeTrue();
    }

    [Fact]
    public void APrimaryThatIsNoLongerCurrentDoesNotBlockIt()
    {
        Insulin(InsulinRole.Bolus)
            .TakesPrimaryAmong([Insulin(InsulinRole.Bolus, primary: true, current: false)])
            .Should().BeTrue();
    }

    [Fact]
    public void AnInsulinOfItsRoleThatIsNotPrimaryDoesNotBlockIt()
    {
        Insulin(InsulinRole.Bolus).TakesPrimaryAmong([Insulin(InsulinRole.Bolus, dia: 0)]).Should().BeTrue();
    }

    private static PatientInsulin Insulin(InsulinRole role, double dia = 4.0, bool primary = false, bool current = true) =>
        new() { Role = role, Dia = dia, IsPrimary = primary, IsCurrent = current };
}
