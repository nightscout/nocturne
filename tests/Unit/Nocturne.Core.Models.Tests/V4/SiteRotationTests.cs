using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class SiteRotationTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    private static SiteZoneUse Use(BodySite zone, double? removedDaysAgo, SitePlacementKind kind = SitePlacementKind.InfusionSite, bool worn = false) =>
        new(zone, kind, Now.AddDays(-(removedDaysAgo ?? 0) - 3), removedDaysAgo is { } days ? Now.AddDays(-days) : null, worn);

    private static SiteRotationState StateOf(params SiteZoneUse[] uses) =>
        SiteRotation.StateOf(SitePlacementKind.InfusionSite, uses, restDays: 14, Now, historyLimited: false);

    private static SiteZone Zone(SiteRotationState state, BodySite zone) => state.Zones.Single(z => z.Zone == zone);

    [Fact]
    public void Each_zone_is_in_use_resting_rested_or_not_used()
    {
        var state = StateOf(
            Use(BodySite.FrontLeftLowerAbdomen, null, worn: true),
            Use(BodySite.FrontRightLowerAbdomen, 13.9),
            Use(BodySite.BackLeftButtock, 14));

        Zone(state, BodySite.FrontLeftLowerAbdomen).State.Should().Be(SiteZoneState.InUse);
        var resting = Zone(state, BodySite.FrontRightLowerAbdomen);
        (resting.State, resting.RestingUntilMills).Should().Be((SiteZoneState.Resting, Now.AddDays(-13.9).AddDays(14).ToMills()));
        var rested = Zone(state, BodySite.BackLeftButtock);
        (rested.State, rested.RestingUntilMills, rested.LastPlacedMills).Should().Be((SiteZoneState.Rested, null, Now.AddDays(-17).ToMills()));
        Zone(state, BodySite.BackRightButtock).State.Should().Be(SiteZoneState.NotUsed);
        state.Zones.Should().HaveCount(30).And.NotContain(z => z.Zone == BodySite.Other);
    }

    [Fact]
    public void A_zone_rests_from_a_site_of_the_same_kind_and_is_in_use_by_any_kind()
    {
        var state = StateOf(
            Use(BodySite.BackLeftUpperArm, null, SitePlacementKind.Sensor, worn: true),
            Use(BodySite.BackRightUpperArm, 1, SitePlacementKind.Sensor));

        var worn = Zone(state, BodySite.BackLeftUpperArm);
        worn.State.Should().Be(SiteZoneState.InUse);
        worn.WornKinds.Should().Equal(SitePlacementKind.Sensor);
        Zone(state, BodySite.BackRightUpperArm).State.Should().Be(SiteZoneState.NotUsed);
    }

    [Fact]
    public void The_zone_that_has_rested_longest_is_suggested()
    {
        var state = StateOf(Use(BodySite.BackLeftButtock, 20), Use(BodySite.FrontRightLowerAbdomen, 40), Use(BodySite.FrontLeftLowerAbdomen, 2));
        (state.SuggestedZone, state.SuggestedIsResting).Should().Be((BodySite.FrontRightLowerAbdomen, false));
    }

    [Fact]
    public void When_every_zone_rests_the_one_that_has_rested_longest_is_suggested_as_still_resting()
    {
        var state = StateOf(Use(BodySite.BackLeftButtock, 5), Use(BodySite.FrontRightLowerAbdomen, 9));
        (state.SuggestedZone, state.SuggestedIsResting).Should().Be((BodySite.FrontRightLowerAbdomen, true));
    }

    [Fact]
    public void A_zone_in_use_unusual_for_the_kind_or_not_used_for_half_a_year_is_not_suggested()
    {
        var state = StateOf(
            Use(BodySite.FrontLeftUpperChest, 30),
            Use(BodySite.BackLeftUpperArm, 60),
            Use(BodySite.BackLeftUpperArm, null, SitePlacementKind.Sensor, worn: true),
            Use(BodySite.BackRightLowerBack, 190),
            Use(BodySite.Other, 50));
        state.SuggestedZone.Should().BeNull();
        state.SuggestedIsResting.Should().BeFalse();
        Zone(state, BodySite.BackRightLowerBack).State.Should().Be(SiteZoneState.Rested);
    }

    [Fact]
    public void A_reader_of_recent_history_gets_only_what_is_worn_now()
    {
        var state = SiteRotation.StateOf(
            SitePlacementKind.InfusionSite,
            [Use(BodySite.BackLeftButtock, 0.5), Use(BodySite.FrontLeftLowerAbdomen, null, worn: true)], 14, Now, historyLimited: true);

        state.HistoryLimited.Should().BeTrue();
        state.SuggestedZone.Should().BeNull();
        Zone(state, BodySite.FrontLeftLowerAbdomen).State.Should().Be(SiteZoneState.InUse);
        state.Zones.Where(z => z.Zone != BodySite.FrontLeftLowerAbdomen).Should().OnlyContain(z => z.State == null);
        state.Zones.Should().OnlyContain(z => z.LastPlacedMills == null && z.RestingUntilMills == null);
    }

    [Theory]
    [InlineData(BodySite.FrontLeftUpperChest)]
    [InlineData(BodySite.FrontRightUpperChest)]
    [InlineData(BodySite.FrontLeftForearm)]
    [InlineData(BodySite.FrontRightForearm)]
    [InlineData(BodySite.BackLeftCalf)]
    [InlineData(BodySite.BackRightCalf)]
    public void Chest_forearm_and_calf_are_usual_for_sensors_only(BodySite zone)
    {
        SiteRotation.IsTypical(zone, SitePlacementKind.Sensor).Should().BeTrue();
        SiteRotation.IsTypical(zone, SitePlacementKind.InfusionSite).Should().BeFalse();
        SiteRotation.IsTypical(zone, SitePlacementKind.Injection).Should().BeFalse();
    }

    [Fact]
    public void Every_other_zone_is_usual_for_every_kind() =>
        SiteRotation.Zones.Count(z => Enum.GetValues<SitePlacementKind>().All(k => SiteRotation.IsTypical(z, k))).Should().Be(24);

    [Fact]
    public void Every_kind_is_off_until_it_is_turned_on_and_injections_rest_longer()
    {
        SiteRotationSettings.Default.Kinds.Should().Equal(
            new SiteKindSettings(SitePlacementKind.InfusionSite, false, 14),
            new SiteKindSettings(SitePlacementKind.Sensor, false, 14),
            new SiteKindSettings(SitePlacementKind.Injection, false, 28));
    }
}
