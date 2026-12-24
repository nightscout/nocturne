using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class PumpModeReportTests
{
    [Theory]
    [InlineData("Closed Loop", PumpModeState.Automatic, false)]
    [InlineData("Zamknięta pętla", PumpModeState.Automatic, false)]
    [InlineData("Low Glucose Suspend", PumpModeState.Limited, false)]
    [InlineData("Open Loop", PumpModeState.Manual, false)]
    [InlineData("Pump disconnected", PumpModeState.Off, false)]
    [InlineData("Pompa odłączona", PumpModeState.Off, false)]
    [InlineData("Pump suspended", null, true)]
    [InlineData("Pompa wstrzymana", null, true)]
    [InlineData("Loop suspended", null, false)]
    [InlineData("Loop suspended by DST", null, false)]
    [InlineData("Disabled loop", null, false)]
    [InlineData("Superbolus", null, false)]
    public void AnAapsTextSaysTheModeAndWhetherThePumpIsSuspended(string text, PumpModeState? mode, bool suspended)
    {
        var snapshot = new PumpSnapshot { PumpStatus = text };

        PumpModeReport.Of(snapshot).Should().Be(new PumpModeReport(mode));
        snapshot.SaysSuspended().Should().Be(suspended);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("suspended")]
    [InlineData("closed loop")]
    public void AnotherTextIsUnknownAndSaysNothingOfASuspension(string text)
    {
        var snapshot = new PumpSnapshot { PumpStatus = text };

        PumpModeReport.Of(snapshot).Should().Be(new PumpModeReport(null, Unknown: true));
        snapshot.SaysSuspended().Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void NoTextSaysNothing(string? text)
    {
        var snapshot = new PumpSnapshot { PumpStatus = text };

        PumpModeReport.Of(snapshot).Should().BeNull();
        snapshot.SaysSuspended().Should().BeNull();
    }

    [Theory]
    [InlineData("Automatic", PumpModeState.Automatic)]
    [InlineData("manual", PumpModeState.Manual)]
    [InlineData("0", null)]
    [InlineData("Automatic, Manual", null)]
    [InlineData("Suspended", null)]
    public void TheModeAConnectorSetIsReadBeforeTheText(string mode, PumpModeState? expected) =>
        PumpModeReport.Of(mode, "Pump disconnected").Should().Be(expected is null ? null : new PumpModeReport(expected));

    [Fact]
    public void TheFlagAnUploaderSetsIsReadBeforeTheText() =>
        new PumpSnapshot { Suspended = false, PumpStatus = "Pump suspended" }.SaysSuspended().Should().BeFalse();

    [Fact]
    public void EveryListedTextIsAskedForByOneQueryListOnly() =>
        PumpSnapshotSuspension.SuspendedTexts.Concat(PumpSnapshotSuspension.DeliveringTexts)
            .Should().BeEquivalentTo(OrefClosedLoop.AapsPumpStatuses.Keys);
}
