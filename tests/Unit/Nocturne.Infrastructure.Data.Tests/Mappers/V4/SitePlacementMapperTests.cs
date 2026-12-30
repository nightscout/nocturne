using FluentAssertions;
using FluentAssertions.Equivalency;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Mappers.V4;

[Trait("Category", "Unit")]
public class SitePlacementMapperTests
{
    private static SitePlacement Placement() => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_788_249_600_000).UtcDateTime,
        UtcOffset = 600,
        DataSource = "aaps",
        Kind = SitePlacementKind.Sensor,
        RemovedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_788_900_000_000).UtcDateTime,
        BodySite = BodySite.Other,
        RawBodySite = "Left Earlobe",
        Arrow = SiteArrow.DownLeft,
        RawArrow = "Sideways",
        DeviceEventId = Guid.CreateVersion7(),
        BolusId = Guid.CreateVersion7(),
        BasalInjectionId = Guid.CreateVersion7(),
        TrackerInstanceId = Guid.CreateVersion7(),
        PatientDeviceId = Guid.CreateVersion7(),
        PlacedAtSetByUser = true,
        RemovedAtSetByUser = true,
        ClosedByDeviceEventId = Guid.CreateVersion7(),
    };

    private static EquivalencyOptions<SitePlacement> StoredFields(EquivalencyOptions<SitePlacement> options) =>
        options.Excluding(p => p.CreatedAt).Excluding(p => p.ModifiedAt);

    [Fact]
    public void A_placement_reads_back_as_it_was_stored()
    {
        var placement = Placement();

        var entity = SitePlacementMapper.ToEntity(placement);

        (entity.Kind, entity.BodySite, entity.Arrow).Should().Be(("Sensor", "Other", "DownLeft"));
        SitePlacementMapper.ToDomainModel(entity).Should().BeEquivalentTo(placement, StoredFields);
    }

    [Fact]
    public void A_placement_without_an_arrow_stores_none()
    {
        var placement = Placement();
        placement.Arrow = null;

        var entity = SitePlacementMapper.ToEntity(placement);

        entity.Arrow.Should().BeNull();
        SitePlacementMapper.ToDomainModel(entity).Arrow.Should().BeNull();
    }

    [Fact]
    public void A_row_no_member_names_reads_as_an_infusion_site_in_another_zone_with_no_arrow()
    {
        var placement = SitePlacementMapper.ToDomainModel(
            new SitePlacementEntity { Kind = "Patch", BodySite = "Left Earlobe", Arrow = "Sideways" });

        (placement.Kind, placement.BodySite, placement.Arrow)
            .Should().Be((SitePlacementKind.InfusionSite, BodySite.Other, (SiteArrow?)null));
    }

    [Theory]
    [InlineData("FrontRightForearm", "Front Right Forearm")]
    [InlineData("FrontLeftForearm", "Front Left Forearm")]
    [InlineData("BackRightCalf", "Back Right Calf")]
    [InlineData("BackLeftCalf", "Back Left Calf")]
    public void A_zone_the_map_dropped_reads_as_another_zone_with_the_name_it_had(string stored, string name)
    {
        var placement = SitePlacementMapper.ToDomainModel(new SitePlacementEntity { Kind = "Sensor", BodySite = stored });

        (placement.BodySite, placement.RawBodySite).Should().Be((BodySite.Other, name));
        SiteWire.LocationOf(SiteState.Of(placement)).Should().Be(name);
        var written = SitePlacementMapper.ToEntity(placement);
        (written.BodySite, written.RawBodySite).Should().Be(("Other", name));
    }

    [Fact]
    public void An_update_overwrites_every_field()
    {
        var entity = new SitePlacementEntity { Kind = "InfusionSite", BodySite = "BackLeftButtock", Arrow = "Up" };
        var placement = Placement();

        SitePlacementMapper.UpdateEntity(entity, placement);

        SitePlacementMapper.ToDomainModel(entity).Should().BeEquivalentTo(placement, o => StoredFields(o).Excluding(p => p.Id));
    }
}
