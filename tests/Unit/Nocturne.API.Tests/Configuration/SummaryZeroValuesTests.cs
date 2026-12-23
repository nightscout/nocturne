using System.Text.Json;
using Nocturne.API.Configuration;

namespace Nocturne.API.Tests.Configuration;

/// <summary>
/// The legacy options leave out default values, which on these two would turn a suspension and a cancelled
/// target into unknowns.
/// </summary>
[Trait("Category", "Unit")]
public class SummaryZeroValuesTests
{
    [Fact]
    public void AZeroTempBasal_IsWrittenWithItsRate() =>
        Json(new SummaryTempBasal { Start = 1, Duration = 1800, Absolute = 0 })
            .GetProperty("absolute").GetDouble().Should().Be(0);

    [Fact]
    public void ACancelledTarget_IsWrittenWithItsZeroDuration() =>
        Json(new SummaryTarget { Mills = 1, Duration = 0 })
            .GetProperty("duration").GetInt32().Should().Be(0);

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, NightscoutJsonOptions.Create());
}
