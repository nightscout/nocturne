using System.Reflection;
using System.Text.Json;
using Nocturne.Core.Oref;
using Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Devices;

/// <summary>
/// What oref is sent for a profile, serialized with the options <see cref="OrefService"/> uses. They
/// are private and every call that uses them goes to the native library, so the test reads them by
/// reflection.
/// </summary>
public class OrefProfileSerializationTests
{
    private static readonly JsonSerializerOptions ServiceOptions =
        (JsonSerializerOptions)typeof(OrefService)
            .GetField("JsonOptions", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    [Fact]
    public void AProfileWithNoCarbRatio_IsSentWithNoCarbRatioKey()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 4.0, CarbRatio = null }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("carbRatio", out _).Should().BeFalse();
    }

    [Fact]
    public void AProfileWithACarbRatio_IsSentWithIt()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 4.0, CarbRatio = 12.5 }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("carbRatio").GetDouble().Should().Be(12.5);
    }

    [Fact]
    public void AnInsulinsPeak_IsSentUnderEachKeyOrefReadsItFrom()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 5, Peak = 55 }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("peak").GetInt32().Should().Be(55);
        document.RootElement.GetProperty("insulinPeakTime").GetInt32().Should().Be(55);
        document.RootElement.GetProperty("useCustomPeakTime").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void WithNoPeak_OrefIsLeftOnThePeakOfItsCurve()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 5, Curve = "ultra-rapid" }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("peak", out _).Should().BeFalse();
        document.RootElement.TryGetProperty("insulinPeakTime", out _).Should().BeFalse();
        document.RootElement.GetProperty("useCustomPeakTime").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void OrefsCob_IsReadFromTheKeyItAnswersIn()
    {
        JsonSerializer.Deserialize<Nocturne.Core.Oref.Models.CobResult>("""{"mealCob":23.2,"carbsAbsorbed":36.8}""", ServiceOptions)!.Cob.Should().Be(23.2);
        JsonSerializer.Deserialize<Nocturne.Core.Oref.Models.CobResult>("""{"carbsAbsorbed":36.8}""", ServiceOptions)!.Cob.Should().BeNull();
    }
}
