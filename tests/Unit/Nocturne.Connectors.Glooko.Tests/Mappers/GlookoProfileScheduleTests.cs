using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// The schedules a dose is worked out from, read from the pump settings of both routes. V3 sends hours and mg/dL,
/// SSV2 seconds and mg/dL × 100. The time of the snapshot itself is left out on purpose.
/// </summary>
public class GlookoProfileScheduleTests
{
    private static List<Profile> V3(params string[] snapshots) =>
        new GlookoProfileMapper("glooko-connector", NullLogger.Instance).TransformDeviceSettingsToProfiles(
            JsonSerializer.Deserialize<GlookoV3DeviceSettingsResponse>(
                "{\"deviceSettings\":{\"pumps\":{\"pump-1\":{"
                + string.Join(",", snapshots.Select((s, i) => $"\"2026-04-0{i + 1}T10:00:00Z\":{s}")) + "}}}}")!, GlucoseUnit.MgDl);

    private static Profile? Ssv2(params string[] snapshots) =>
        new GlookoSettingsProfileMapper("glooko-connector", NullLogger.Instance, TimeProvider.System)
            .TransformSettingsToProfile(JsonSerializer.Deserialize<GlookoSsv2PumpSettings[]>($"[{string.Join(",", snapshots)}]")!);

    private static IEnumerable<(string, int?, double)> Entries(IEnumerable<TimeValue> schedule) =>
        schedule.Select(entry => (entry.Time, entry.TimeAsSeconds, entry.Value));

    private static string V3Basal(string name, string data) =>
        $$$"""{"segments":{"profileName":"{{{name}}}","data":[{{{data}}}]}}""";

    [Fact]
    public void V3_segments_start_at_their_hour_and_a_single_target_is_both_ends_of_the_range()
    {
        var profile = V3("""
            {"generalSettings":{"activeInsulinTime":3.5},
             "basalSettings":{"activeBasalProgram":"Weekend"},
             "pumpProfilesBasal":[
               {"segments":{"profileName":"Weekday","data":[{"segmentStart":0,"duration":24,"value":0.7}]}},
               {"segments":{"profileName":"Weekend","data":[
                 {"segmentStart":0,"duration":8.2,"value":0.8},
                 {"segmentStart":8.2,"duration":0,"value":9.9},
                 {"segmentStart":8.2,"duration":5.3,"value":1.1},
                 {"segmentStart":13.5,"duration":0.5,"value":1.3},
                 {"segmentStart":14,"duration":10,"value":0.9}]}}],
             "profilesBolus":[{
               "isfSegments":{"profileName":"Weekend","data":[{"segmentStart":0,"duration":6,"value":45},{"segmentStart":6,"duration":18,"value":50}]},
               "insulinToCarbRatioSegments":{"profileName":"Weekend","data":[{"segmentStart":0,"duration":6,"value":8},{"segmentStart":6,"duration":18,"value":12}]},
               "targetBgSegments":{"profileName":"Weekend","data":[
                 {"segmentStart":0,"duration":6,"value":0,"valueLow":80,"valueHigh":120},
                 {"segmentStart":6,"duration":18,"value":110,"valueLow":0,"valueHigh":0}]}}]}
            """).Should().ContainSingle().Which;

        profile.DefaultProfile.Should().Be("Weekend");
        var program = profile.Store["Weekend"];
        program.Dia.Should().Be(3.5);
        Entries(program.Basal).Should().Equal(("00:00", 0, 0.8), ("08:12", 29520, 1.1), ("13:30", 48600, 1.3), ("14:00", 50400, 0.9));
        Entries(program.Sens).Should().Equal(("00:00", 0, 45), ("06:00", 21600, 50));
        Entries(program.CarbRatio).Should().Equal(("00:00", 0, 8), ("06:00", 21600, 12));
        Entries(program.TargetLow).Should().Equal(("00:00", 0, 80), ("06:00", 21600, 110));
        Entries(program.TargetHigh).Should().Equal(("00:00", 0, 120), ("06:00", 21600, 110));
    }

    [Fact]
    public void V3_a_program_of_one_segment_keeps_it_when_no_length_comes()
    {
        var profile = V3($$"""{"pumpProfilesBasal":[{{V3Basal("All day", """{"segmentStart":0,"value":0.8}""")}}]}""").Single();

        Entries(profile.Store["All day"].Basal).Should().Equal(("00:00", 0, 0.8));
        profile.DefaultProfile.Should().Be("All day", "no active program is named");
    }

    [Fact]
    public void V3_a_target_sent_twice_is_the_one_with_a_length()
    {
        var program = V3("""
            {"profilesBolus":[{"targetBgSegments":{"profileName":"Day","data":[
              {"segmentStart":0,"duration":0,"value":150},{"segmentStart":0,"duration":24,"value":110}]}}]}
            """).Single().Store["Day"];

        Entries(program.TargetLow).Should().Equal(("00:00", 0, 110));
        Entries(program.TargetHigh).Should().Equal(("00:00", 0, 110));
    }

    [Fact]
    public void V3_targets_and_rates_that_all_come_without_a_length_are_kept()
    {
        const string Segments = """{"segmentStart":0,"value":100},{"segmentStart":6,"value":120}""";
        var program = V3($$$"""
            {"pumpProfilesBasal":[{{{V3Basal("Day", Segments)}}}],
             "profilesBolus":[{"targetBgSegments":{"profileName":"Day","data":[{{{Segments}}}]}}]}
            """).Single().Store["Day"];

        Entries(program.TargetLow).Should().Equal(("00:00", 0, 100), ("06:00", 21600, 120));
        Entries(program.Basal).Should().Equal(("00:00", 0, 100), ("06:00", 21600, 120));
    }

    [Fact]
    public void V3_a_snapshot_with_only_bolus_settings_is_a_profile()
    {
        var profile = V3("""
            {"profilesBolus":[{"isfSegments":{"profileName":"Bolus","data":[{"segmentStart":0,"duration":24,"value":45}]}}]}
            """).Should().ContainSingle().Which;

        Entries(profile.Store["Bolus"].Sens).Should().Equal(("00:00", 0, 45));
    }

    /// <summary>The segments come out of order, and a client reads the schedule in the order it is served.</summary>
    [Fact]
    public void Ssv2_segments_are_in_start_order_and_each_end_of_the_target_keeps_its_own_value()
    {
        var profile = Ssv2("""
            {"pump_timestamp":"2026-04-01T10:00:00Z","active_insulin_time":12600,
             "basal_settings":[
               {"is_current":false,"profile_name":"Weekday","segments":[{"start":0,"rate":0.7}]},
               {"is_current":true,"profile_name":"Weekend","segments":[{"start":19200,"rate":1.1},{"start":0,"rate":0.8}]}],
             "bolus_settings":[{"current":true,"profile_name":"Weekend",
               "isf_segments":[{"start":21600,"insulin_sensitivity_factor":5000},{"start":0,"insulin_sensitivity_factor":4500}],
               "insulin_to_carb_ratio_segments":[{"start":21600,"insulin_to_carbs_ratio":12},{"start":0,"insulin_to_carbs_ratio":8}],
               "target_bg_segments":[
                 {"start":21600,"target_bg":11000},
                 {"start":0,"target_bg":10000,"target_bg_low":8000,"target_bg_high":12000}]}]}
            """)!;

        profile.DefaultProfile.Should().Be("Weekend");
        var program = profile.Store["Weekend"];
        program.Dia.Should().Be(3.5);
        Entries(program.Basal).Should().Equal(("00:00", 0, 0.8), ("05:20", 19200, 1.1));
        Entries(program.Sens).Should().Equal(("00:00", 0, 45), ("06:00", 21600, 50));
        Entries(program.CarbRatio).Should().Equal(("00:00", 0, 8), ("06:00", 21600, 12));
        Entries(program.TargetLow).Should().Equal(("00:00", 0, 80), ("06:00", 21600, 110));
        Entries(program.TargetHigh).Should().Equal(("00:00", 0, 120), ("06:00", 21600, 110));
    }

    /// <summary>One current program, basal or bolus, makes a snapshot current, and the newest of those is the pump's.</summary>
    [Theory]
    [InlineData("""{"is_current":true,"profile_name":"New","segments":[{"start":0,"rate":1}]},{"is_current":false,"profile_name":"Other","segments":[{"start":0,"rate":2}]}""", "")]
    [InlineData("""{"is_current":false,"profile_name":"New","segments":[{"start":0,"rate":1}]}""",
        """{"current":true,"profile_name":"New","isf_segments":[{"start":0,"insulin_sensitivity_factor":4500}]}""")]
    public void Ssv2_the_newest_snapshot_with_a_current_program_is_taken(string basal, string bolus)
    {
        var profile = Ssv2(
            """{"pump_timestamp":"2026-04-01T10:00:00Z","basal_settings":[{"is_current":true,"profile_name":"Old","segments":[{"start":0,"rate":3}]}]}""",
            $$"""{"pump_timestamp":"2026-05-01T10:00:00Z","basal_settings":[{{basal}}],"bolus_settings":[{{bolus}}]}""")!;

        profile.DefaultProfile.Should().Be("New");
    }

    [Fact]
    public void Ssv2_programs_without_a_name_keep_apart_by_their_id()
    {
        var profile = Ssv2("""
            {"pump_timestamp":"2026-04-01T10:00:00Z","basal_settings":[
              {"profile_id":"1","segments":[{"start":0,"rate":0.8}]},
              {"is_current":true,"profile_id":"2","segments":[{"start":0,"rate":1.1}]}]}
            """)!;

        profile.Store.Select(p => (p.Key, p.Value.Basal.Single().Value)).Should().BeEquivalentTo([("1", 0.8), ("2", 1.1)]);
        profile.DefaultProfile.Should().Be("2");
    }

    /// <summary>The empty bolus profile must not count as a second one, which would leave "Day" without the settings of the first.</summary>
    [Fact]
    public void Programs_and_bolus_profiles_with_no_segments_are_left_out()
    {
        var v3 = V3("""
            {"basalSettings":{"activeBasalProgram":"Day"},
             "pumpProfilesBasal":[
               {},
               {"segments":{"profileName":"Empty","data":[]}},
               {"segments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":0.8}]}}],
             "profilesBolus":[
               {"isfSegments":{"profileName":"Unused","data":[]},
                "insulinToCarbRatioSegments":{"profileName":"Unused","data":[]},
                "targetBgSegments":{"profileName":"Unused","data":[]}},
               {"isfSegments":{"profileName":"Profile","data":[{"segmentStart":0,"duration":24,"value":45}]},
                "insulinToCarbRatioSegments":{"profileName":"Profile","data":[{"segmentStart":0,"duration":24,"value":12}]},
                "targetBgSegments":{"profileName":"Profile","data":[{"segmentStart":0,"duration":24,"value":110}]}}]}
            """).Single();
        var ssv2 = Ssv2("""
            {"pump_timestamp":"2026-04-01T10:00:00Z",
             "basal_settings":[
               {"profile_name":"Missing"},
               {"profile_name":"Empty","segments":[]},
               {"is_current":true,"profile_name":"Day","segments":[{"start":0,"rate":0.8}]}],
             "bolus_settings":[
               {"profile_name":"Unused","isf_segments":[],"insulin_to_carb_ratio_segments":[],"target_bg_segments":[]},
               {"profile_name":"Profile",
                "isf_segments":[{"start":0,"insulin_sensitivity_factor":4500}],
                "insulin_to_carb_ratio_segments":[{"start":0,"insulin_to_carbs_ratio":12}],
                "target_bg_segments":[{"start":0,"target_bg":11000}]}]}
            """)!;

        foreach (var profile in new[] { v3, ssv2 })
        {
            var (name, day) = profile.Store.Should().ContainSingle().Subject;
            name.Should().Be("Day");
            Entries(day.Basal).Should().Equal(("00:00", 0, 0.8));
            Entries(day.Sens).Should().Equal(("00:00", 0, 45));
            Entries(day.CarbRatio).Should().Equal(("00:00", 0, 12));
            Entries(day.TargetLow).Should().Equal(("00:00", 0, 110));
        }
    }

    [Fact]
    public void A_program_with_no_name_is_called_Default()
    {
        var v3 = V3("""
            {"pumpProfilesBasal":[
              {"segments":{"profileName":"Weekday","data":[{"segmentStart":0,"duration":24,"value":0.7}]}},
              {"segments":{"data":[{"segmentStart":0,"duration":24,"value":0.8}]}}]}
            """).Single();
        var ssv2 = Ssv2("""{"pump_timestamp":"2026-04-01T10:00:00Z","basal_settings":[{"segments":[{"start":0,"rate":0.8}]}]}""")!;

        v3.Store.Keys.Should().BeEquivalentTo("Weekday", "Default");
        ssv2.Store.Keys.Should().Equal("Default");
    }

    [Fact]
    public void The_first_program_applies_when_none_is_active()
    {
        const string flat = """{"segmentStart":0,"duration":24,"value":0.8}""";
        var v3 = V3("{\"pumpProfilesBasal\":[" + V3Basal("Weekday", flat) + "," + V3Basal("Weekend", flat) + "]}").Single();
        var ssv2 = Ssv2("""
            {"pump_timestamp":"2026-04-01T10:00:00Z","basal_settings":[
              {"profile_name":"Weekday","segments":[{"start":0,"rate":0.8}]},
              {"profile_name":"Weekend","segments":[{"start":0,"rate":0.8}]}]}
            """)!;

        v3.DefaultProfile.Should().Be("Weekday");
        ssv2.DefaultProfile.Should().Be("Weekday");
    }

    [Fact]
    public void V3_a_profile_and_its_programs_are_in_mg_dL()
    {
        var profile = V3("{\"pumpProfilesBasal\":[" + V3Basal("All day", """{"segmentStart":0,"duration":24,"value":0.8}""") + "]}").Single();

        profile.Units.Should().Be("mg/dL");
        profile.Store["All day"].Units.Should().Be("mg/dL");
    }
}
