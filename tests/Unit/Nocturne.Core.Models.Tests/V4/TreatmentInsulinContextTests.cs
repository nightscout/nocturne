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
    public void From_KeepsAnActionTimeThatIsNotSet()
    {
        var context = TreatmentInsulinContext.From(new PatientInsulin { Id = Guid.CreateVersion7(), Name = "Custom Rapid" });

        context.Dia.Should().Be(0);
        context.Peak.Should().Be(0);
    }
}
