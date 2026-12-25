using FluentAssertions;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// <see cref="OfflineMarkers"/>: when an <c>OpenAPS Offline</c> ends, and which running mode ends a loop disabled with
/// no end, as Nightscout v15.0.9 reads them (<c>ddata.normalizeAapsRunningModes</c>).
/// </summary>
public class OfflineMarkersTests
{
    private const double TenYears = 3650 * 24 * 60;
    private static readonly long Start = new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static Treatment Marker(string? mode, double? duration, int at = 0, string? enteredBy = "AAPS", string? pumpSerial = null) => new()
    {
        EventType = TreatmentTypes.OpenApsOffline,
        Mills = Start + at * 60_000L,
        Duration = duration,
        EnteredBy = enteredBy,
        PumpSerial = pumpSerial,
        AdditionalProperties = mode is null ? null : new() { ["mode"] = mode },
    };

    private static double[] LengthsOf(params Treatment[] treatments) =>
        [.. OfflineMarkers.CutAtRunningModes(treatments, Copy).Select(t => t.Duration ?? 0)];

    private static Treatment Copy(Treatment t) => new()
    {
        EventType = t.EventType, Mills = t.Mills, EnteredBy = t.EnteredBy, AdditionalProperties = t.AdditionalProperties,
    };

    [Theory]
    [InlineData(null, 30.0, 30.0)]
    [InlineData("SUSPENDED_BY_USER", 30.0, 30.0)]
    [InlineData("DISCONNECTED_PUMP", 12.5, 12.5)]
    [InlineData(null, 0.0, 0.0)]
    [InlineData(null, null, 0.0)]
    [InlineData(null, -5.0, 0.0)]
    [InlineData("CLOSED_LOOP", 30.0, 0.0)]
    [InlineData("OPEN_LOOP", TenYears, 0.0)]
    [InlineData("DISABLED_LOOP", TenYears - 1, TenYears - 1)]
    [InlineData("DISABLED_LOOP", TenYears, null)]
    [InlineData("DISABLED_LOOP", 9223372036854775807.0 / 60_000, null)]
    public void AMarkerEndsAfterItsLength_UnlessTheLoopRunsOrIsOffWithNoEnd(string? mode, double? duration, double? ends)
    {
        OfflineMarkers.EndOf(Marker(mode, duration)).Should().Be(
            ends is { } minutes ? DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime.AddMinutes(minutes) : null);
    }

    [Fact]
    public void ALengthSentOnlyInMillisecondsIsRead()
    {
        var marker = Marker("SUSPENDED_BY_USER", null);
        marker.DurationInMilliseconds = 90_000;

        OfflineMarkers.EndOf(marker).Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(Start + 90_000).UtcDateTime);
    }

    [Theory]
    [InlineData("CLOSED_LOOP", LoopSuspensionState.Running)]
    [InlineData("OPEN_LOOP", LoopSuspensionState.Running)]
    [InlineData("CLOSED_LOOP_LGS", LoopSuspensionState.Running)]
    [InlineData("DISABLED_LOOP", LoopSuspensionState.Suspended)]
    [InlineData("SUPER_BOLUS", LoopSuspensionState.Suspended)]
    [InlineData("UNKNOWN", LoopSuspensionState.Suspended)]
    [InlineData(null, LoopSuspensionState.Suspended)]
    public void OnlyAModeThatRunsTheLoopIsRunning(string? mode, LoopSuspensionState state) =>
        OfflineMarkers.StateOf(Marker(mode, 30)).Should().Be(state);

    [Fact]
    public void ALoopDisabledWithNoEnd_EndsAtTheFirstRunningModeAfterIt()
    {
        var disabled = Marker("DISABLED_LOOP", TenYears);

        LengthsOf(Marker("CLOSED_LOOP", 0, at: 90), Marker("OPEN_LOOP", 0, at: 60), disabled, Marker("CLOSED_LOOP", 0, at: -10))
            .Should().Equal(0, 0, 60, 0);

        disabled.Duration.Should().Be(TenYears, "the treatment read is not the one cut");
    }

    [Fact]
    public void ACutTreatmentHoldsItsLengthAndItsEndAsNightscoutsDoes()
    {
        var cut = OfflineMarkers.CutAtRunningModes([Marker("DISABLED_LOOP", TenYears), Marker("CLOSED_LOOP", 0, at: 60)], Copy)[0];

        (cut.DurationInMilliseconds, cut.EndMills).Should().Be((3_600_000, Start + 3_600_000));
    }

    [Fact]
    public void ALoopDisabledWithAnEndlessOriginalLength_EndsAtARunningModeToo()
    {
        var disabled = Marker("DISABLED_LOOP", 120);
        disabled.OriginalDuration = long.MaxValue;

        LengthsOf(disabled, Marker("CLOSED_LOOP", 0, at: 60)).Should().Equal(60, 0);
    }

    [Fact]
    public void ASuspensionDoesNotEndADisabledLoop() =>
        LengthsOf(Marker("DISABLED_LOOP", TenYears), Marker("SUSPENDED_BY_USER", 30, at: 60)).Should().Equal(TenYears, 30);

    [Fact]
    public void ALoopDisabledForAWhile_KeepsItsLength() =>
        LengthsOf(Marker("DISABLED_LOOP", 120), Marker("CLOSED_LOOP", 0, at: 60)).Should().Equal(120, 0);

    [Fact]
    public void ARunningModeAtTheSameInstantEndsNothing_AndTheNextOneDoes() =>
        LengthsOf(Marker("DISABLED_LOOP", TenYears), Marker("CLOSED_LOOP", 0), Marker("CLOSED_LOOP", 0, at: 5))
            .Should().Equal(5, 0, 0);

    [Fact]
    public void ARunningModeOfAnotherUploaderEndsNothing()
    {
        LengthsOf(Marker("DISABLED_LOOP", TenYears), Marker("CLOSED_LOOP", 0, at: 60, enteredBy: "other"))
            .Should().Equal(TenYears, 0);
        LengthsOf(Marker("DISABLED_LOOP", TenYears, pumpSerial: "1"), Marker("CLOSED_LOOP", 0, at: 60, pumpSerial: "2"))
            .Should().Equal(TenYears, 0);
    }

    [Fact]
    public void AnInvalidRunningModeEndsNothing()
    {
        var running = Marker("CLOSED_LOOP", 0, at: 60);
        running.IsValid = false;

        LengthsOf(Marker("DISABLED_LOOP", TenYears), running).Should().Equal(TenYears, 0);
    }
}
