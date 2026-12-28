using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

/// <summary>
/// A boxed <c>double</c> read through its text is written and read in the server's culture; reading only
/// that text as invariant turns 0.8 into nothing on a server that writes "0,8".
/// </summary>
[Trait("Category", "Unit")]
public class OverrideNumberCultureTests
{
    public static TheoryData<object, object, object> Forms => new()
    {
        { 0.8, 5.5, 7.2 },
        { "0.8", "5.5", "7.2" },
        { Json("0.8"), Json("5.5"), Json("7.2") },
        { Json("\"0.8\""), Json("\"5.5\""), Json("\"7.2\"") },
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public void AnOverrideKeepsItsDecimalsOnAServerThatWritesADecimalComma(object multiplier, object min, object max)
    {
        using var _ = new CultureScope("de-DE");

        var projected = Projected(new()
        {
            ["multiplier"] = multiplier,
            ["currentCorrectionRange.minValue"] = min,
            ["currentCorrectionRange.maxValue"] = max,
        });

        projected.Multiplier.Should().Be(0.8);
        projected.CurrentCorrectionRange!.MinValue.Should().Be(5.5);
        projected.CurrentCorrectionRange.MaxValue.Should().Be(7.2);
    }

    [Theory]
    [InlineData("currentCorrectionRange.minValue", "currentCorrectionRange.maxValue")]
    [InlineData("currentCorrectionRange.maxValue", "currentCorrectionRange.minValue")]
    public void ACorrectionRangeWithOneReadableBoundIsNoRange(string readable, string unreadable)
    {
        Projected(new() { [readable] = 5.5, [unreadable] = "7,2" }).CurrentCorrectionRange.Should().BeNull();
    }

    private static OverrideStatus Projected(Dictionary<string, object> metadata)
    {
        var status = new DeviceStatus();
        DeviceStatusProjectionService.ProjectOverrideData(status, new StateSpan { Metadata = metadata });
        return status.Override!;
    }

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
