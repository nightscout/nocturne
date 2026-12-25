using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ExtendedBolusPartTests
{
    private static ExtendedBolusPart? Of(string fields) => ExtendedBolusPart.Of(
        JsonSerializer.Deserialize<Treatment>($$"""{"eventType":"Combo Bolus",{{fields}}}""")!);

    [Theory]
    [InlineData("\"relative\":1,\"duration\":90", 1, 90)]
    [InlineData("\"relative\":1,\"duration\":1,\"durationInMilliseconds\":90000", 1, 1.5)]
    [InlineData("\"relative\":1,\"durationInMilliseconds\":5400000", 1, 90)]
    [InlineData("\"enteredinsulin\":2,\"splitExt\":25,\"duration\":30", 1, 30)]
    [InlineData("\"enteredinsulin\":2,\"splitNow\":75,\"duration\":30", 1, 30)]
    public void It_is_read_from_the_rate_or_the_split(string fields, double rate, double minutes) =>
        Of(fields).Should().Be(new ExtendedBolusPart(rate, (long)(minutes * 60_000)));

    /// <summary>A patch names the duration alone and echoes the milliseconds it was served.</summary>
    [Fact]
    public void An_edit_of_the_duration_alone_changes_its_length()
    {
        var served = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Combo Bolus","relative":1,"duration":30,"durationInMilliseconds":5400000}""")!;

        served.SettleEditedLength(["duration"]);

        ExtendedBolusPart.Of(served).Should().Be(new ExtendedBolusPart(1, 1_800_000));
    }

    [Theory]
    [InlineData("\"insulin\":2")]
    [InlineData("\"relative\":1")]
    [InlineData("\"relative\":1,\"duration\":0")]
    [InlineData("\"relative\":-1,\"duration\":30")]
    [InlineData("\"duration\":30,\"enteredinsulin\":2,\"splitNow\":100,\"splitExt\":0")]
    [InlineData("\"duration\":30,\"enteredinsulin\":2")]
    [InlineData("\"relative\":1,\"duration\":1e300")]
    [InlineData("\"relative\":1,\"duration\":1441")]
    public void A_bolus_that_does_not_say_what_ran_for_how_long_has_none(string fields) =>
        Of(fields).Should().BeNull();

    [Fact]
    public void Only_a_combo_bolus_has_one() =>
        ExtendedBolusPart.Of(new Treatment { EventType = "Temp Basal", Relative = 1, Duration = 30 }).Should().BeNull();
}
