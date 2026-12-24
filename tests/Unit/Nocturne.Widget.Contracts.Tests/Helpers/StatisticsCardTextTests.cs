using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Widget.Contracts.Helpers;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Helpers;

public class StatisticsCardTextTests
{
    [Theory]
    [InlineData("""{"withheldParts":["Glucose","Treatments"]}""", "Not available with your access")]
    [InlineData("""{"withheldParts":["Treatments"]}""", "Not enough recent data.")]
    [InlineData("""{"withheldParts":[]}""", "Not enough recent data.")]
    [InlineData("{}", "Not enough recent data.")]
    [InlineData("null", "Not enough recent data.")]
    public void ACardWithNoFigures_SaysWhetherTheGlucoseIsNotShared(string period, string text) =>
        StatisticsCardText.Empty(JsonSerializer.Deserialize<PeriodStatistics>(period, JsonSerializerOptions.Web))
            .Should().Be(text);
}
