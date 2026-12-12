using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class OrefClosedLoopTests
{
    [Theory]
    [InlineData("closed", true)]
    [InlineData("lowGlucoseSuspend", true)]
    [InlineData("open", false)]
    [InlineData("basalTesting", false)]
    [InlineData("Closed", null)]
    [InlineData("", null)]
    [InlineData("somethingNew", null)]
    [InlineData(null, null)]
    public void FromTrioDosingMode_ReadsOnlyTheModesTrioSends(string? mode, bool? expected) =>
        OrefClosedLoop.FromTrioDosingMode(mode).Should().Be(expected);

    [Theory]
    [InlineData("Closed Loop", true)]
    [InlineData("Boucle Fermée", true)]
    [InlineData("Zamknięta pętla", true)]
    [InlineData("Loop chiuso", true)]
    [InlineData("Low Glucose Suspend", true)]
    [InlineData("Sospensione a glicemia bassa (LGS)", true)]
    [InlineData("Open Loop", false)]
    [InlineData("Boucle Ouverte", false)]
    [InlineData("Otwarta pętla", false)]
    [InlineData("Disabled loop", false)]
    [InlineData("Loop suspended", false)]
    [InlineData("Loop suspended by DST", false)]
    [InlineData("Boucle suspendue par le changement d'heure", false)]
    [InlineData("Pump suspended", false)]
    [InlineData("Pompa wstrzymana", false)]
    [InlineData("Pump disconnected", false)]
    [InlineData("Pompa odłączona", false)]
    [InlineData("Superbolus", false)]
    public void FromAapsPumpStatus_ReadsTheRunningModeInEachLanguage(string status, bool expected) =>
        OrefClosedLoop.FromAapsPumpStatus(status).Should().Be(expected);

    [Theory]
    [InlineData("closed loop")]
    [InlineData(" Closed Loop")]
    [InlineData("Closed Loop ")]
    [InlineData("Loop closed or not")]
    [InlineData("Normal")]
    [InlineData("")]
    [InlineData(null)]
    public void FromAapsPumpStatus_ReadsAStringThatIsNotAModeExactlyAsUnknown(string? status) =>
        OrefClosedLoop.FromAapsPumpStatus(status).Should().BeNull();
}
