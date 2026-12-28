using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>What <see cref="PumpStoredColumns.AapsReportOf"/> reads of a stored pump status.</summary>
[Trait("Category", "Unit")]
public class AapsPumpReportTests
{
    private static AapsPumpReport Of(string stored) =>
        PumpStoredColumns.AapsReportOf(JsonSerializer.Deserialize<Dictionary<string, object?>>(stored));

    [Fact]
    public void A_status_from_aaps_gives_its_rate_profile_and_contact_as_sent()
    {
        Of("""
            { "BaseBasalRate": 0.85, "ActiveProfile": "Day (110%)@@@@@1700000000000", "LastBolus": "14.11.23 10:00",
              "uploaded:pump": { "status": { "timestamp": "2026-08-01T12:00:00Z" } } }
            """)
            .Should().Be(new AapsPumpReport(
                0.85, "Day (110%)@@@@@1700000000000", new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.0")]
    [InlineData("-1")]
    [InlineData("\"1.2\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("1e999")]
    public void A_rate_that_is_0_or_not_a_number_is_unknown(string rate)
    {
        Of($$"""{ "BaseBasalRate": {{rate}}, "ActiveProfile": "Day" }""").Should().Be(new AapsPumpReport(null, "Day", null));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("5")]
    [InlineData("null")]
    public void A_profile_that_is_not_a_name_is_unknown(string profile)
    {
        Of($$"""{ "BaseBasalRate": 1, "ActiveProfile": {{profile}} }""").Should().Be(new AapsPumpReport(1, null, null));
    }

    [Fact]
    public void A_profile_name_longer_than_its_column_is_cut()
    {
        var length = ColumnLengths.PumpSnapshot.ActiveProfileName;

        Of($$"""{ "ActiveProfile": "{{new string('a', length + 1)}}" }""").ActiveProfileName.Should().Be(new string('a', length));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{ "uploaded:pump": { "status": { "timestamp": "2026-08-01T12:00:00Z" } } }""")]
    public void A_status_with_no_extended_gives_nothing(string stored)
    {
        Of(stored).Should().Be(default(AapsPumpReport));
    }
}
