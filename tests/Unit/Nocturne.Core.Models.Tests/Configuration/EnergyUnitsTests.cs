using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests.Configuration;

[Trait("Category", "Unit")]
public class EnergyUnitsTests
{
    [Fact]
    public void Every_region_format_is_served_with_its_unit_by_wire_name()
    {
        var served = JsonSerializer.SerializeToElement(
            new DisplayPreferenceOptionsMetadata(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var units = served.GetProperty("regionEnergyUnits").EnumerateArray().ToDictionary(
            entry => entry.GetProperty("regionFormat").GetString()!,
            entry => entry.GetProperty("energyUnit").GetString());

        units.Keys.Should().BeEquivalentTo(EnumWireNames.Names(typeof(RegionFormatPreference)));
        units.Where(entry => entry.Value == "kJ").Select(entry => entry.Key)
            .Should().BeEquivalentTo("en-AU", "en-NZ", "en-ZA");
        units.Values.Should().OnlyContain(unit => unit == "kJ" || unit == "kcal");
    }
}
