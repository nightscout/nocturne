using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// AAPS sends a site's zone and arrow as the display text of its <c>TE.Location</c> and <c>TE.Arrow</c>,
/// and reads back only the strings it knows.
/// </summary>
[Trait("Category", "Unit")]
public class SiteWireTests
{
    /// <summary>The 26 <c>TE.Location</c> texts, in AAPS's declaration order (dev, core/data/.../model/TE.kt).</summary>
    public static TheoryData<string, BodySite> AapsZones => new()
    {
        { "Front Right Upper Chest", BodySite.FrontRightUpperChest },
        { "Front Left Upper Chest", BodySite.FrontLeftUpperChest },
        { "Side Right Upper Arm", BodySite.SideRightUpperArm },
        { "Side Left Upper Arm", BodySite.SideLeftUpperArm },
        { "Back Right Upper Arm", BodySite.BackRightUpperArm },
        { "Back Left Upper Arm", BodySite.BackLeftUpperArm },
        { "Side Right Upper Abdomen", BodySite.SideRightUpperAbdomen },
        { "Side Left Upper Abdomen", BodySite.SideLeftUpperAbdomen },
        { "Side Right Lower Abdomen", BodySite.SideRightLowerAbdomen },
        { "Side Left Lower Abdomen", BodySite.SideLeftLowerAbdomen },
        { "Front Right Upper Abdomen", BodySite.FrontRightUpperAbdomen },
        { "Front Left Upper Abdomen", BodySite.FrontLeftUpperAbdomen },
        { "Front Right Lower Abdomen", BodySite.FrontRightLowerAbdomen },
        { "Front Left Lower Abdomen", BodySite.FrontLeftLowerAbdomen },
        { "Back Right Buttock", BodySite.BackRightButtock },
        { "Back Left Buttock", BodySite.BackLeftButtock },
        { "Back Right Lower Back", BodySite.BackRightLowerBack },
        { "Back Left Lower Back", BodySite.BackLeftLowerBack },
        { "Front Right Upper Thigh", BodySite.FrontRightUpperThigh },
        { "Front Left Upper Thigh", BodySite.FrontLeftUpperThigh },
        { "Front Right Lower Thigh", BodySite.FrontRightLowerThigh },
        { "Front Left Lower Thigh", BodySite.FrontLeftLowerThigh },
        { "Side Right Upper Thigh", BodySite.SideRightUpperThigh },
        { "Side Left Upper Thigh", BodySite.SideLeftUpperThigh },
        { "Side Right Lower Thigh", BodySite.SideRightLowerThigh },
        { "Side Left Lower Thigh", BodySite.SideLeftLowerThigh },
    };

    /// <summary>The 9 <c>TE.Arrow</c> texts.</summary>
    public static TheoryData<string, SiteArrow> AapsArrows => new()
    {
        { "Up", SiteArrow.Up },
        { "Up Right", SiteArrow.UpRight },
        { "Right", SiteArrow.Right },
        { "Down Right", SiteArrow.DownRight },
        { "Down", SiteArrow.Down },
        { "Down Left", SiteArrow.DownLeft },
        { "Left", SiteArrow.Left },
        { "Up Left", SiteArrow.UpLeft },
        { "Center", SiteArrow.Center },
    };

    [Fact]
    public void TheZonesAreThe26OfAapsAndOther()
    {
        AapsZones.Should().HaveCount(26);
        Enum.GetValues<BodySite>().Should().Equal([.. AapsZones.Select(row => (BodySite)row[1]), BodySite.Other]);
        SiteRotation.Zones.Should().Equal(AapsZones.Select(row => (BodySite)row[1]));
    }

    [Fact]
    public void EveryArrowIsAnAapsArrow() =>
        Enum.GetValues<SiteArrow>().Should().BeEquivalentTo(AapsArrows.Select(row => (SiteArrow)row[1]));

    [Theory]
    [MemberData(nameof(AapsZones))]
    [InlineData("Other", BodySite.Other)]
    public void AZoneReadsAsItsMemberAndIsServedAsItCame(string text, BodySite zone)
    {
        var site = SiteWire.ReadLocation(text);

        site.Should().Be(new SiteState(zone, null, null, null));
        SiteWire.LocationOf(site).Should().Be(text);
    }

    [Theory]
    [MemberData(nameof(AapsArrows))]
    public void AnArrowReadsAsItsMemberAndIsServedAsItCame(string text, SiteArrow arrow)
    {
        SiteWire.ReadArrow(text).Should().Be(((SiteArrow?)arrow, (string?)null));
        SiteWire.ArrowOf(new SiteState(BodySite.Other, null, arrow, null)).Should().Be(text);
    }

    [Theory]
    [InlineData("Left Earlobe")]
    [InlineData("front left lower abdomen")]
    public void AnUnknownZoneIsOtherAndServedUnchanged(string text)
    {
        var site = SiteWire.ReadLocation(text);

        site.Should().Be(new SiteState(BodySite.Other, text, null, null));
        SiteWire.LocationOf(site).Should().Be(text);
    }

    [Fact]
    public void AnUnknownArrowIsKeptAndServedUnchanged()
    {
        SiteWire.ReadArrow("Sideways").Should().Be(((SiteArrow?)null, (string?)"Sideways"));
        SiteWire.ArrowOf(new SiteState(BodySite.Other, null, null, "Sideways")).Should().Be("Sideways");
    }

    [Theory]
    [InlineData("<none>")]
    [InlineData("")]
    public void ANoneArrowReadsAsNoArrow(string text) =>
        SiteWire.ReadArrow(text).Should().Be(((SiteArrow?)null, (string?)null));

    [Fact]
    public void APlacementWithNoArrowServesNoArrow() =>
        SiteWire.ArrowOf(new SiteState(BodySite.BackLeftUpperArm, null, null, null)).Should().BeNull();

    [Theory]
    [InlineData(DeviceEventType.SiteChange, SitePlacementKind.InfusionSite)]
    [InlineData(DeviceEventType.SensorChange, SitePlacementKind.Sensor)]
    public void ASiteOrSensorChangePlaces(DeviceEventType type, SitePlacementKind kind) =>
        SiteWire.KindPlacedBy(type).Should().Be(kind);

    [Fact]
    public void NoOtherDeviceEventPlaces() =>
        Enum.GetValues<DeviceEventType>()
            .Where(t => t is not (DeviceEventType.SiteChange or DeviceEventType.SensorChange))
            .Select(SiteWire.KindPlacedBy)
            .Should().OnlyContain(kind => kind == null);

    private static readonly SiteState Abdomen = new(BodySite.FrontLeftLowerAbdomen, null, SiteArrow.UpLeft, null);

    [Fact]
    public void AChoiceKeepsATextNoFormCanShowUntilAnotherIsChosen()
    {
        var stored = new SiteState(BodySite.Other, "Front Right Forearm", null, "Sideways");

        stored.Chosen(BodySite.Other, null).Should().Be(stored);
        stored.Chosen(BodySite.Other, SiteArrow.Up).Should().Be(stored with { Arrow = SiteArrow.Up, RawArrow = null });
        stored.Chosen(BodySite.BackLeftButtock, null).Should().Be(stored with { BodySite = BodySite.BackLeftButtock, RawBodySite = null });
        Abdomen.Chosen(Abdomen.BodySite, null).Arrow.Should().BeNull();
    }

    [Fact]
    public void NeitherFieldLeavesThePlacementAlone() =>
        SiteWire.Edit(Abdomen, null, null).Should().Be(SiteEdit.Kept);

    [Fact]
    public void ALocationPlacesItWithItsArrow() =>
        SiteWire.Edit(null, "Back Left Buttock", "Down").Should().Be(
            new SiteEdit.Place(new SiteState(BodySite.BackLeftButtock, null, SiteArrow.Down, null)));

    [Fact]
    public void ALocationWithNoArrowKeepsTheStoredArrow() =>
        SiteWire.Edit(Abdomen, "Back Left Buttock", null).Should().Be(
            new SiteEdit.Place(new SiteState(BodySite.BackLeftButtock, null, SiteArrow.UpLeft, null)));

    [Fact]
    public void ANewLocationWithNoArrowAndNothingStoredHasNoArrow() =>
        SiteWire.Edit(null, "Back Left Buttock", null).Should().Be(
            new SiteEdit.Place(new SiteState(BodySite.BackLeftButtock, null, null, null)));

    [Theory]
    [InlineData("<none>")]
    [InlineData("")]
    public void ANoneLocationRemovesAPlacementInAnAapsZone(string location) =>
        SiteWire.Edit(Abdomen, location, "Up").Should().Be(SiteEdit.Removed);

    [Theory]
    [InlineData(BodySite.Other, null)]
    [InlineData(BodySite.Other, "Left Earlobe")]
    [InlineData(BodySite.Other, "Front Right Forearm")]
    public void ANoneLocationIsAnEchoForAZoneAapsCannotHold(BodySite zone, string? raw)
    {
        var stored = new SiteState(zone, raw, SiteArrow.Left, null);

        SiteWire.Edit(stored, "<none>", null).Should().Be(SiteEdit.Kept);
        SiteWire.Edit(stored, "", "Right").Should().Be(
            new SiteEdit.Place(stored with { Arrow = SiteArrow.Right }));
    }

    [Fact]
    public void ANoneLocationWithNothingStoredWritesNothing() =>
        SiteWire.Edit(null, "<none>", "Up").Should().Be(SiteEdit.Kept);

    [Theory]
    [InlineData("<none>")]
    [InlineData("")]
    public void ANoneArrowClearsOnlyTheArrow(string arrow) =>
        SiteWire.Edit(Abdomen, null, arrow).Should().Be(
            new SiteEdit.Place(Abdomen with { Arrow = null }));

    [Fact]
    public void AnArrowAloneWithNothingStoredWritesNothing() =>
        SiteWire.Edit(null, null, "Up").Should().Be(SiteEdit.Kept);

    [Fact]
    public void AnArrowAloneUpdatesTheStoredPlacement() =>
        SiteWire.Edit(Abdomen, null, "Sideways").Should().Be(
            new SiteEdit.Place(Abdomen with { Arrow = null, RawArrow = "Sideways" }));
}
