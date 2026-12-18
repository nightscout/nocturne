using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientInsulinInventedGlookoCurveTests
{
    [Theory]
    [InlineData(4.0, 75, "rapid-acting")]
    [InlineData(24.0, 480, "bilinear")]
    public void AnInsulinWithNoFormulationHoldingAnInventedCurveIsRecognised(double dia, int peak, string curve)
    {
        Insulin(dia, peak, curve).HoldsAnInventedGlookoCurve().Should().BeTrue();
    }

    [Theory]
    [InlineData(4.0, 75, "rapid-acting")]
    [InlineData(24.0, 480, "bilinear")]
    public void AnInsulinWithNoConcentrationIsNotTheOneAnEarlierReleaseStoredAt100(double dia, int peak, string curve)
    {
        Insulin(dia, peak, curve, null).HoldsAnInventedGlookoCurve().Should().BeFalse();
    }

    [Theory]
    [InlineData(4.0, 75, "rapid-acting", 100, "humalog")]
    [InlineData(4.0, 75, "rapid-acting", 200, null)]
    [InlineData(4.5, 75, "rapid-acting", 100, null)]
    [InlineData(4.0, 65, "rapid-acting", 100, null)]
    [InlineData(4.0, 75, "ultra-rapid", 100, null)]
    [InlineData(24.0, 480, "bilinear", 100, "lantus")]
    [InlineData(24.0, 480, "bilinear", 300, null)]
    [InlineData(20.0, 480, "bilinear", 100, null)]
    [InlineData(24.0, 300, "bilinear", 100, null)]
    [InlineData(24.0, 480, "rapid-acting", 100, null)]
    [InlineData(4.0, 480, "bilinear", 100, null)]
    public void AnInsulinMissingAnyPartOfAnInventedCurveIsNot(
        double dia, int peak, string curve, int? concentration, string? formulationId)
    {
        Insulin(dia, peak, curve, concentration, formulationId).HoldsAnInventedGlookoCurve().Should().BeFalse();
    }

    [Theory]
    [InlineData(4.5, 80, "rapid-acting", null, true)]
    [InlineData(4.0, 75, "rapid-acting", "novorapid", true)]
    [InlineData(0.0, 0, "rapid-acting", null, false)]
    [InlineData(0.0, 0, "rapid-acting", "novorapid", false)]
    [InlineData(4.0, 75, "rapid-acting", null, false)]
    [InlineData(24.0, 480, "bilinear", null, false)]
    public void AnInsulinHoldsACurveThePersonSetOnlyWithAnActionTimeThatWasNotInvented(
        double dia, int peak, string curve, string? formulationId, bool expected)
    {
        Insulin(dia, peak, curve, 100, formulationId).HoldsACurveThePersonSet().Should().Be(expected);
    }

    private static PatientInsulin Insulin(
        double dia, int peak, string curve, int? concentration = 100, string? formulationId = null) =>
        new() { Dia = dia, Peak = peak, Curve = curve, Concentration = concentration, FormulationId = formulationId };
}
