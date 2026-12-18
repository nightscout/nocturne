using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientInsulinConcentrationTests
{
    [Fact]
    public void AnInsulinSentWithNoConcentrationHoldsNone() =>
        JsonSerializer.Deserialize<PatientInsulin>("""{"name":"Humalog"}""", JsonSerializerOptions.Web)!
            .Concentration.Should().BeNull();
}
