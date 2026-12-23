using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Serializers;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>Every reading is taken on a server whose culture writes a decimal comma and groups with a point.</summary>
[Trait("Category", "Unit")]
public sealed class SourceNumberTests : IDisposable
{
    private readonly CultureInfo _before = CultureInfo.CurrentCulture;

    public SourceNumberTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

    public void Dispose() => CultureInfo.CurrentCulture = _before;

    [Theory]
    [InlineData("0,8", 0.8)]
    [InlineData("12,5", 12.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("-0,5", -0.5)]
    [InlineData("1,234", 1.234)]
    [InlineData("1.234", 1.234)]
    [InlineData(" 7 ", 7)]
    [InlineData("1,5e1", 15)]
    [InlineData("0", 0)]
    public void ACommaOrAPointIsTheDecimalSeparator(string text, double expected)
    {
        SourceNumber.TryParse(text, out var value).Should().BeTrue();

        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("1.234,5")]
    [InlineData("1,234.5")]
    [InlineData("1,2,3")]
    [InlineData("1.2.3")]
    [InlineData("LOW")]
    [InlineData("(5)")]
    [InlineData("¤5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ATextThatIsNoOneNumberIsRefused(string? text)
    {
        SourceNumber.TryParse(text, out var value).Should().BeFalse();
        value.Should().Be(0);

        SourceNumber.TryParseInvariant(text, out var invariant).Should().BeFalse();
        invariant.Should().Be(0);
    }

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("-0.5", -0.5)]
    [InlineData("1.234", 1.234)]
    [InlineData("1.5e1", 15)]
    [InlineData(" 7 ", 7)]
    public void InvariantTextHasADecimalPoint(string text, double expected)
    {
        SourceNumber.TryParseInvariant(text, out var value).Should().BeTrue();

        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("1,5")]
    [InlineData("1,234")]
    public void ACommaIsNoPartOfInvariantText(string text) =>
        SourceNumber.TryParseInvariant(text, out _).Should().BeFalse();

    public static TheoryData<object?, double?> BoxedValues => new()
    {
        { 1.5d, 1.5 },
        { 1.5f, 1.5 },
        { 1.5m, 1.5 },
        { 3, 3 },
        { 4L, 4 },
        { "1.5", 1.5 },
        { "1,5", null },
        { "high", null },
        { Json("1.5"), 1.5 },
        { Json("\"1.5\""), 1.5 },
        { Json("\"1,5\""), null },
        { Json("1e999"), null },
        { Json("true"), null },
        { Json("null"), null },
        { double.NaN, null },
        { double.PositiveInfinity, null },
        { float.NaN, null },
        { true, null },
        { null, null },
    };

    [Theory]
    [MemberData(nameof(BoxedValues))]
    public void ABoxedNumberIsReadAsANumberAndAStringAsInvariantText(object? value, double? expected) =>
        SourceNumber.Of(value).Should().Be(expected);

    [Theory]
    [InlineData("""["5.5","7.2"]""")]
    [InlineData("[5.5,7.2]")]
    [InlineData("""{"minValue":"5.5","maxValue":"7.2"}""")]
    [InlineData("""{"minValue":5.5,"maxValue":7.2}""")]
    public void ALoopTargetRangeKeepsItsDecimals(string json)
    {
        var range = Range(json)!;

        (range.MinValue, range.MaxValue).Should().Be((5.5, 7.2));
    }

    [Fact]
    public void ALoopTargetRangeBoundWithACommaIsNoBound()
    {
        Range("""["5,5","7,2"]""").Should().BeNull();
        Range("""{"minValue":"5,5","maxValue":7.2}""")!.MinValue.Should().BeNull();
    }

    [Fact]
    public void ALoopTargetRangeBoundThatIsAnObjectDoesNotEndTheRange()
    {
        var range = Range("""{"minValue":{"value":1},"maxValue":7.2}""")!;

        (range.MinValue, range.MaxValue).Should().Be((null, 7.2));
    }

    [Fact]
    public void SpanMetadataIsReadWithoutThousandsSeparators()
    {
        var metadata = new Dictionary<string, object>
        {
            ["comma"] = "1,5",
            ["point"] = "1.5",
            ["exponent"] = "1.5e1",
            ["jsonComma"] = Json("\"1,5\""),
            ["precise"] = 1.2345678901234567,
        };

        metadata.TryReadDecimal("comma").Should().BeNull();
        metadata.TryReadDecimal("jsonComma").Should().BeNull();
        metadata.TryReadDecimal("point").Should().Be(1.5m);
        metadata.TryReadDecimal("exponent").Should().Be(15m);
        metadata.TryReadDouble("precise").Should().Be(1.2345678901234567);
        metadata.TryReadDouble("comma").Should().BeNull();
        metadata.TryReadDouble("missing").Should().BeNull();
        ((Dictionary<string, object>?)null).TryReadDouble("point").Should().BeNull();
    }

    [Fact]
    public void AnA1cIsComparedAsTheAppShowsIt()
    {
        var target = A1cDisplayValue.FromPercent(7);

        A1cTargetState.Below(A1cDisplayValue.FromPercent(6.98), target).Percent.Should().BeTrue();
        A1cTargetState.Below(A1cDisplayValue.FromPercent(6.998), target).Percent.Should().BeFalse("it is shown as 7.00");
    }

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static LoopTargetRange? Range(string json) =>
        JsonSerializer.Deserialize<LoopTargetRange?>(json, new JsonSerializerOptions { Converters = { new LoopTargetRangeConverter() } });
}
