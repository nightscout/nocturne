using FluentAssertions;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.Services.Demo.Tests.Services;

[Trait("Category", "Unit")]
public class DemoModeConfigurationTests
{
    [Fact]
    public void The_default_device_is_the_serial_of_the_seeded_primary_cgm()
    {
        new DemoModeConfiguration().Device.Should().Be(DemoCoverageSeeds.PrimaryCgmSerial);
    }
}
