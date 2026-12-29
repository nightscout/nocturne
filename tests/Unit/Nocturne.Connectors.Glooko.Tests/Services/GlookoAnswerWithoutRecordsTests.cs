using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A V2 or SSV2 answer that does not hold the list it was asked for is a failed read, unless it is a last page.</summary>
public class GlookoAnswerWithoutRecordsTests
{
    private const string Boluses = GlookoConstants.NormalBolusesPath;

    private static GlookoAccount Account(bool ssv2, string path, string answer)
    {
        var account = new GlookoAccount { Answers = { [path] = answer }, ProfileZone = "America/New_York" };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = ssv2;
        return account;
    }

    [Theory]
    [InlineData("""{"message":"x"}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"normalBoluses":null}""")]
    [InlineData("""{"lastPage":false,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"last"}""")]
    public async Task An_answer_without_its_list_is_a_failed_read(string answer)
    {
        foreach (var ssv2 in new[] { false, true })
        {
            var account = Account(ssv2, Boluses, answer);

            var result = await account.SyncAsync(SyncDataType.Boluses);

            result.Success.Should().BeFalse();
            result.Errors.Should().Contain("Failed to fetch Boluses");
            account.State.Vendor.Should().NotContainKey(Boluses);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_last_page_without_a_list_is_a_feed_without_records(bool ssv2) =>
        (await Account(ssv2, Boluses, """{"lastPage":true}""").SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_a_zone_is_new_an_answer_without_its_list_holds_the_other_insulin(bool ssv2)
    {
        var account = Account(ssv2, Boluses, """{"message":"x"}""");
        account.Answers[GlookoConstants.TemporaryBasalsPath] =
            """{"temporaryBasals":[{"timestamp":"2026-07-20T10:00:00Z","rate":1,"duration":600}],"lastPage":true}""";

        var held = await account.SyncAsync();

        held.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        held.Errors.Should().Contain("Failed to fetch Boluses");
        account.Of<TempBasal>().Should().BeEmpty();

        account.Answers.Remove(Boluses);
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Of<TempBasal>().Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_later_cursor_page_without_its_list_keeps_the_pages_before_it_and_is_reported()
    {
        var account = Account(ssv2: true, Boluses,
            """{"normalBoluses":[{"pumpTimestamp":"2026-07-20T10:00:00Z","insulinDelivered":2.5}],"lastPage":false,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"b1"}""");
        account.History.Add(GlookoAccount.From("America/New_York", DateTime.MinValue));
        account.NextPages[(Boluses, "b1")] = """{"message":"x"}""";

        var result = await account.SyncAsync(SyncDataType.Boluses);

        result.Errors.Should().Equal("Glooko sent only a part of Boluses");
        account.Of<Bolus>().Should().ContainSingle();
        account.State.Vendor[GlookoConstants.Ssv2CursorKey(Boluses, SyncDataType.Boluses)].Deserialize<GlookoSsv2Cursor>()!.LastGuid.Should().Be("b1");
    }
}
