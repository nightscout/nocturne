using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>Which pump modes an SSV2 run reads. They have no cursor, so each run reads a window of the graph.</summary>
public class GlookoPumpModeWindowTests
{
    private static GlookoAccount Account() => new()
    {
        Config = { UseSsv2Sync = true, UseV3Api = false },
        History = { From("UTC", DateTime.MinValue) },
        Answers =
        {
            [Graph] = $$$"""{"series":{"pumpOp5AutomaticMode":[{"x":{{{X("08:00")}}},"duration":1800}]}}""",
        },
    };

    private static Task<SyncResult> RunAsync(GlookoAccount account) => account.SyncAsync(SyncDataType.StateSpans);

    /// <summary>How many days before now the last run read modes from. Its window is padded by one.</summary>
    private static double DaysRead(GlookoAccount account) =>
        (account.Clock.GetUtcNow() - DateTimeOffset.Parse(account.Asked(Graph, "startDate")[^1]!)).TotalDays - 1;

    [Fact]
    public async Task The_first_run_reads_the_whole_reach_and_the_next_one_a_day()
    {
        var account = Account();

        (await RunAsync(account)).Success.Should().BeTrue();
        DaysRead(account).Should().Be((Now - GlookoConnectorService.FullWalkStart(Now)).TotalDays);

        account.Clock.Advance(TimeSpan.FromMinutes(5));
        await RunAsync(account);
        DaysRead(account).Should().Be(1);
    }

    [Fact]
    public async Task Modes_a_pump_uploads_late_are_read_by_the_lookback_every_three_hours()
    {
        var account = Account();
        await RunAsync(account);

        account.Clock.Advance(GlookoConstants.LookbackReadInterval);
        await RunAsync(account);

        DaysRead(account).Should().Be(account.Config.LookbackDays);
    }

    [Fact]
    public async Task After_days_without_a_sync_the_modes_of_those_days_are_read()
    {
        var account = Account();
        await RunAsync(account);
        account.Published.Clear();
        account.Answers[Graph] = $$$"""
            {"series":{"pumpOp5AutomaticMode":[{"x":{{{new DateTimeOffset(Now.AddHours(1)).ToUnixTimeSeconds()}}},"duration":1800}]}}
            """;

        account.Clock.Advance(TimeSpan.FromDays(5));
        await RunAsync(account);

        account.Of<StateSpan>().Should().ContainSingle().Which.StartTimestamp.Should().Be(Now.AddHours(1));
    }

    /// <summary>A long read may be what fails, so the lookback runs in its place until the hour is over.</summary>
    [Theory]
    [InlineData(null, "StateSpans publish failed", ConnectorSyncReason.PublishFailed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Failed to fetch StateSpans", ConnectorSyncReason.SourceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden, "Failed to fetch StateSpans", ConnectorSyncReason.AccessRefused)]
    public async Task Modes_that_were_not_read_or_not_stored_fail_the_run_and_are_read_again(
        HttpStatusCode? answer, string error, ConnectorSyncReason reason)
    {
        var account = Account();
        account.Refuses = _ => true;
        if (answer is { } status)
            account.Fails[Graph] = status;

        var result = await RunAsync(account);

        result.Success.Should().BeFalse();
        result.Errors.Should().Equal(error);
        result.Reason.Should().Be(reason);

        account.Refuses = _ => false;
        account.Fails.Clear();
        account.Clock.Advance(TimeSpan.FromMinutes(5));
        (await RunAsync(account)).Success.Should().BeTrue();
        DaysRead(account).Should().Be(account.Config.LookbackDays);

        account.Clock.Advance(GlookoConstants.FullWalkRetryInterval);
        await RunAsync(account);
        DaysRead(account).Should().BeGreaterThan(150);
    }

    [Fact]
    public async Task A_walk_whose_session_ends_is_a_walk_after_the_new_sign_in()
    {
        var account = Account();
        account.SessionEndsAt = Graph;

        (await RunAsync(account)).Success.Should().BeTrue();

        account.Asked(Graph, "startDate").Take(2).Distinct().Should().ContainSingle();
        DaysRead(account).Should().BeGreaterThan(150);
    }

    [Fact]
    public async Task A_range_reads_its_modes_and_leaves_the_schedule_as_it_is()
    {
        var account = Account();

        await account.SyncAsync(new SyncRequest { From = Now.AddDays(-3), To = Now, DataTypes = [SyncDataType.StateSpans] });

        DaysRead(account).Should().Be(3);
        account.State.Resume.Keys.Should().NotContain(key => key.StartsWith("pump-mode"));
    }

    [Fact]
    public async Task A_long_window_is_read_in_the_chunks_of_the_other_routes_newest_first()
    {
        var account = Account();

        await RunAsync(account);

        var starts = account.Asked(Graph, "startDate").Select(at => DateTimeOffset.Parse(at!)).ToList();
        var ends = account.Asked(Graph, "endDate").Select(at => DateTimeOffset.Parse(at!)).ToList();
        starts.Zip(ends, (start, end) => end - start).Should().OnlyContain(width => width <= GlookoConstants.SyncChunkSize);
        ends.Skip(1).Should().Equal(starts.SkipLast(1));
        ends[0].Should().Be(account.Clock.GetUtcNow().AddDays(1));
    }

    /// <summary>A graph that always refuses would otherwise have every run read 48 hours of every feed again.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Modes_that_Glooko_refuses_do_not_keep_a_new_zone_from_counting_as_read(bool otherFeedFails, bool recorded)
    {
        var account = Account();
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        account.Fails[Graph] = HttpStatusCode.Forbidden;
        if (otherFeedFails)
            account.Fails[GlookoConstants.Ssv2NotesPath] = HttpStatusCode.InternalServerError;

        (await account.SyncAsync()).Success.Should().BeFalse();

        account.State.Vendor.ContainsKey(GlookoConstants.Ssv2ReadZonesKey).Should().Be(recorded);
    }
}
