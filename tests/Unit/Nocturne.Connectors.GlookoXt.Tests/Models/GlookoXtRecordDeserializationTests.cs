using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Models;

public class GlookoXtRecordDeserializationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Numbers_AreReadWhetherQuotedOrNot()
    {
        const string json = """
            {"id":"13548461316","recorded_at":"2026-06-17T20:15:30.000Z","glycemia":"6.7","carbs":45,"fast_insulin":"","duration":30}
            """;

        var record = JsonSerializer.Deserialize<GlookoXtRecord>(json, Json)!;

        record.Id.Should().Be(13548461316);
        record.Glycemia.Should().Be(6.7);
        record.Carbs.Should().Be(45);
        record.FastInsulin.Should().BeNull("an empty string is an absent value, not a failed record");
        record.Duration.Should().Be(30);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("\"true\"", true)]
    [InlineData("\"1\"", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("null", null)]
    [InlineData("\"auto\"", null)]
    public void Flags_AreReadInEveryShapeTheServerWrites(string literal, bool? expected)
    {
        var record = JsonSerializer.Deserialize<GlookoXtRecord>($$"""{"recorded_at":"2026-06-17T20:15:30.000Z","pump_stop":{{literal}}}""", Json)!;

        record.PumpStop.Should().Be(expected);
    }

    [Fact]
    public void ParseCollectedData_AcceptsObjectArrayAndStringShapes()
    {
        const string body = """{"collected_data":[{"id":1,"recorded_at":"2026-06-17T20:15:30.000Z","carbs":10}]}""";

        var asObject = GlookoXtSocketDataClient.ParseCollectedData(JsonDocument.Parse(body).RootElement);
        var asArray = GlookoXtSocketDataClient.ParseCollectedData(JsonDocument.Parse("""[{"id":2,"recorded_at":"2026-06-17T20:15:30.000Z"}]""").RootElement);
        var asString = GlookoXtSocketDataClient.ParseCollectedData(JsonDocument.Parse(JsonSerializer.Serialize(body)).RootElement);

        asObject.Should().ContainSingle().Which.Id.Should().Be(1);
        asArray.Should().ContainSingle().Which.Id.Should().Be(2);
        asString.Should().ContainSingle().Which.Carbs.Should().Be(10);
    }

    /// <summary>An answer that reads as an empty window would delete the rates stored there.</summary>
    [Theory]
    [InlineData("""{"error":"WRONG_INPUT"}""")]
    [InlineData("""{"collected_data":null}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("\"{}\"")]
    [InlineData("7")]
    public void AnswersThatHoldNoRecordsAndNoExport_Throw(string json)
    {
        var element = JsonDocument.Parse(json).RootElement;

        FluentActions.Invoking(() => GlookoXtSocketDataClient.ParseCollectedData(element)).Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => GlookoXtSocketDataClient.ParseExportCsv(element)).Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("""{"export":"a;b"}""")]
    [InlineData("\"a;b\"")]
    [InlineData("\"{\\\"export\\\":\\\"a;b\\\"}\"")]
    public void TheExport_IsReadFromAnObjectOrAsText(string json)
    {
        GlookoXtSocketDataClient.ParseExportCsv(JsonDocument.Parse(json).RootElement).Should().Be("a;b");
    }

    [Fact]
    public void FormatUtc_MatchesTheAppsRecordedAtShape()
    {
        var when = new DateTime(2026, 6, 17, 20, 15, 30, 123, DateTimeKind.Utc);

        GlookoXtSocketDataClient.FormatUtc(when).Should().Be("2026-06-17T20:15:30.123Z");
    }
}
