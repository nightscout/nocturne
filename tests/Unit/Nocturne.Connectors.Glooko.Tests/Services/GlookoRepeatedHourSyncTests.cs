using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>In New York the clocks went back on 2 November 2025.</summary>
public class GlookoRepeatedHourSyncTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_hours_of_the_night_are_stored_with_their_basal(bool ssv2)
    {
        var account = new GlookoAccount
        {
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
            Answers =
            {
                [GlookoConstants.ScheduledBasalsPath] =
                    """
                    {"scheduledBasals":[{"timestamp":"2025-11-02T01:00:00.000Z","rate":0.5,"duration":3600},
                    {"timestamp":"2025-11-02T01:00:00.000Z","rate":0.9,"duration":3600}],"lastPage":true}
                    """,
            },
        };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = ssv2;
        var night = new DateTime(2025, 11, 2, 0, 0, 0, DateTimeKind.Utc);

        await account.SyncAsync(new SyncRequest { From = night, To = night.AddDays(1), DataTypes = [SyncDataType.TempBasals] });

        account.Of<TempBasal>().Select(span => (span.StartTimestamp, span.Rate)).Should()
            .Equal((night.AddHours(5), 0.5), (night.AddHours(6), 0.9));
    }

    [Fact]
    public async Task On_V3_both_hours_of_the_night_are_stored_with_their_basal()
    {
        var night = new DateTime(2025, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        var x = new DateTimeOffset(night.AddHours(1)).ToUnixTimeSeconds();
        var account = new GlookoAccount
        {
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
            Answers =
            {
                [GlookoAccount.Graph] =
                    $$$"""
                    {"series":{"scheduledBasal":[{"x":{{{x}}},"y":0.5,"duration":3600},{"x":{{{x}}},"y":0.9,"duration":3600}],
                    "temporaryBasal":[],"suspendBasal":[],"lgsPlgs":[]}}
                    """,
            },
        };

        await account.SyncAsync(new SyncRequest { From = night, To = night.AddDays(1), DataTypes = [SyncDataType.TempBasals] });

        account.Of<TempBasal>().Select(span => (span.StartTimestamp, span.Rate)).Should()
            .Equal((night.AddHours(5), 0.5), (night.AddHours(6), 0.9));
        account.Corrected.Select(span => span.LegacyId).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    /// <summary>In Phoenix the clocks do not change, so the basal of the second showing has no hour of its own.</summary>
    [Theory]
    [InlineData("v3", "America/Phoenix", true, true)]
    [InlineData("v3", "America/New_York", true, false)]
    [InlineData("v3", "America/Phoenix", false, false)]
    [InlineData("v2", "America/Phoenix", true, true)]
    [InlineData("v2", "America/New_York", true, false)]
    [InlineData("ssv2", "America/Phoenix", true, true)]
    [InlineData("cut", "America/Phoenix", true, false)]
    [InlineData("null", "America/Phoenix", true, false)]
    public async Task A_re_correction_removes_the_second_showing_only_when_the_hour_comes_once(
        string route, string zone, bool recorrects, bool removes)
    {
        var night = new DateTime(2025, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        var raw = night.AddHours(1);
        var x = new DateTimeOffset(raw).ToUnixTimeSeconds();
        var isV3 = route is "v3" or "null";
        var stop = $$"""{"timestamp":"{{raw:s}}.000Z","duration":3600}""";
        var account = new GlookoAccount
        {
            History = { GlookoAccount.From(zone, DateTime.MinValue) },
            Answers =
            {
                [GlookoAccount.Graph] =
                    $$$"""
                    {"series":{"scheduledBasal":[{{{(route == "null" ? "null," : "")}}}{"x":{{{x}}},"y":0.5,"duration":3600},{"x":{{{x}}},"y":0.9,"duration":3600}],
                    "temporaryBasal":[],"suspendBasal":[],"lgsPlgs":[],
                    "pumpOp5AutomaticMode":[{"x":{{{x}}},"duration":3600},{"x":{{{x}}},"duration":3600}]}}
                    """,
                [GlookoConstants.ScheduledBasalsPath] = """{"scheduledBasals":[],"lastPage":true}""",
                [GlookoConstants.TemporaryBasalsPath] = """{"temporaryBasals":[],"lastPage":true}""",
                [GlookoConstants.SuspendBasalsPath] = $$"""{"suspendBasals":[{{stop}},{{stop}}],"lastPage":true}""",
            },
        };
        if (route == "cut")
            account.Fails[GlookoConstants.ScheduledBasalsPath] = HttpStatusCode.InternalServerError;
        account.Config.UseV3Api = isV3;
        account.Config.UseSsv2Sync = route == "ssv2";

        await account.SyncAsync(recorrects
            ? SyncRequest.Recorrection(night, night.AddDays(1))
            : new SyncRequest { From = night, To = night.AddDays(1), DataTypes = [SyncDataType.TempBasals, SyncDataType.StateSpans] });

        var basal = isV3
            ? GlookoTempBasalId.V3Scheduled.Of(x, again: true)
            : GlookoTempBasalId.V2Suspend.Of(raw.Ticks, again: true);
        List<string> modes = isV3 || route == "ssv2" ? [$"glooko_pumpmode_op5_automatic_{x}_again"] : [];
        if (!isV3)
            modes.Add($"glooko_v2_suspend_{raw.Ticks}_again");

        if (removes)
            account.Removed.Should().BeEquivalentTo([basal, .. modes]);
        else
            account.Removed.Should().NotContain(basal);
    }

    /// <summary>The record that cannot be read may be the second showing, which is then still at Glooko.</summary>
    [Theory]
    [InlineData("v3")]
    [InlineData("ssv2")]
    [InlineData("v2")]
    public async Task A_re_correction_removes_no_pump_mode_while_one_cannot_be_read(string route)
    {
        var night = new DateTime(2025, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        var x = new DateTimeOffset(night.AddHours(1)).ToUnixTimeSeconds();
        var account = new GlookoAccount
        {
            History = { GlookoAccount.From("America/Chicago", DateTime.MinValue) },
            Answers =
            {
                [GlookoAccount.Graph] = $$$"""{"series":{"pumpOp5AutomaticMode":[{"x":{{{x}}},"duration":3600},null]}}""",
                [GlookoConstants.ScheduledBasalsPath] = """{"scheduledBasals":[],"lastPage":true}""",
                [GlookoConstants.TemporaryBasalsPath] = """{"temporaryBasals":[],"lastPage":true}""",
                [GlookoConstants.SuspendBasalsPath] =
                    """{"suspendBasals":[{"timestamp":"2025-11-02T01:00:00.000Z","duration":3600},{"timestamp":"soon","duration":3600}],"lastPage":true}""",
            },
        };
        account.Config.UseV3Api = route == "v3";
        account.Config.UseSsv2Sync = route == "ssv2";

        await account.SyncAsync(SyncRequest.Recorrection(night, night.AddDays(1)));

        account.Of<StateSpan>().Should().NotBeEmpty();
        account.Removed.Should().BeEmpty();
    }
}
