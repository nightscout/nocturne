using FluentAssertions;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Mappers;

public class GlookoXtGlucoseUnitsTests
{
    private static GlookoXtRecord Sensor(double value) => new() { GlycemiaCgm = value };
    private static GlookoXtRecord Finger(double value) => new() { Glycemia = value };

    [Theory]
    [InlineData(GlucoseUnit.MgDl, 120, GlucoseUnit.MgDl)]
    [InlineData(GlucoseUnit.Mmol, 6.7, GlucoseUnit.Mmol)]
    [InlineData(GlucoseUnit.Mmol, 120, null)]
    [InlineData(GlucoseUnit.MgDl, 6.7, null)]
    public void TheUnitOfTheAccount_Stands_UnlessTheValuesProveItWrong(GlucoseUnit account, double sensor, GlucoseUnit? expected)
    {
        GlookoXtGlucoseUnits.Resolve(account, [Sensor(sensor), Finger(20)]).Should().Be(expected);
        GlookoXtGlucoseUnits.Resolve(account, [Finger(20)]).Should().Be(account);
    }

    [Fact]
    public void OneValueThatNoMmolReadingReaches_ProvesMgdl()
    {
        GlookoXtGlucoseUnits.Resolve(null, [Finger(20), Finger(120)]).Should().Be(GlucoseUnit.MgDl);
        GlookoXtGlucoseUnits.Resolve(null, [Sensor(40)]).Should().Be(GlucoseUnit.MgDl);
    }

    [Fact]
    public void ASensorValueBelowWhatASensorReportsInMgdl_ProvesMmol()
    {
        GlookoXtGlucoseUnits.Resolve(null, [Sensor(5.5), Finger(20)]).Should().Be(GlucoseUnit.Mmol);
    }

    /// <summary>20 is a severe low in mg/dL and a severe high in mmol/L.</summary>
    [Fact]
    public void LowFingersticksAlone_ProveNothing()
    {
        GlookoXtGlucoseUnits.Resolve(null, [Finger(20)]).Should().BeNull();
        GlookoXtGlucoseUnits.Resolve(null, []).Should().BeNull();
    }

    [Fact]
    public void ToMgdl_GivesWholeMgdl()
    {
        GlookoXtGlucoseUnits.ToMgdl(6.7, GlucoseUnit.Mmol).Should().Be(121);
        GlookoXtGlucoseUnits.ToMgdl(120.4, GlucoseUnit.MgDl).Should().Be(120);
    }
}
