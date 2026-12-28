using FluentAssertions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>The treatment a stored device event is served as on the legacy treatments reads.</summary>
[Trait("Category", "Unit")]
public class DeviceEventProjectionTests
{
    [Fact]
    public void A_known_kind_is_served_as_its_nightscout_event_type()
    {
        var treatment = LegacyTreatmentTables.ProjectDeviceEvent(
            new DeviceEvent { Id = Guid.NewGuid(), EventType = DeviceEventType.SiteChange });

        treatment.EventType.Should().Be("Site Change");
    }

    [Fact]
    public void A_kind_this_build_does_not_know_is_served_as_the_text_it_was_stored_with()
    {
        var treatment = LegacyTreatmentTables.ProjectDeviceEvent(new DeviceEvent
        {
            Id = Guid.NewGuid(),
            EventType = DeviceEventType.Unknown,
            StoredEventType = "FutureKindOfChange",
        });

        treatment.EventType.Should().Be("FutureKindOfChange");
    }

    [Fact]
    public void An_unknown_kind_with_no_stored_text_is_served_by_its_name_and_never_as_a_site_change()
    {
        var treatment = LegacyTreatmentTables.ProjectDeviceEvent(
            new DeviceEvent { Id = Guid.NewGuid(), EventType = DeviceEventType.Unknown });

        treatment.EventType.Should().Be("Unknown");
    }

    [Fact]
    public void A_kind_with_no_nightscout_name_is_served_by_its_enum_name()
    {
        var treatment = LegacyTreatmentTables.ProjectDeviceEvent(
            new DeviceEvent { Id = Guid.NewGuid(), EventType = DeviceEventType.Priming });

        treatment.EventType.Should().Be("Priming");
    }
}
