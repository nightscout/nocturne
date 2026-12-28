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
        Orientation = Orientation.DownLeft,
        RawOrientation = "Sideways",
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

        (entity.Kind, entity.BodySite, entity.Orientation).Should().Be(("Sensor", "Other", "DownLeft"));
        SitePlacementMapper.ToDomainModel(entity).Should().BeEquivalentTo(placement, StoredFields);
    }

    [Fact]
    public void A_placement_without_an_orientation_stores_none()
    {
        var placement = Placement();
        placement.Orientation = null;

        var entity = SitePlacementMapper.ToEntity(placement);

        entity.Orientation.Should().BeNull();
        SitePlacementMapper.ToDomainModel(entity).Orientation.Should().BeNull();
    }

    [Fact]
    public void A_row_no_member_names_reads_as_an_infusion_site_in_another_zone_with_no_orientation()
    {
        var placement = SitePlacementMapper.ToDomainModel(
            new SitePlacementEntity { Kind = "Patch", BodySite = "Left Earlobe", Orientation = "Sideways" });

        (placement.Kind, placement.BodySite, placement.Orientation)
            .Should().Be((SitePlacementKind.InfusionSite, BodySite.Other, (Orientation?)null));
    }

    [Fact]
    public void An_update_overwrites_every_field()
    {
        var entity = new SitePlacementEntity { Kind = "InfusionSite", BodySite = "BackLeftButtock", Orientation = "Up" };
        var placement = Placement();

        SitePlacementMapper.UpdateEntity(entity, placement);

        SitePlacementMapper.ToDomainModel(entity).Should().BeEquivalentTo(placement, o => StoredFields(o).Excluding(p => p.Id));
    }
}
