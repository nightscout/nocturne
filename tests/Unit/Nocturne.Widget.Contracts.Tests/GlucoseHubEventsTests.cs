using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Widget;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

public class GlucoseHubEventsTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void An_entries_create_envelope_yields_the_reading_in_its_doc()
    {
        var envelope = Json("""
            { "colName": "entries", "doc": { "sgv": 123.5, "direction": "FortyFiveUp", "trendRate": 1.5, "delta": -2, "mills": 1700000000000 } }
            """);

        var reading = GlucoseHubEvents.ReadingFromCreate(envelope);

        var read = reading.Should().BeOfType<V4GlucoseReading>().Which;
        read.Sgv.Should().Be(123.5);
        read.Direction.Should().Be(Direction.FortyFiveUp);
        read.TrendRate.Should().Be(1.5);
        read.Delta.Should().Be(-2);
        read.Mills.Should().Be(1700000000000);
    }

    [Fact]
    public void A_create_envelope_flagged_false_yields_the_reading()
    {
        var envelope = Json("""{ "colName": "entries", "doc": { "sgv": 100 }, "beyondClockSkew": false }""");

        GlucoseHubEvents.ReadingFromCreate(envelope).Should().NotBeNull();
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("Entries")]
    [InlineData("")]
    public void A_create_for_another_collection_yields_no_reading(string collection)
    {
        var envelope = Json($$"""{ "colName": "{{collection}}", "doc": { "sgv": 100 } }""");

        GlucoseHubEvents.ReadingFromCreate(envelope).Should().BeNull();
    }

    [Fact]
    public void A_create_flagged_beyond_the_clock_skew_yields_no_reading()
    {
        var envelope = Json("""{ "colName": "entries", "doc": { "sgv": 100, "mills": 4102444800000 }, "beyondClockSkew": true }""");

        GlucoseHubEvents.ReadingFromCreate(envelope).Should().BeNull();
    }

    [Fact]
    public void A_bare_entry_is_not_a_create_envelope()
    {
        GlucoseHubEvents.ReadingFromCreate(Json("""{ "sgv": 100, "mills": 1 }""")).Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "colName": "entries" }""")]
    [InlineData("""{ "colName": "entries", "doc": { "type": "mbg", "mbg": 5.5 } }""")]
    [InlineData("""{ "colName": "entries", "doc": [1, 2] }""")]
    [InlineData("""{ "colName": 5, "doc": { "sgv": 100 } }""")]
    [InlineData("""[ { "sgv": 100 } ]""")]
    [InlineData("""null""")]
    public void A_create_with_no_glucose_value_yields_no_reading(string json)
    {
        GlucoseHubEvents.ReadingFromCreate(Json(json)).Should().BeNull();
    }

    [Fact]
    public void A_data_update_sgvs_array_yields_each_reading()
    {
        var data = Json("""{ "sgvs": [ { "sgv": 100, "mills": 1 }, { "type": "mbg" }, { "sgv": 110, "date": 2 } ] }""");

        var readings = GlucoseHubEvents.ReadingsFromDataUpdate(data);

        readings.Select(r => (r.Sgv, r.Mills)).Should().Equal((100d, 1L), (110d, 2L));
    }

    [Fact]
    public void A_data_update_array_yields_each_reading()
    {
        var data = Json("""[ { "sgv": 90, "mills": 5 }, { "sgv": 95, "mills": 6 } ]""");

        GlucoseHubEvents.ReadingsFromDataUpdate(data).Select(r => r.Sgv).Should().Equal(90d, 95d);
    }

    [Theory]
    [InlineData("""{ "treatments": [] }""")]
    [InlineData("""{ "sgvs": 5 }""")]
    [InlineData("""{ "sgvs": [] }""")]
    [InlineData("""[]""")]
    [InlineData("""5""")]
    public void A_data_update_with_no_readings_yields_none(string json)
    {
        GlucoseHubEvents.ReadingsFromDataUpdate(Json(json)).Should().BeEmpty();
    }

    [Fact]
    public void An_unknown_direction_reads_as_none_and_a_missing_time_as_zero()
    {
        var reading = GlucoseHubEvents.ReadingFromCreate(Json("""{ "colName": "entries", "doc": { "sgv": 100, "direction": "Sideways" } }"""));

        var read = reading.Should().BeOfType<V4GlucoseReading>().Which;
        read.Direction.Should().Be(Direction.NONE);
        read.Mills.Should().Be(0);
        read.TrendRate.Should().BeNull();
        read.Delta.Should().BeNull();
    }

    [Fact]
    public void A_direction_that_is_not_text_reads_as_none()
    {
        var reading = GlucoseHubEvents.ReadingFromCreate(Json("""{ "colName": "entries", "doc": { "sgv": 100, "direction": 3 } }"""));

        reading.Should().BeOfType<V4GlucoseReading>().Which.Direction.Should().Be(Direction.NONE);
    }

    [Fact]
    public void A_direction_is_read_whatever_its_case()
    {
        var reading = GlucoseHubEvents.ReadingFromCreate(Json("""{ "colName": "entries", "doc": { "sgv": 100, "direction": "fortyfiveup" } }"""));

        reading.Should().BeOfType<V4GlucoseReading>().Which.Direction.Should().Be(Direction.FortyFiveUp);
    }

    [Theory]
    [InlineData("NOT COMPUTABLE", Direction.NotComputable)]
    [InlineData("RATE OUT OF RANGE", Direction.RateOutOfRange)]
    [InlineData("NotComputable", Direction.NotComputable)]
    public void A_direction_is_read_in_its_wire_spelling_or_its_member_name(string wire, Direction expected)
    {
        var reading = GlucoseHubEvents.ReadingFromCreate(Json($$"""{ "colName": "entries", "doc": { "sgv": 100, "direction": "{{wire}}" } }"""));

        reading.Should().BeOfType<V4GlucoseReading>().Which.Direction.Should().Be(expected);
    }

    [Fact]
    public void Mills_wins_over_date()
    {
        var reading = GlucoseHubEvents.ReadingFromCreate(Json("""{ "colName": "entries", "doc": { "sgv": 100, "mills": 7, "date": 9 } }"""));

        reading.Should().BeOfType<V4GlucoseReading>().Which.Mills.Should().Be(7);
    }

    private static JsonElement OnTheHubWire<T>(T payload) =>
        Json(JsonSerializer.Serialize(payload, new JsonHubProtocolOptions().PayloadSerializerOptions));

    [Fact]
    public void A_data_update_as_the_hub_serialises_entries_yields_only_the_glucose_readings()
    {
        var entries = new[]
        {
            new Entry { Type = "sgv", Sgv = 120, Mills = 1766000000000, Direction = "Flat" },
            new Entry { Type = "mbg", Mbg = 5.5, Mills = 1766000060000 },
            new Entry { Type = "sgv", Sgv = 130, Mills = 1766000120000, Direction = "FortyFiveUp", TrendRate = 1.5, Delta = 10 },
        };

        var wire = OnTheHubWire(entries);

        wire[0].GetProperty("trendRate").ValueKind.Should().Be(JsonValueKind.Null);
        wire[1].GetProperty("sgv").ValueKind.Should().Be(JsonValueKind.Null);

        var readings = GlucoseHubEvents.ReadingsFromDataUpdate(wire);

        readings.Select(r => (r.Sgv, r.Mills, r.TrendRate, r.Delta)).Should().Equal(
            (120d, 1766000000000L, (double?)null, (double?)null),
            (130d, 1766000120000L, 1.5, 10d));
    }

    [Fact]
    public void A_data_update_sgvs_entry_with_null_numbers_yields_a_reading()
    {
        var wire = OnTheHubWire(new { sgvs = new[] { new Entry { Type = "sgv", Sgv = 99, Mills = 5 } } });

        GlucoseHubEvents.ReadingsFromDataUpdate(wire).Select(r => r.Sgv).Should().Equal(99d);
    }

    [Fact]
    public void A_create_envelope_as_the_hub_serialises_an_entry_yields_the_reading()
    {
        var wire = OnTheHubWire(new { colName = "entries", doc = new Entry { Type = "sgv", Sgv = 120, Mills = 7, Direction = "Flat" } });

        var read = GlucoseHubEvents.ReadingFromCreate(wire).Should().BeOfType<V4GlucoseReading>().Which;
        read.Sgv.Should().Be(120);
        read.TrendRate.Should().BeNull();
        read.Delta.Should().BeNull();
    }

    [Fact]
    public void A_create_envelope_for_an_mbg_entry_yields_no_reading()
    {
        var wire = OnTheHubWire(new { colName = "entries", doc = new Entry { Type = "mbg", Mbg = 5.5, Mills = 7 } });

        GlucoseHubEvents.ReadingFromCreate(wire).Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "sgv": "100" }""")]
    [InlineData("""{ "sgv": true }""")]
    [InlineData("""{ "sgv": {} }""")]
    public void An_sgv_that_is_not_a_number_yields_no_reading(string doc)
    {
        GlucoseHubEvents.ReadingFromCreate(Json($$"""{ "colName": "entries", "doc": {{doc}} }""")).Should().BeNull();
        GlucoseHubEvents.ReadingsFromDataUpdate(Json($"[{doc}]")).Should().BeEmpty();
    }

    [Fact]
    public void A_trend_rate_delta_mills_or_date_that_is_not_a_number_reads_as_absent()
    {
        var read = GlucoseHubEvents.ReadingFromCreate(Json("""
            { "colName": "entries", "doc": { "sgv": 100, "trendRate": "x", "delta": null, "mills": null, "date": 9 } }
            """)).Should().BeOfType<V4GlucoseReading>().Which;

        read.TrendRate.Should().BeNull();
        read.Delta.Should().BeNull();
        read.Mills.Should().Be(9);
    }

    [Fact]
    public void A_mills_that_is_not_a_number_with_no_date_reads_as_zero()
    {
        GlucoseHubEvents.ReadingFromCreate(Json("""{ "colName": "entries", "doc": { "sgv": 100, "mills": "x", "date": null } }"""))
            .Should().BeOfType<V4GlucoseReading>().Which.Mills.Should().Be(0);
    }
}
