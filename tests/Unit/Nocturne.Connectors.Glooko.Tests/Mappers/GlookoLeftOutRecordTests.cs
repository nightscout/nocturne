using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// What a feed leaves out: a deleted, empty or unreadable record, but never a small amount and never the records after it.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoLeftOutRecordTests
{
    private const string Source = "glooko-connector";

    /// <summary>
    /// One record to keep for each feed, with a small amount: 0.05 U from a pump, 0.5 U from a pen or a log, or 1 g.
    /// </summary>
    private static readonly Dictionary<string, string> Kept = new()
    {
        ["normalBoluses"] = """{"timestamp":"2026-12-03T10:00:00Z","insulinDelivered":0.05}""",
        ["carbs of normalBoluses"] = """{"timestamp":"2026-12-03T10:00:00Z","carbsInput":1}""",
        ["carbs of deliveredBolus"] = """{"x":1764756000,"data":{"carbsInput":1}}""",
        ["foods"] = """{"timestamp":"2026-12-03T10:00:00Z","carbs":1}""",
        ["carbAll"] = """{"x":1764756000,"carbs":1}""",
        ["meals"] = """{"timestamp":"2026-12-03T10:00:00Z","carbs":1}""",
        ["foods of meals"] = """{"guid":"m","timestamp":"2026-12-03T10:00:00Z","carbs":1,"foods":[{"name":"Rice","carbs":1}]}""",
        ["gkInsulinBasal"] = """{"x":1764756000,"value":0.5}""",
        ["gkInsulinBolus"] = """{"x":1764756000,"value":0.5}""",
        ["injection_basals"] = """{"timestamp":"2026-12-03T10:00:00Z","insulinDelivered":0.5}""",
        ["injection_boluses"] = """{"timestamp":"2026-12-03T10:00:00Z","insulinDelivered":0.5}""",
        ["insulin_events"] = """{"display_time":"2026-12-03T10:00:00Z","insulin":0.5}""",
        ["carbs_events"] = """{"timestamp":"2026-12-03T10:00:00Z","carbs":1}""",
        ["extended_boluses"] = """{"timestamp":"2026-12-03T10:00:00Z","insulinDelivered":0.05}""",
        ["suspendBasals"] = """{"timestamp":"2026-12-03T10:00:00Z","duration":600}""",
        ["pumpCamapsNoPumpConnectivityMode"] = """{"x":1764756000,"duration":600}""",
        ["pump events"] = """{"type":"site_change","pumpTimestamp":"2026-12-03T10:00:00Z"}""",
        ["alarms"] = """{"value":"occlusion","pump_timestamp":"2026-12-03T10:00:00Z"}""",
        ["notes"] = """{"value":"felt low","timestamp":"2026-12-03T10:00:00Z"}""",
        ["pumps"] = """{"guid":"pump-1"}""",
    };

    /// <summary>
    /// The keys of what is stored of <paramref name="records"/>. The zone is behind UTC: ahead of it, a time read as
    /// year 1 cannot be converted, and the record would be left out for that alone.
    /// </summary>
    private static List<string?> Stored(string feed, params string[] records)
    {
        var time = OneZoneGlookoTime.In("America/New_York");
        var treatments = new GlookoV4TreatmentMapper(Source, time, NullLogger.Instance);
        var spans = new GlookoStateSpanMapper(Source, time, NullLogger.Instance);
        var list = $"[{string.Join(",", records)}]";
        IEnumerable<string?> keys = feed switch
        {
            "normalBoluses" => treatments.MapBatchData(Batch(feed)).boluses.Select(b => b.LegacyId),
            "carbs of normalBoluses" => treatments.MapBatchData(Batch("normalBoluses")).carbs.Select(c => c.LegacyId),
            "carbs of deliveredBolus" => treatments.MapV3Boluses(Graph("deliveredBolus")).carbs.Select(c => c.LegacyId),
            "foods" => treatments.MapBatchData(Batch(feed)).carbs.Select(c => c.LegacyId),
            "carbAll" => treatments.MapV3CarbAll(Graph(feed)).Select(c => c.LegacyId),
            "meals" => treatments.MapV3HistoryMealsToCarbIntakes(Meals()).Select(c => c.LegacyId),
            "foods of meals" => treatments.MapV3HistoryMealsToConnectorEntries(Meals()).Select(f => f.Entry.ExternalEntryId),
            "gkInsulinBasal" => treatments.MapV3ManualInsulin(Graph(feed)).basalInjections.Select(b => b.LegacyId),
            "gkInsulinBolus" => treatments.MapV3ManualInsulin(Graph(feed)).boluses.Select(b => b.LegacyId),
            "injection_basals" => treatments.MapSsv2InjectionInsulin(Read<GlookoInjectionInsulin[]>(list), []).basalInjections.Select(b => b.LegacyId),
            "injection_boluses" => treatments.MapSsv2InjectionInsulin([], Read<GlookoInjectionInsulin[]>(list)).boluses.Select(b => b.LegacyId),
            "insulin_events" => treatments.MapSsv2InsulinEvents(Read<GlookoSsv2InsulinEvent[]>(list)).boluses.Select(b => b.LegacyId),
            "carbs_events" => treatments.MapSsv2CarbsEvents(Read<GlookoSsv2CarbsEvent[]>(list)).Select(c => c.LegacyId),
            "extended_boluses" => treatments.MapSsv2ExtendedBoluses(Read<GlookoExtendedBolus[]>(list)).boluses.Select(b => b.LegacyId),
            "suspendBasals" => spans.TransformV2ToStateSpans(Batch(feed)).Select(s => s.OriginalId),
            "pumpCamapsNoPumpConnectivityMode" => spans.TransformV3PumpModeToStateSpans(Graph(feed)).Select(s => s.OriginalId),
            "pump events" => new GlookoPumpEventMapper(Source, time, NullLogger.Instance)
                .TransformPumpEventsToDeviceEvents(Read<GlookoPumpEvent[]>(list)).Select(e => e.LegacyId),
            "alarms" => new GlookoSystemEventMapper(Source, time, NullLogger.Instance)
                .TransformSsv2AlarmsToSystemEvents(Read<GlookoSsv2Alarm[]>(list)).Select(e => e.OriginalId),
            "notes" => new GlookoNoteMapper(Source, time, NullLogger.Instance)
                .MapSsv2Notes(Read<GlookoSsv2Note[]>(list)).Select(n => n.LegacyId),
            "pumps" => new GlookoDeviceMapper(Source, time, NullLogger.Instance, TimeProvider.System)
                .TransformPumpsToPatientDevices(Read<GlookoSsv2Device[]>(list)).Select(d => d.Id.ToString()),
            _ => throw new ArgumentOutOfRangeException(nameof(feed), feed, null),
        };
        return [.. keys];

        GlookoBatchData Batch(string name) => Read<GlookoBatchData>($"{{\"{name}\":{list}}}");
        GlookoV3GraphResponse Graph(string series) => Read<GlookoV3GraphResponse>($"{{\"series\":{{\"{series}\":{list}}}}}");
        GlookoV3HistoriesResponse Meals() => Read<GlookoV3HistoriesResponse>(
            $"{{\"histories\":[{string.Join(",", records.Select(meal => $"{{\"type\":\"meals\",\"item\":{meal}}}"))}]}}");
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json)!;

    [Theory]
    [InlineData("normalBoluses")]
    [InlineData("carbs of normalBoluses")]
    [InlineData("carbs of deliveredBolus")]
    [InlineData("foods")]
    [InlineData("carbAll")]
    [InlineData("meals")]
    [InlineData("gkInsulinBasal")]
    [InlineData("gkInsulinBolus")]
    [InlineData("injection_basals")]
    [InlineData("injection_boluses")]
    [InlineData("insulin_events")]
    [InlineData("carbs_events")]
    [InlineData("extended_boluses")]
    public void A_small_dose_and_one_gram_are_stored(string feed) =>
        Stored(feed, Kept[feed]).Should().ContainSingle();

    [Theory]
    [InlineData("normalBoluses", """{"timestamp":"2026-12-03T09:00:00Z","insulinDelivered":5,"softDeleted":true}""")]
    [InlineData("normalBoluses", """{"timestamp":"not a time","insulinDelivered":5}""")]
    [InlineData("carbAll", """{"x":1764752400,"carbs":0}""")]
    [InlineData("meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":50,"softDeleted":true}""")]
    [InlineData("meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":0}""")]
    [InlineData("meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":null}""")]
    [InlineData("meals", """{"timestamp":"not a time","carbs":50}""")]
    [InlineData("foods of meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":50,"softDeleted":true,"foods":[{"name":"Rice","carbs":50}]}""")]
    [InlineData("foods of meals", """{"timestamp":"not a time","carbs":50,"foods":[{"name":"Rice","carbs":50}]}""")]
    [InlineData("foods of meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":50}""")]
    [InlineData("foods of meals", """{"timestamp":"2026-12-03T09:00:00Z","carbs":50,"foods":[]}""")]
    [InlineData("gkInsulinBasal", """{"x":1764752400,"value":0}""")]
    [InlineData("gkInsulinBolus", """{"x":1764752400,"value":0}""")]
    [InlineData("injection_basals", """{"timestamp":"2026-12-03T09:00:00Z","insulinDelivered":5,"softDeleted":true}""")]
    [InlineData("injection_boluses", """{"timestamp":"2026-12-03T09:00:00Z","insulinDelivered":5,"softDeleted":true}""")]
    [InlineData("insulin_events", """{"display_time":"2026-12-03T09:00:00Z","insulin":0}""")]
    [InlineData("carbs_events", """{"timestamp":"2026-12-03T09:00:00Z","carbs":0}""")]
    [InlineData("carbs_events", """{"timestamp":"2026-12-03T09:00:00Z","carbs":25,"softDeleted":true}""")]
    [InlineData("extended_boluses", """{"timestamp":"2026-12-03T09:00:00Z","insulinDelivered":5,"softDeleted":true}""")]
    [InlineData("extended_boluses", """{"timestamp":"2026-12-03T09:00:00Z","insulinDelivered":0,"initialDelivery":0,"extendedDelivery":0}""")]
    [InlineData("suspendBasals", """{"timestamp":"","duration":600}""")]
    [InlineData("suspendBasals", """{"timestamp":"not a time","duration":600}""")]
    [InlineData("pumpCamapsNoPumpConnectivityMode", """{"x":1764752400,"duration":600,"interpolated":true}""")]
    [InlineData("pump events", """{"type":"site_change","pumpTimestamp":"2026-12-03T09:00:00Z","softDeleted":true}""")]
    [InlineData("pump events", """{"type":"some_future_event_kind","pumpTimestamp":"2026-12-03T09:00:00Z"}""")]
    [InlineData("pump events", """{"pumpTimestamp":"2026-12-03T09:00:00Z"}""")]
    [InlineData("pump events", """{"type":"site_change","pumpTimestamp":""}""")]
    [InlineData("pump events", """{"type":"site_change","pumpTimestamp":"not a time"}""")]
    [InlineData("alarms", """{"value":"occlusion","pump_timestamp":"2026-12-03T09:00:00Z","soft_deleted":true}""")]
    [InlineData("notes", """{"value":"felt high","timestamp":"2026-12-03T09:00:00Z","softDeleted":true}""")]
    [InlineData("pumps", """{"guid":"pump-0","softDeleted":true}""")]
    [InlineData("pumps", """{"brand":"Acme"}""")]
    public void A_deleted_empty_or_unreadable_record_is_left_out_and_the_next_one_is_stored(string feed, string leftOut) =>
        Stored(feed, leftOut, Kept[feed]).Should().ContainSingle().Which.Should().Be(Stored(feed, Kept[feed]).Single());
}
