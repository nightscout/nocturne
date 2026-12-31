using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// The unit of the sensitivities and targets of a pump: V3 sends them in the glucose unit of the account and names none,
/// SSV2 in mg/dL × 100. Where the unit is not known neither is stored, and what is stored already stays.
/// </summary>
public class GlookoSettingsUnitSyncTests
{
    private const string User = """{"currentUser":{"glookoCode":"p-1","timezone":"Europe/London"UNITS}}""";
    private const string Older = "2026-06-01T05:00:00Z";
    private const string Newer = "2026-07-20T05:00:00Z";

    private static string Users(string? units) =>
        User.Replace("UNITS", units is null ? "" : $",\"meterUnits\":\"{units}\"");

    private static string Snapshot(string at, double isf, double target, double carbRatio = 10) => $$$"""
        "{{{at}}}":{"basalSettings":{"activeBasalProgram":"Day"},
          "pumpProfilesBasal":[{"segments":{"profileName":"Day","current":true,"data":[{"segmentStart":0,"duration":24,"value":0.8}]}}],
          "profilesBolus":[{
            "isfSegments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":{{{Text(isf)}}}}]},
            "insulinToCarbRatioSegments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":{{{Text(carbRatio)}}}}]},
            "targetBgSegments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":{{{Text(target)}}}}]}}]}
        """;

    private static string Text(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Settings(params string[] snapshots) =>
        "{\"deviceSettings\":{\"pumps\":{\"pump-1\":{" + string.Join(",", snapshots) + "}}}}";

    private static GlookoAccount Account(string? units, params string[] snapshots) => new()
    {
        Answers =
        {
            [GlookoAccount.Users] = Users(units),
            [GlookoConstants.V3DeviceSettingsPath] = Settings(snapshots),
        },
    };

    private static ProfileData Day(GlookoAccount account) =>
        account.Of<Profile>().Should().ContainSingle().Which.Store["Day"];

    [Theory]
    [InlineData("mmoll", "mmol/L", 3.5, 6)]
    [InlineData("mgdl", "mg/dL", 63, 108)]
    public async Task The_settings_are_labelled_with_the_unit_of_the_account(string units, string label, double isf, double target)
    {
        var account = Account(units, Snapshot(Newer, isf, target));

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeTrue();

        var program = Day(account);
        program.Units.Should().Be(label);
        account.Of<Profile>().Single().Units.Should().Be(label);
        (program.Sens.Single().Value, program.TargetLow.Single().Value, program.TargetHigh.Single().Value)
            .Should().Be((isf, target, target));
        (program.Basal.Single().Value, program.CarbRatio.Single().Value).Should().Be((0.8, 10), "neither has a glucose unit");
    }

    [Theory]
    [InlineData(null, 3.5, 6)]
    [InlineData(null, 63, 108)]
    [InlineData("stone", 63, 108)]
    [InlineData("mgdl", 3.5, 6)]
    [InlineData("mmoll", 63, 108)]
    [InlineData("mgdl", 6300, 10800)]
    public async Task Without_a_unit_or_against_it_no_sensitivity_and_no_target_is_stored_and_the_person_is_told(
        string? units, double isf, double target)
    {
        var account = Account(units, Snapshot(Newer, isf, target));

        var result = await account.SyncAsync(SyncDataType.Profiles);

        result.Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);
        var program = Day(account);
        program.Sens.Should().BeEmpty();
        program.TargetLow.Should().BeEmpty();
        program.TargetHigh.Should().BeEmpty();
        (program.Basal.Single().Value, program.CarbRatio.Single().Value).Should().Be((0.8, 10));
    }

    [Theory]
    [InlineData("mmoll", 3.5, 22.2, true)]
    [InlineData("mmoll", 3.5, 22.3, false)]
    [InlineData("mgdl", 63, 22.2, false)]
    [InlineData("mgdl", 63, 60, true)]
    [InlineData("mgdl", 63, 400, true)]
    [InlineData("mgdl", 63, 401, false)]
    [InlineData("mgdl", 600, 100, true)]
    [InlineData("mgdl", 601, 100, false)]
    [InlineData("mgdl", 5, 100, true)]
    [InlineData("mmoll", 33.3, 6, true)]
    [InlineData("mmoll", 33.4, 6, false)]
    public async Task A_value_that_is_impossible_in_the_unit_puts_the_unit_in_doubt(
        string units, double isf, double target, bool stored)
    {
        var account = Account(units, Snapshot(Newer, isf, target));

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().Be(stored);

        Day(account).Sens.Any().Should().Be(stored);
        Day(account).TargetLow.Any().Should().Be(stored);
    }

    [Fact]
    public async Task Settings_that_are_stored_are_not_emptied_when_Glooko_leaves_out_the_unit()
    {
        var account = Account(null, Snapshot(Older, 63, 108), Snapshot(Newer, 63, 108));
        account.StoredBasals.Add(new BasalSchedule
        {
            ProfileName = "Day",
            DataSource = DataSources.GlookoConnector,
            LegacyId = LegacyIdCase.DocumentKey($"glooko_{DateTimeOffset.Parse(Older, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds()}", "Day"),
        });

        var result = await account.SyncAsync(SyncDataType.Profiles);

        account.Of<Profile>().Should().ContainSingle().Which.StartDate.Should().StartWith("2026-07-20");
        result.Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);
    }

    [Fact]
    public async Task A_store_that_cannot_say_what_it_holds_gets_no_settings()
    {
        var account = Account(null, Snapshot(Newer, 63, 108));
        account.BasalLookupFails = true;

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeFalse();

        account.Of<Profile>().Should().BeEmpty();
    }

    [Fact]
    public async Task Old_settings_in_doubt_do_not_concern_the_person_while_the_newest_are_stored()
    {
        var account = Account("mmoll", Snapshot(Newer, 3.5, 6), Snapshot(Older, 63, 108));

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeTrue();

        account.Of<Profile>().OrderBy(profile => profile.Mills).Select(profile => profile.Store["Day"].Sens.Count)
            .Should().Equal(0, 1);
    }

    [Fact]
    public async Task A_unit_that_could_not_be_read_now_leaves_the_settings_for_the_next_sync()
    {
        var account = Account("mmoll", Snapshot(Newer, 3.5, 6));
        account.Config.UseV3Api = false;
        account.Fails[GlookoAccount.Users] = HttpStatusCode.ServiceUnavailable;

        var result = await account.SyncAsync(SyncDataType.Profiles);

        result.Success.Should().BeFalse();
        result.Reason.Should().NotBe(ConnectorSyncReason.GlookoSettingsUnitUnknown);
        account.Of<Profile>().Should().BeEmpty();
    }

    [Fact]
    public async Task The_V2_mode_reads_the_unit_too_and_takes_the_signed_in_user()
    {
        var account = Account(null, Snapshot(Newer, 3.5, 6));
        account.Config.UseV3Api = false;
        account.Answers[GlookoAccount.Users] = """
            {"currentUser":{"glookoCode":"p-1","meterUnits":"mmoll"},"currentPatient":{"glookoCode":"p-2","meterUnits":"mgdl"}}
            """;

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeTrue();

        Day(account).Units.Should().Be("mmol/L");
        Day(account).Sens.Single().Value.Should().Be(3.5);
    }

    [Fact]
    public async Task An_account_answer_that_does_not_read_leaves_the_unit_unknown_and_is_asked_for_once()
    {
        var account = Account("mmoll", Snapshot(Newer, 3.5, 6));
        account.Config.UseV3Api = false;
        account.Answers[GlookoAccount.Users] = "not json";

        (await account.SyncAsync(SyncDataType.Profiles)).Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);

        account.Requests.Count(uri => uri.AbsolutePath == GlookoAccount.Users).Should().Be(1);
    }

    [Fact]
    public async Task One_end_of_a_target_that_is_impossible_puts_the_unit_in_doubt()
    {
        var range = Snapshot(Newer, 3.5, 6).Replace("\"value\":6}", "\"value\":0,\"valueLow\":5,\"valueHigh\":108}");
        var account = Account("mmoll", range);

        (await account.SyncAsync(SyncDataType.Profiles)).Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);

        Day(account).TargetLow.Should().BeEmpty();
    }

    [Fact]
    public async Task Settings_that_hold_nothing_but_values_in_doubt_are_not_stored()
    {
        var account = Account(null, $$$"""
            "{{{Newer}}}":{"profilesBolus":[{"isfSegments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":3.5}]}}]}
            """);

        (await account.SyncAsync(SyncDataType.Profiles)).Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);

        account.Of<Profile>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("mmoll", true)]
    [InlineData("mmoll", false)]
    [InlineData(null, false)]
    public async Task A_missing_unit_alone_does_not_have_the_history_read_again_at_every_sync(string? units, bool readsAll)
    {
        var account = Account(units, Snapshot(Newer, 3.5, 6));
        account.Config.UseV3Api = false;
        if (!readsAll)
            account.Fails[GlookoConstants.FoodsPath] = HttpStatusCode.InternalServerError;

        await account.SyncAsync(new SyncRequest());

        account.State.Resume.ContainsKey(GlookoConstants.FullWalkStamp).Should().Be(readsAll);
    }

    [Fact]
    public async Task A_sensitivity_of_nothing_is_no_sensitivity()
    {
        var account = Account("mmoll", Snapshot(Newer, 0, 6));

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeTrue();

        Day(account).Sens.Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_of_nothing_is_no_target()
    {
        var account = Account("mmoll", Snapshot(Newer, 3.5, 0));

        (await account.SyncAsync(SyncDataType.Profiles)).Success.Should().BeTrue();

        Day(account).TargetLow.Should().BeEmpty();
        Day(account).Sens.Should().ContainSingle();
    }

    [Theory]
    [InlineData(6300, 10800, true)]
    [InlineData(350, 600, false)]
    public async Task SSV2_settings_are_mg_dL_times_100_whatever_the_account_shows(double isf, double target, bool stored)
    {
        var account = Account("mmoll");
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = true;
        account.Answers[GlookoConstants.Ssv2PumpSettingsPath] = $$$"""
            {"lastPage":true,"lastUpdatedAt":"2026-07-20T05:00:00.000Z","lastGuid":"last","settings":[
              {"pump_guid":"pump-1","guid":"g-1","pump_timestamp":"2026-07-20T05:00:00.000Z","soft_deleted":false,"active_insulin_time":10800,
               "basal_settings":[{"is_current":true,"profile_name":"Day","segments":[{"start":0,"end":86399,"rate":0.8}]}],
               "bolus_settings":[{"current":true,"profile_name":"Day",
                 "isf_segments":[{"start":0,"end":86399,"insulin_sensitivity_factor":{{{Text(isf)}}}}],
                 "target_bg_segments":[{"start":0,"end":86399,"target_bg":{{{Text(target)}}}}]}]}]}
            """;

        var result = await account.SyncAsync(SyncDataType.Profiles);

        if (stored)
        {
            result.Success.Should().BeTrue();
            (Day(account).Units, Day(account).Sens.Single().Value, Day(account).TargetLow.Single().Value).Should().Be(("mg/dL", 63, 108));
        }
        else
        {
            result.Reason.Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown);
            Day(account).Sens.Should().BeEmpty();
            (await account.SyncAsync(SyncDataType.Profiles)).Reason
                .Should().Be(ConnectorSyncReason.GlookoSettingsUnitUnknown, "the next sync still says what is missing");
        }
    }
}
