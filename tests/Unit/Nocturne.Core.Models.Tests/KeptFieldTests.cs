using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class KeptFieldTests
{
    private const string Key = "k";

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static Dictionary<string, object?> Held(object? value) => new() { [Key] = value };

    [Fact]
    public void Add_creates_the_record_when_the_value_is_present()
    {
        var record = KeptField.Add(null, Key, "x");

        record.Should().NotBeNull();
        record![Key].Should().Be("x");
    }

    [Fact]
    public void Add_keeps_the_other_keys_of_the_record()
    {
        var existing = new Dictionary<string, object?> { ["other"] = 1 };

        var record = KeptField.Add(existing, Key, 2.5);

        record.Should().BeSameAs(existing);
        record!["other"].Should().Be(1);
        record[Key].Should().Be(2.5);
    }

    [Fact]
    public void Add_leaves_a_null_record_null_and_a_record_unchanged_when_the_value_is_null()
    {
        KeptField.Add(null, Key, null).Should().BeNull();

        var existing = new Dictionary<string, object?> { ["other"] = 1 };
        KeptField.Add(existing, Key, null).Should().BeSameAs(existing);
        existing.Should().NotContainKey(Key);
    }

    [Fact]
    public void Add_keeps_a_false_flag_and_a_zero_number()
    {
        var record = KeptField.Add(KeptField.Add(null, "flag", false), "zero", 0.0);

        record!["flag"].Should().Be(false);
        record["zero"].Should().Be(0.0);
    }

    [Fact]
    public void String_reads_the_in_memory_and_the_persisted_string()
    {
        KeptField.String(Held("a"), Key).Should().Be("a");
        KeptField.String(Held(Json("\"b\"")), Key).Should().Be("b");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    public void String_rejects_a_persisted_value_that_is_not_a_string(string raw)
    {
        KeptField.String(Held(Json(raw)), Key).Should().BeNull();
    }

    [Fact]
    public void String_rejects_an_in_memory_value_that_is_not_a_string()
    {
        KeptField.String(Held(5), Key).Should().BeNull();
    }

    [Fact]
    public void String_is_null_for_a_null_record_a_missing_key_and_a_null_value()
    {
        KeptField.String(null, Key).Should().BeNull();
        KeptField.String(new Dictionary<string, object?>(), Key).Should().BeNull();
        KeptField.String(Held(null), Key).Should().BeNull();
    }

    [Fact]
    public void Double_reads_the_in_memory_double_and_the_persisted_number()
    {
        KeptField.Double(Held(1.5), Key).Should().Be(1.5);
        KeptField.Double(Held(Json("2.25")), Key).Should().Be(2.25);
        KeptField.Double(Held(Json("3")), Key).Should().Be(3);
    }

    [Theory]
    [InlineData("\"1.5\"")]
    [InlineData("true")]
    [InlineData("null")]
    public void Double_rejects_a_persisted_value_that_is_not_a_number(string raw)
    {
        KeptField.Double(Held(Json(raw)), Key).Should().BeNull();
    }

    [Fact]
    public void Double_rejects_an_in_memory_value_that_is_not_a_double()
    {
        KeptField.Double(Held(1), Key).Should().BeNull();
        KeptField.Double(Held("1.5"), Key).Should().BeNull();
    }

    [Fact]
    public void Double_is_null_for_a_null_record_and_a_missing_key()
    {
        KeptField.Double(null, Key).Should().BeNull();
        KeptField.Double(new Dictionary<string, object?>(), Key).Should().BeNull();
    }

    [Fact]
    public void Bool_reads_the_in_memory_and_the_persisted_flag()
    {
        KeptField.Bool(Held(true), Key).Should().BeTrue();
        KeptField.Bool(Held(false), Key).Should().BeFalse();
        KeptField.Bool(Held(Json("true")), Key).Should().BeTrue();
        KeptField.Bool(Held(Json("false")), Key).Should().BeFalse();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"true\"")]
    [InlineData("null")]
    public void Bool_rejects_a_persisted_value_that_is_not_a_flag(string raw)
    {
        KeptField.Bool(Held(Json(raw)), Key).Should().BeNull();
    }

    [Fact]
    public void Bool_rejects_an_in_memory_value_that_is_not_a_flag()
    {
        KeptField.Bool(Held("true"), Key).Should().BeNull();
        KeptField.Bool(Held(1), Key).Should().BeNull();
    }

    [Fact]
    public void Bool_is_null_for_a_null_record_and_a_missing_key()
    {
        KeptField.Bool(null, Key).Should().BeNull();
        KeptField.Bool(new Dictionary<string, object?>(), Key).Should().BeNull();
    }

    [Fact]
    public void Present_is_null_for_null_and_for_a_json_null_or_undefined()
    {
        KeptField.Present(null).Should().BeNull();
        KeptField.Present(Json("null")).Should().BeNull();
        KeptField.Present(default(JsonElement)).Should().BeNull();
    }

    [Fact]
    public void Present_returns_any_other_value_as_it_is()
    {
        KeptField.Present("a").Should().Be("a");
        KeptField.Present(0).Should().Be(0);
        var element = Json("\"a\"");
        KeptField.Present(element).Should().Be(element);
    }

    [Fact]
    public void Json_is_null_for_null_and_for_a_json_null_or_undefined()
    {
        KeptField.Json(null).Should().BeNull();
        KeptField.Json(Json("null")).Should().BeNull();
        KeptField.Json(default(JsonElement)).Should().BeNull();
    }

    [Fact]
    public void Json_returns_a_persisted_element_with_its_kind_and_serialises_an_in_memory_value()
    {
        KeptField.Json(Json("12")).Should().NotBeNull();
        KeptField.Json(Json("12"))!.Value.ValueKind.Should().Be(JsonValueKind.Number);
        KeptField.Json("2026-01-01T00:00:00Z")!.Value.GetString().Should().Be("2026-01-01T00:00:00Z");
        KeptField.Json(5L)!.Value.GetInt64().Should().Be(5);
    }

    [Theory]
    [InlineData("\"text\"", "text")]
    [InlineData("12.50", "12.50")]
    [InlineData("true", "True")]
    [InlineData("false", "False")]
    [InlineData("null", "")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    [InlineData("[1,2]", "[1,2]")]
    public void LenientString_reads_a_persisted_value_of_any_kind(string raw, string expected) =>
        KeptField.LenientString(Json(raw)).Should().Be(expected);

    [Fact]
    public void LenientString_reads_an_in_memory_value_of_any_kind()
    {
        KeptField.LenientString("text").Should().Be("text");
        KeptField.LenientString(null).Should().BeNull();
        KeptField.LenientString(42).Should().Be("42");
        KeptField.LenientString(2.5).Should().Be("2.5");
        KeptField.LenientString(true).Should().Be("True");
    }

    [Fact]
    public void LenientString_writes_a_number_with_the_invariant_culture()
    {
        var current = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            KeptField.LenientString(2.5).Should().Be("2.5");
        }
        finally
        {
            CultureInfo.CurrentCulture = current;
        }
    }

    [Theory]
    [InlineData("\"text\"", "text")]
    [InlineData("12.50", "12.50")]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    [InlineData("[1,2]", "[1,2]")]
    public void AnyKindAsText_reads_a_persisted_value_as_its_text_or_raw_json(string raw, string expected) =>
        KeptField.AnyKindAsText(Json(raw)).Should().Be(expected);

    [Fact]
    public void AnyKindAsText_is_null_for_null_and_for_a_json_null()
    {
        KeptField.AnyKindAsText((object?)null).Should().BeNull();
        KeptField.AnyKindAsText(Json("null")).Should().BeNull();
    }

    [Fact]
    public void AnyKindAsText_reads_an_in_memory_value_by_ToString()
    {
        KeptField.AnyKindAsText("text").Should().Be("text");
        KeptField.AnyKindAsText(42).Should().Be("42");
        KeptField.AnyKindAsText(true).Should().Be("True");
    }

    [Fact]
    public void AnyKindAsText_reads_the_key_of_a_record_and_is_null_for_a_missing_key_or_record()
    {
        KeptField.AnyKindAsText(Held(Json("7")), Key).Should().Be("7");
        KeptField.AnyKindAsText(Held(1), "absent").Should().BeNull();
        KeptField.AnyKindAsText((IReadOnlyDictionary<string, object?>?)null, Key).Should().BeNull();
    }

    [Fact]
    public void Value_is_null_for_a_missing_record_key_or_json_null_and_otherwise_the_value_as_stored()
    {
        KeptField.Value(null, Key).Should().BeNull();
        KeptField.Value(Held(1), "absent").Should().BeNull();
        KeptField.Value(Held(Json("null")), Key).Should().BeNull();
        KeptField.Value(Held(3), Key).Should().Be(3);
        KeptField.Value(Held(Json("\"x\"")), Key).Should().BeOfType<JsonElement>();
    }

    public static TheoryData<object?, long> WholeNumbers => new()
    {
        { 7L, 7 },
        { 7, 7 },
        { 7.9, 7 },
        { "7", 7 },
        { "7.5", 0 },
        { true, 0 },
        { null, 0 },
        { Json("7"), 7 },
        { Json("7.9"), 7 },
        { Json("\"7\""), 7 },
        { Json("\"x\""), 0 },
        { Json("true"), 0 },
    };

    [Theory]
    [MemberData(nameof(WholeNumbers))]
    public void LenientLong_reads_a_number_of_any_kind_and_text_that_spells_a_whole_one(object? value, long expected) =>
        KeptField.LenientLong(value).Should().Be(expected);
}
