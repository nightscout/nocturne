using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>A V2 basal starts by the pump's clock, as a bolus does, and keeps the id of its general time.</summary>
public class GlookoBasalClockTests
{
    private const string General = "2026-11-02T09:00:00.000Z";
    private static readonly DateTime GeneralUtc = new(2026, 11, 2, 14, 0, 0, DateTimeKind.Utc);

    private readonly GlookoTimeMapper _time = OneZoneGlookoTime.In("America/New_York");

    private static GlookoBatchData Batch(string feed, string? pump) =>
        JsonSerializer.Deserialize<GlookoBatchData>(
            $$"""{"{{feed}}":[{"timestamp":"{{General}}","pumpTimestamp":{{JsonSerializer.Serialize(pump)}},"rate":1,"duration":600,"insulinDelivered":2}]}""")!;

    private (DateTime Start, DateTime? End, string? Id) Basal(string feed, string? pump)
    {
        var span = new GlookoTempBasalMapper("glooko-connector", _time, NullLogger.Instance)
            .TransformV2ToTempBasals(Batch(feed, pump)).Spans.Should().ContainSingle().Which;
        return (span.StartTimestamp, span.EndTimestamp, span.LegacyId);
    }

    private (DateTime Start, DateTime? End, string? Id) Suspension(string? pump)
    {
        var span = new GlookoStateSpanMapper("glooko-connector", _time, NullLogger.Instance)
            .TransformV2ToStateSpans(Batch("suspendBasals", pump)).Should().ContainSingle().Which;
        return (span.StartTimestamp, span.EndTimestamp, span.OriginalId);
    }

    [Theory]
    [InlineData("scheduledBasals")]
    [InlineData("temporaryBasals")]
    [InlineData("suspendBasals")]
    public void A_basal_starts_with_a_bolus_of_the_same_two_times_and_keeps_its_id(string feed)
    {
        const string pump = "2026-11-02T08:00:00.000Z";
        var bolus = new GlookoV4TreatmentMapper("glooko-connector", _time, NullLogger.Instance)
            .MapBatchData(Batch("normalBoluses", pump)).Item1.Should().ContainSingle().Which.Timestamp;
        bolus.Should().Be(GeneralUtc.AddHours(-1));

        Basal(feed, pump).Should().Be((bolus, bolus.AddMinutes(10), Basal(feed, null).Id));
        Suspension(pump).Should().Be((bolus, bolus.AddMinutes(10), Suspension(null).Id));
    }

    /// <summary>Glooko's basals as nightscout-connect kept them hold no general time.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"not a time\"")]
    public void A_basal_with_a_pump_time_alone_is_stored_as_a_bolus_is(string general)
    {
        foreach (var feed in new[] { "scheduledBasals", "temporaryBasals", "suspendBasals" })
        {
            var batch = JsonSerializer.Deserialize<GlookoBatchData>(
                $$"""{"{{feed}}":[{"timestamp":{{general}},"pumpTimestamp":"{{General}}","rate":0.16,"duration":665}]}""")!;
            var mapped = new GlookoTempBasalMapper("glooko-connector", _time, NullLogger.Instance).TransformV2ToTempBasals(batch);

            mapped.SkippedRecords.Should().Be(0);
            mapped.Spans.Should().ContainSingle().Which.StartTimestamp.Should().Be(GeneralUtc);
            mapped.Spans[0].LegacyId.Should().Be(Basal(feed, null).Id);
            new GlookoStateSpanMapper("glooko-connector", _time, NullLogger.Instance).TransformV2ToStateSpans(batch)
                .Select(span => span.StartTimestamp).Should().Equal(feed == "suspendBasals" ? [GeneralUtc] : []);
        }
    }

    [Theory]
    [InlineData("scheduledBasals")]
    [InlineData("temporaryBasals")]
    [InlineData("suspendBasals")]
    public void A_pump_time_that_is_no_text_costs_no_basal(string feed) =>
        new GlookoTempBasalMapper("glooko-connector", _time, NullLogger.Instance)
            .TransformV2ToTempBasals(JsonSerializer.Deserialize<GlookoBatchData>(
                $$"""{"{{feed}}":[{"timestamp":"{{General}}","pumpTimestamp":1762070400,"duration":600}]}""")!)
            .Spans.Should().ContainSingle().Which.StartTimestamp.Should().Be(GeneralUtc);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not a time")]
    [InlineData(General)]
    public void A_basal_with_no_other_pump_time_starts_at_its_general_time(string? pump)
    {
        foreach (var feed in new[] { "scheduledBasals", "temporaryBasals", "suspendBasals" })
            Basal(feed, pump).Start.Should().Be(GeneralUtc);
        Suspension(pump).Start.Should().Be(GeneralUtc);
    }

    private static GlookoBasal InTheRepeatedHour(double rate, string? offset = null) => new()
    {
        Timestamp = "2026-11-01T02:00:00.000Z",
        PumpTimestamp = "2026-11-01T01:00:00.000Z",
        Rate = rate,
        Duration = 3600,
        PumpTimestampUtcOffset = offset,
    };

    private GlookoTempBasals Map(string[] readInFull, params GlookoBasal[] basals) =>
        new GlookoTempBasalMapper("glooko-connector", _time, NullLogger.Instance)
            .TransformV2ToTempBasals(new GlookoBatchData { ScheduledBasals = basals }, readInFull.ToHashSet());

    /// <summary>In New York the clocks show 01:00 twice on 1 November 2026, at 05:00Z and at 06:00Z.</summary>
    [Fact]
    public void The_pump_clock_places_a_basal_in_the_repeated_hour_and_the_general_time_names_it()
    {
        var mapped = Map([], InTheRepeatedHour(0.5), InTheRepeatedHour(0.9));

        var id = GlookoTempBasalId.V2Scheduled.Of(new DateTime(2026, 11, 1, 2, 0, 0).Ticks);
        mapped.Spans.Select(span => (span.StartTimestamp.Hour, span.Rate, span.LegacyId)).Should()
            .Equal((5, 0.5, id), (6, 0.9, id + GlookoTempBasalId.Again));
        var general = new DateTime(2026, 11, 1, 7, 0, 0, DateTimeKind.Utc);
        mapped.GeneralStarts.Should().BeEquivalentTo(
            new Dictionary<string, DateTime> { [id] = general, [id + GlookoTempBasalId.Again] = general });
    }

    [Fact]
    public void A_second_showing_that_is_alone_moves_a_stored_row_only_when_the_feed_was_read_in_full()
    {
        var alone = InTheRepeatedHour(0.9, offset: "-05:00");

        Map([], alone).GeneralStarts.Should().BeEmpty();
        Map([GlookoConstants.ScheduledBasalsPath], alone).GeneralStarts.Should().ContainSingle()
            .Which.Value.Should().Be(new DateTime(2026, 11, 1, 7, 0, 0, DateTimeKind.Utc));
    }
}
