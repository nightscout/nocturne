using System.Text.Json;
using System.Text.RegularExpressions;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The shape a fact reaches the view in. <c>report-value-text.test.ts</c> of the charts package writes these shapes for
/// a reader.
/// </summary>
[Trait("Category", "Unit")]
public partial class ReportFactTests
{
    private static string Json(ReportFact fact) => JsonSerializer.Serialize(fact, JsonSerializerOptions.Web);

    [GeneratedRegex(@"\d\.\d")]
    private static partial Regex Decimal();

    /// <summary>No fact of <paramref name="facts"/> has a decimal figure in the words around its numbers.</summary>
    internal static void ShouldCarryTheirNumbers(IEnumerable<ReportFact> facts)
    {
        foreach (var fact in facts)
            foreach (var text in new[] { fact.ValueText, fact.NoteText }.OfType<ReportText>())
                (text.Parts ?? [new ReportTextPart(text.Text)]).Where(p => p.Text is not null)
                    .Should().NotContain(p => Decimal().IsMatch(p.Text!), $"the view cannot write \"{text}\" of {fact.Label} for its reader");
    }

    [Theory]
    [InlineData(true, """{"label":"Mean","value":"10.0","valueParts":[{"number":10,"minPlaces":1,"maxPlaces":1}],"unit":"mmol/L","note":null}""")]
    [InlineData(false, """{"label":"Mean","value":"180","valueParts":[{"number":180,"minPlaces":0,"maxPlaces":0}],"unit":"mg/dL","note":null}""")]
    public void A_glucose_fact_carries_its_number_in_the_display_unit(bool useMmol, string expected) =>
        JsonDocument.Parse(Json(ReportFacts.Glucose("Mean", 180.1, useMmol))).RootElement
            .Should().BeEquivalentTo(JsonDocument.Parse(expected).RootElement, o => o.ComparingByMembers<JsonElement>());

    [Fact]
    public void A_percent_fact_carries_its_number_and_its_notes_numbers()
    {
        var fact = ReportFacts.Percent("AID active", 42.46, $"over {new ReportNumber(97.5, Percent: true)} of the range");

        (fact.Value, fact.Unit, fact.Note).Should().Be(("42.5", "%", "over 97.5% of the range"));
        fact.ValueParts.Should().Equal(new ReportTextPart(null, 42.5, 0, 1));
        fact.NoteParts.Should().Equal(new ReportTextPart("over "), new ReportTextPart(null, 97.5, 0, 1, Percent: true), new ReportTextPart(" of the range"));
        Json(fact).Should().Contain("""{"number":97.5,"minPlaces":0,"maxPlaces":1,"percent":true}""");
    }

    [Theory]
    [InlineData(2.55, "+2.6")]
    [InlineData(-2.55, "-2.6")]
    [InlineData(0.04, "0")]
    [InlineData(-0.04, "0")]
    public void A_signed_figure_has_a_plus_above_zero_and_no_sign_where_it_rounds_to_zero(double value, string expected)
    {
        var fact = ReportFacts.Figure("Change", value, "kg", signed: true);

        fact.Value.Should().Be(expected);
        double.IsNegative(fact.ValueParts!.Single().Number!.Value).Should().Be(expected.StartsWith('-'));
    }

    [Fact]
    public void A_figure_keeps_the_places_its_format_names()
    {
        ReportFacts.Figure("r", 0.5, format: "0.00").Should().Match<ReportFact>(f => f.Value == "0.50"
            && f.ValueParts!.Single() == new ReportTextPart(null, 0.5, 2, 2, false, false));
        ReportFacts.Figure("HbA1c", 7, "%", "0.0#").Should().Match<ReportFact>(f => f.Value == "7.0"
            && f.ValueParts!.Single() == new ReportTextPart(null, 7, 1, 2, false, false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_figure_the_data_does_not_give_is_a_dash_and_no_number(double? value)
    {
        var fact = ReportFacts.Percent("Below range", value);

        fact.Value.Should().Be("–");
        Json(fact).Should().NotContain("valueParts");
    }

    [Fact]
    public void Words_carry_no_parts()
    {
        var fact = new ReportFact("Sensor age", ReportText.Words("new"), null, ReportText.Words("now"));

        (fact.Value, fact.Note, fact.ValueParts, fact.NoteParts).Should().Be(("new", "now", null, null));
    }

    [Fact]
    public void A_comparison_carries_both_ends_and_the_change()
    {
        var fact = PeriodComparisonDataset.FactsOf([new Dictionary<string, object?>
        {
            ["metric"] = "mean", ["label"] = "Mean", ["unit"] = "mmol/L", ["a"] = 8.5, ["b"] = 10.0, ["delta"] = 1.5, ["verdict"] = "higher",
        }]).Single();

        (fact.Value, fact.Note).Should().Be(("8.5 to 10.0", "+1.5 mmol/L, higher"));
        fact.ValueParts!.Select(p => p.Number).Should().Equal(8.5, null, 10);
        fact.NoteParts![0].Should().Be(new ReportTextPart(null, 1.5, 1, 1, Signed: true));
    }

    [Fact]
    public void The_functions_that_build_a_datasets_facts_leave_no_decimal_in_words()
    {
        var delivered = new List<BasalPoint> { new() { Timestamp = 0, Rate = 0.85, ScheduledRate = 0.95 }, new() { Timestamp = 1, Rate = 1.25, ScheduledRate = 1.05 } };
        var facts = BasalDeliveryDataset.FactsOf(delivered, therapy: true);

        facts.Single(f => f.Label == "Scheduled").Value.Should().Be("0.95-1.05");
        ShouldCarryTheirNumbers(facts);
        ShouldCarryTheirNumbers(GlucoseStatisticsDataset.FactsOf(new Dictionary<string, object?>
        {
            ["readings"] = 288,
            ["timeInRangePercent"] = 71.4,
            ["timeBelow"] = 2.5,
            ["timeAbove"] = 26.1,
            ["mean"] = 8.4,
            ["gmi"] = 6.9,
            ["cv"] = 33.3,
            ["targetLow"] = 3.9,
            ["targetHigh"] = 10.0,
        }, useMmol: true));
    }
}
