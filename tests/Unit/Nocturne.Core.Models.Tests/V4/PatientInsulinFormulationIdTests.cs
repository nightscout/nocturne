using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientInsulinFormulationIdTests
{
    [Fact]
    public void AnEmptyFormulationIdIsStoredAsNull() =>
        new PatientInsulin { FormulationId = "" }.FormulationId.Should().BeNull();

    [Fact]
    public void AFormulationIdOfCustomIsStoredAsNull() =>
        new PatientInsulin { FormulationId = "custom" }.FormulationId.Should().BeNull();

    [Fact]
    public void AFormulationIdOfCustomInABodyIsReadAsNull() =>
        JsonSerializer.Deserialize<PatientInsulin>("""{"formulationId":"custom"}""", JsonSerializerOptions.Web)!
            .FormulationId.Should().BeNull();

    [Fact]
    public void AnInsulinSentWithNoConcentrationHoldsNone() =>
        JsonSerializer.Deserialize<PatientInsulin>("""{"name":"Humalog"}""", JsonSerializerOptions.Web)!
            .Concentration.Should().BeNull();

    [Fact]
    public void AnEmptyFormulationIdInABodyIsReadAsNull() =>
        JsonSerializer.Deserialize<PatientInsulin>("""{"formulationId":""}""", JsonSerializerOptions.Web)!
            .FormulationId.Should().BeNull();

    [Fact]
    public void AFormulationIdIsKept() =>
        new PatientInsulin { FormulationId = "humalog" }.FormulationId.Should().Be("humalog");
}
