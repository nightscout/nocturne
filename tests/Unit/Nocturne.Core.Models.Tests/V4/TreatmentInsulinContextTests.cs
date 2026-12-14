using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class TreatmentInsulinContextTests
{
    [Fact]
    public void From_CopiesEveryFieldOfThePatientInsulin()
    {
        var insulin = new PatientInsulin
        {
            Id = Guid.CreateVersion7(),
            Name = "Fiasp",
            Dia = 3.5,
            Peak = 55,
            Curve = "ultra-rapid",
            Concentration = 200,
        };

        TreatmentInsulinContext.From(insulin).Should().Be(new TreatmentInsulinContext
        {
            PatientInsulinId = insulin.Id,
            InsulinName = "Fiasp",
            Dia = 3.5,
            Peak = 55,
            Curve = "ultra-rapid",
            Concentration = 200,
        });
    }

    [Fact]
    public void From_AnInsulinWithNoConcentrationGivesAContextWithNone() =>
        TreatmentInsulinContext.From(new PatientInsulin { Name = "Fiasp" }).Concentration.Should().BeNull();

    [Theory]
    [InlineData("NovoRapid (Insulin Aspart)", 4.0, 75, "rapid-acting", true)]
    [InlineData("NovoLog®", 4.0, 75, "rapid-acting", true)]
    [InlineData("Fiasp (Faster Aspart)", 3.5, 55, "ultra-rapid", true)]
    [InlineData("NovoRapid (Insulin Aspart)", 0.0, 0, "rapid-acting", true)]
    [InlineData("Mystery insulin", 0.0, 0, "rapid-acting", true)]
    [InlineData("NovoRapid (Insulin Aspart)", 4.5, 75, "rapid-acting", false)]
    [InlineData("NovoRapid (Insulin Aspart)", 4.0, 80, "rapid-acting", false)]
    [InlineData("NovoRapid (Insulin Aspart)", 4.0, 75, "ultra-rapid", false)]
    [InlineData("Mystery insulin", 4.0, 75, "rapid-acting", false)]
    [InlineData("Fiasp (Faster Aspart)", 4.0, 75, "rapid-acting", false)]
    public void HoldsNoCurveOfItsOwn_IsTrueForAnActionTimeNotSetOrTheCatalogueDefaultOfItsFormulation(
        string name, double dia, int peak, string curve, bool expected)
    {
        var context = new TreatmentInsulinContext { InsulinName = name, Dia = dia, Peak = peak, Curve = curve };

        context.HoldsNoCurveOfItsOwn().Should().Be(expected);
    }

    [Fact]
    public void From_KeepsAnActionTimeThatIsNotSet()
    {
        var context = TreatmentInsulinContext.From(new PatientInsulin { Id = Guid.CreateVersion7(), Name = "Custom Rapid" });

        context.Dia.Should().Be(0);
        context.Peak.Should().Be(0);
    }
}
