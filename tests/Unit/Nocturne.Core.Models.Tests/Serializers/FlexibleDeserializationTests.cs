using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;
using Xunit;

namespace Nocturne.Core.Models.Tests.Serializers;

/// <summary>
/// Tests that Entry and Treatment models correctly deserialize non-numeric string values
/// found in real-world OpenAPS Data Commons data.
/// </summary>
public class FlexibleDeserializationTests
{
    // ========================================================================
    // Entry.Noise — real data contains "Clean" instead of a number
    // ========================================================================

    [Fact]
    public void Entry_Noise_DeserializesNumericValue()
    {
        var json = """{"noise": 1}""";
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Noise.Should().Be(1);
    }

    [Fact]
    public void Entry_Noise_DeserializesCleanStringAsNull()
    {
        var json = """{"noise": "Clean"}""";
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Noise.Should().BeNull();
    }

    [Fact]
    public void Entry_Noise_DeserializesNumericStringAsInt()
    {
        var json = """{"noise": "3"}""";
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Noise.Should().Be(3);
    }

    [Fact]
    public void Entry_Noise_DeserializesNullAsNull()
    {
        var json = """{"noise": null}""";
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Noise.Should().BeNull();
    }

    [Fact]
    public void Entry_Noise_SerializesAsNumber()
    {
        var entry = new Entry { Noise = 2 };
        var json = JsonSerializer.Serialize(entry);

        json.Should().Contain("\"noise\":2");
    }

    [Theory]
    [InlineData("""{"mbg": 120}""")]
    [InlineData("""{"mbg": "120"}""")]
    public void Entry_Mbg_DeserializesNumberOrNumericString(string json)
    {
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Mbg.Should().Be(120);
    }

    // ========================================================================
    // Treatment.Rate — real data contains "offset" instead of a number
    // ========================================================================

    [Fact]
    public void Treatment_Rate_DeserializesNumericValue()
    {
        var json = """{"rate": 1.5}""";
        var treatment = JsonSerializer.Deserialize<Treatment>(json);

        treatment!.Rate.Should().Be(1.5);
    }

    [Fact]
    public void Treatment_Rate_DeserializesOffsetStringAsNull()
    {
        var json = """{"rate": "offset"}""";
        var treatment = JsonSerializer.Deserialize<Treatment>(json);

        treatment!.Rate.Should().BeNull();
    }

    [Fact]
    public void Treatment_Rate_DeserializesNumericStringAsDouble()
    {
        var json = """{"rate": "0.75"}""";
        var treatment = JsonSerializer.Deserialize<Treatment>(json);

        treatment!.Rate.Should().Be(0.75);
    }

    [Fact]
    public void Treatment_Rate_DeserializesNullAsNull()
    {
        var json = """{"rate": null}""";
        var treatment = JsonSerializer.Deserialize<Treatment>(json);

        treatment!.Rate.Should().BeNull();
    }

    // ========================================================================
    // Number converters — AAPS writes fractional values into integer wire fields,
    // and one unrepresentable value must never fail the payload around it
    // ========================================================================

    [Theory]
    [InlineData("\"0,8\"", true)]
    [InlineData("\"NaN\"", true)]
    [InlineData("1e999", true)]
    [InlineData("true", true)]
    [InlineData("{\"a\":1}", true)]
    [InlineData("[1]", true)]
    [InlineData("null", false)]
    [InlineData("\" \"", false)]
    [InlineData("\"0.8\"", false)]
    [InlineData("0", false)]
    public void ARateOrDurationThatIsThereAndIsNotANumber_IsMarkedUnread(string value, bool unread)
    {
        var treatment = JsonSerializer.Deserialize<Treatment>($$"""{"rate":{{value}},"duration":{{value}},"notes":"after"}""")!;

        (treatment.RateIsUnread, treatment.DurationIsUnread).Should().Be((unread, unread));
        (double.IsNaN(treatment.Rate ?? 0), double.IsNaN(treatment.Duration ?? 0)).Should().Be((false, false));
        treatment.Notes.Should().Be("after");
    }

    [Fact]
    public void AnUnreadRateOrDuration_LeavesTheValueHeld_UntilANumberReplacesIt()
    {
        var treatment = new Treatment { Rate = 0.8, Duration = 30 };

        treatment.Rate = double.NaN;
        treatment.DurationOnWire = double.NaN;
        (treatment.Rate, treatment.Duration, treatment.RateIsUnread, treatment.DurationIsUnread).Should().Be((0.8, 30d, true, true));

        treatment.Rate = 1.2;
        treatment.DurationOnWire = 45;
        (treatment.Rate, treatment.Duration, treatment.RateIsUnread, treatment.DurationIsUnread).Should().Be((1.2, 45d, false, false));
    }

    private static readonly JsonSerializerOptions NumberOptions = new()
    {
        Converters =
        {
            new FlexibleIntConverter(),
            new FlexibleNullableIntConverter(),
            new FlexibleLongConverter(),
            new FlexibleNullableLongConverter(),
            new FlexibleDoubleConverter(),
            new FlexibleNullableDoubleConverter(),
            new FlexibleDecimalConverter(),
            new FlexibleNullableDecimalConverter(),
        },
    };

    [Theory]
    [InlineData("29.999999966", 30)]
    [InlineData("-29.999999966", -30)]
    [InlineData("109.4", 109)]
    [InlineData("30", 30)]
    [InlineData("\"30\"", 30)]
    [InlineData("\"29.999999966\"", 30)]
    [InlineData("\"109.4\"", 109)]
    [InlineData("2147483647", 2147483647)]
    [InlineData("\"2147483647\"", 2147483647)]
    [InlineData("2147483648", null)]
    [InlineData("\"2147483648\"", null)]
    [InlineData("-2147483649", null)]
    [InlineData("\"-2147483649\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"   \"", null)]
    [InlineData("\"Clean\"", null)]
    [InlineData("null", null)]
    [InlineData("true", null)]
    [InlineData("1e12", null)]
    [InlineData("-1e12", null)]
    [InlineData("\"1e12\"", null)]
    [InlineData("\"1,234\"", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    public void NullableInt_CoercesEveryWireForm(string jsonValue, int? expected)
    {
        var result = JsonSerializer.Deserialize<int?>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("29.999999966", 30)]
    [InlineData("-29.999999966", -30)]
    [InlineData("109.4", 109)]
    [InlineData("30", 30)]
    [InlineData("\"30\"", 30)]
    [InlineData("\"29.999999966\"", 30)]
    [InlineData("2147483647", 2147483647)]
    [InlineData("2147483648", 0)]
    [InlineData("\"2147483648\"", 0)]
    [InlineData("-2147483649", 0)]
    [InlineData("\"-2147483649\"", 0)]
    [InlineData("\"\"", 0)]
    [InlineData("\"Clean\"", 0)]
    [InlineData("null", 0)]
    [InlineData("false", 0)]
    [InlineData("1e12", 0)]
    [InlineData("-1e12", 0)]
    [InlineData("\"1e12\"", 0)]
    [InlineData("\"1,234\"", 0)]
    [InlineData("{}", 0)]
    [InlineData("[]", 0)]
    public void Int_CoercesEveryWireForm(string jsonValue, int expected)
    {
        var result = JsonSerializer.Deserialize<int>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    private static readonly JsonSerializerOptions BooleanOptions = new()
    {
        Converters = { new FlexibleBooleanJsonConverter(), new FlexibleNonNullableBooleanJsonConverter() },
    };

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("2", null)]
    [InlineData("1.5", null)]
    [InlineData("1e12", null)]
    [InlineData("\"false\"", false)]
    [InlineData("\"on\"", true)]
    [InlineData("\"maybe\"", null)]
    [InlineData("null", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    public void NullableBool_CoercesEveryWireForm(string jsonValue, bool? expected)
    {
        var result = JsonSerializer.Deserialize<bool?>(jsonValue, BooleanOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("2", false)]
    [InlineData("1.5", false)]
    [InlineData("\"yes\"", true)]
    [InlineData("null", false)]
    [InlineData("{\"a\": 1}", false)]
    [InlineData("[1]", false)]
    public void Bool_CoercesEveryWireForm(string jsonValue, bool expected)
    {
        var result = JsonSerializer.Deserialize<bool>(jsonValue, BooleanOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task A_stream_read_skips_an_object_or_array_wherever_the_buffer_splits(int bufferSize)
    {
        var options = new JsonSerializerOptions(BooleanOptions) { DefaultBufferSize = bufferSize, PropertyNameCaseInsensitive = true };
        foreach (var converter in NumberOptions.Converters)
            options.Converters.Add(converter);
        var json = """{"flag": {"nested": [true, {"deep": 1}]}, "count": [1, 2, 3], "after": "true", "n": "5"}""";
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        var result = await JsonSerializer.DeserializeAsync<StreamRead>(stream, options);

        result.Should().Be(new StreamRead(null, null, true, 5));
    }

    private sealed record StreamRead(bool? Flag, int? Count, bool? After, int? N);

    [Fact]
    public void Bool_ReadsTheFieldsAfterAnObjectItSkipped()
    {
        var result = JsonSerializer.Deserialize<Dictionary<string, bool?>>(
            """{"a": {"nested": true}, "b": "true"}""", BooleanOptions);

        result.Should().Equal(new Dictionary<string, bool?> { ["a"] = null, ["b"] = true });
    }

    /// <summary>
    /// <see cref="Math.Round(double)"/> is half-to-even, matching the write side's
    /// <c>RoundedNullableDoubleConverter</c>, so a midpoint does not always round up.
    /// </summary>
    [Theory]
    [InlineData("109.5", 110)]
    [InlineData("110.5", 110)]
    [InlineData("\"109.5\"", 110)]
    [InlineData("\"110.5\"", 110)]
    public void NullableInt_RoundsMidpointsToEven(string jsonValue, int expected)
    {
        var result = JsonSerializer.Deserialize<int?>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("29.999999966", 30L)]
    [InlineData("\"29.999999966\"", 30L)]
    [InlineData("109.4", 109L)]
    [InlineData("110.5", 110L)]
    [InlineData("1700000000000", 1700000000000L)]
    [InlineData("\"1700000000000\"", 1700000000000L)]
    [InlineData("9223372036854775808", null)]
    [InlineData("1e30", null)]
    [InlineData("\"1e30\"", null)]
    [InlineData("\"1,234\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"   \"", null)]
    [InlineData("null", null)]
    [InlineData("true", null)]
    [InlineData("false", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    public void NullableLong_CoercesEveryWireForm(string jsonValue, long? expected)
    {
        var result = JsonSerializer.Deserialize<long?>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("29.999999966", 30L)]
    [InlineData("\"29.999999966\"", 30L)]
    [InlineData("1700000000000", 1700000000000L)]
    [InlineData("9223372036854775808", 0L)]
    [InlineData("1e30", 0L)]
    [InlineData("\"1e30\"", 0L)]
    [InlineData("\"1,234\"", 0L)]
    [InlineData("\"   \"", 0L)]
    [InlineData("null", 0L)]
    [InlineData("true", 0L)]
    [InlineData("{}", 0L)]
    public void Long_CoercesEveryWireForm(string jsonValue, long expected)
    {
        var result = JsonSerializer.Deserialize<long>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("\"1.5\"", 1.5)]
    [InlineData("1e30", 1e30)]
    [InlineData("1e400", null)]
    [InlineData("-1e400", null)]
    [InlineData("\"1e400\"", null)]
    [InlineData("\"1,234\"", null)]
    [InlineData("\"offset\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    public void NullableDouble_CoercesEveryWireForm(string jsonValue, double? expected)
    {
        var result = JsonSerializer.Deserialize<double?>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("1e400", 0)]
    [InlineData("\"1e400\"", 0)]
    [InlineData("\"1,234\"", 0)]
    [InlineData("null", 0)]
    public void Double_CoercesEveryWireForm(string jsonValue, double expected)
    {
        var result = JsonSerializer.Deserialize<double>(jsonValue, NumberOptions);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("29.5", 29.5)]
    [InlineData("\"29.5\"", 29.5)]
    [InlineData("1e40", null)]
    [InlineData("1e400", null)]
    [InlineData("\"1e40\"", null)]
    [InlineData("\"1,234\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    public void NullableDecimal_CoercesEveryWireForm(string jsonValue, double? expected)
    {
        var result = JsonSerializer.Deserialize<decimal?>(jsonValue, NumberOptions);

        result.Should().Be(expected?.ToDecimal());
    }

    [Theory]
    [InlineData("29.5", 29.5)]
    [InlineData("1e40", 0)]
    [InlineData("\"1e40\"", 0)]
    [InlineData("\"1,234\"", 0)]
    [InlineData("null", 0)]
    public void Decimal_CoercesEveryWireForm(string jsonValue, double expected)
    {
        var result = JsonSerializer.Deserialize<decimal>(jsonValue, NumberOptions);

        result.Should().Be(expected.ToDecimal());
    }

    [Fact]
    public void Entry_Noise_DeserializesFractionalNumberAsRoundedInt()
    {
        var json = """{"noise": 1.9999999}""";
        var entry = JsonSerializer.Deserialize<Entry>(json);

        entry!.Noise.Should().Be(2);
    }

    // ========================================================================
    // Entry.Trend — share2nightscout-bridge stored the direction name instead of a number
    // ========================================================================

    [Theory]
    [InlineData("4", 4)]
    [InlineData("\"4\"", 4)]
    [InlineData("\"DoubleUp\"", 1)]
    [InlineData("\"SingleUp\"", 2)]
    [InlineData("\"FortyFiveUp\"", 3)]
    [InlineData("\"Flat\"", 4)]
    [InlineData("\"flat\"", 4)]
    [InlineData("\"FortyFiveDown\"", 5)]
    [InlineData("\"SingleDown\"", 6)]
    [InlineData("\"DoubleDown\"", 7)]
    [InlineData("\"NotComputable\"", 8)]
    [InlineData("\"NOT COMPUTABLE\"", 8)]
    [InlineData("\"RateOutOfRange\"", 9)]
    [InlineData("\"RATE OUT OF RANGE\"", 9)]
    [InlineData("\"TripleUp\"", 1)]
    [InlineData("\"TripleDown\"", 7)]
    [InlineData("\"NONE\"", 0)]
    [InlineData("\"Sideways\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("true", null)]
    public void Entry_Trend_ReadsNumbersAndDirectionNames(string jsonValue, int? expected)
    {
        var entry = JsonSerializer.Deserialize<Entry>($$"""{"trend": {{jsonValue}}}""");

        entry!.Trend.Should().Be(expected);
    }

    [Fact]
    public void Entry_Trend_RoundTripsFromADirectionNameAsANumber()
    {
        var entry = JsonSerializer.Deserialize<Entry>("""{"trend": "SingleDown"}""");

        JsonSerializer.Serialize(entry).Should().Contain("\"trend\":6");
    }

    [Fact]
    public void Entry_Trend_MalformedValuesDoNotFailTheArray()
    {
        var json = """
            [
                {"sgv": 120, "trend": 4, "direction": "Flat"},
                {"sgv": 140, "trend": "FortyFiveUp", "direction": "FortyFiveUp"},
                {"sgv": 160, "trend": "garbage"},
                {"sgv": 180, "trend": {"value": 4}},
                {"sgv": 200, "trend": [4]}
            ]
            """;

        var entries = JsonSerializer.Deserialize<Entry[]>(json);

        entries!.Select(e => e.Trend).Should().Equal(4, 3, null, null, null);
        entries!.Select(e => e.Sgv).Should().Equal(120, 140, 160, 180, 200);
    }

    [Fact]
    public void NumberConverters_ParseStringsInvariantlyUnderACommaDecimalCulture()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            JsonSerializer.Deserialize<int?>("\"29.999999966\"", NumberOptions).Should().Be(30);
            JsonSerializer.Deserialize<long?>("\"29.999999966\"", NumberOptions).Should().Be(30);
            JsonSerializer.Deserialize<double?>("\"1.5\"", NumberOptions).Should().Be(1.5);
            JsonSerializer.Deserialize<decimal?>("\"29.5\"", NumberOptions).Should().Be(29.5m);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
