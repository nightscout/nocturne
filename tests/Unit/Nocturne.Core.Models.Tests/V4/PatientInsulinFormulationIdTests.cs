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
    public void AnEmptyFormulationIdInABodyIsReadAsNull() =>
        JsonSerializer.Deserialize<PatientInsulin>("""{"formulationId":""}""", JsonSerializerOptions.Web)!
            .FormulationId.Should().BeNull();

    [Theory]
    [InlineData("""{"formulationId":"custom"}""")]
    [InlineData("""{"formulationId":"custom","isOwnInsulin":true}""")]
    public void TheRetiredCustomFormulationIdIsStoredAsNullAndSetsTheOwnInsulinFlag(string body)
    {
        var insulin = JsonSerializer.Deserialize<PatientInsulin>(body, JsonSerializerOptions.Web)!;

        insulin.FormulationId.Should().BeNull();
        insulin.IsOwnInsulin.Should().BeTrue();
    }

    [Fact]
    public void TheOwnInsulinFlagCanBeClearedByAWrite()
    {
        var insulin = new PatientInsulin { IsOwnInsulin = true };

        insulin.IsOwnInsulin = false;

        insulin.IsOwnInsulin.Should().BeFalse();
    }

    [Fact]
    public void ACatalogueFormulationIdLeavesTheOwnInsulinFlagOff()
    {
        var insulin = new PatientInsulin { FormulationId = "humalog" };

        insulin.IsOwnInsulin.Should().BeFalse();
        new PatientInsulin().IsOwnInsulin.Should().BeFalse();
    }

    [Fact]
    public void AFormulationIdIsKept() =>
        new PatientInsulin { FormulationId = "humalog" }.FormulationId.Should().Be("humalog");
}
