using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class BolusKindTests
{
    [Fact]
    public void ANewBolus_IsManual()
    {
        var bolus = new Bolus();

        bolus.Kind.Should().Be(BolusKind.Manual);
        bolus.Automatic.Should().BeFalse();
    }

    [Fact]
    public void SettingAutomatic_MakesItAnAlgorithmBolus()
    {
        var bolus = new Bolus { Automatic = true };

        bolus.Kind.Should().Be(BolusKind.Algorithm);
    }

    [Fact]
    public void SettingKindAlgorithm_MakesItAutomatic()
    {
        var bolus = new Bolus { Kind = BolusKind.Algorithm };

        bolus.Automatic.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, BolusKind.Manual)]
    [InlineData(false, BolusKind.Algorithm)]
    public void OneSideSaysAutomatic_BothReadAutomatic_InEitherOrder(bool automatic, BolusKind kind)
    {
        var automaticFirst = new Bolus { Automatic = automatic, Kind = kind };
        var kindFirst = new Bolus { Kind = kind, Automatic = automatic };

        foreach (var bolus in new[] { automaticFirst, kindFirst })
        {
            bolus.Kind.Should().Be(BolusKind.Algorithm);
            bolus.Automatic.Should().BeTrue();
        }
    }

    [Fact]
    public void ABolusSentWithOnlyAutomatic_ReadsAsAnAlgorithmBolus()
    {
        var bolus = JsonSerializer.Deserialize<Bolus>("""{"insulin":0.4,"automatic":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        bolus.Kind.Should().Be(BolusKind.Algorithm);
    }
}
