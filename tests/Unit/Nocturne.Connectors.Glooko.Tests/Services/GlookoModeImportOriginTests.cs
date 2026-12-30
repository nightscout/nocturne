using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What a change of the mode has read again was stored before, so only its last day is news to alerts and followers.</summary>
public class GlookoModeImportOriginTests
{
    [Theory]
    [InlineData(true, true, WriteOrigin.Backfill)]
    [InlineData(true, false, WriteOrigin.Backfill)]
    [InlineData(false, true, WriteOrigin.Live)]
    public async Task Only_the_last_day_is_published_live_until_the_import_is_complete(bool importing, bool leftRecords, WriteOrigin older)
    {
        static long X(DateTime at) => new DateTimeOffset(at).ToUnixTimeSeconds();
        var recentAt = GlookoAccount.Now.AddHours(-10);
        var olderAt = GlookoAccount.Now.AddHours(-30);
        var account = new GlookoAccount
        {
            LatestStored = leftRecords ? GlookoAccount.Now : null,
            History = { GlookoAccount.From("Etc/UTC", DateTime.MinValue) },
            Answers =
            {
                [GlookoAccount.Graph] = $$$"""{"series":{"deliveredBolus":[{"x":{{{X(olderAt)}}},"y":4,"data":{"deliveredUnits":4}},{"x":{{{X(recentAt)}}},"y":2,"data":{"deliveredUnits":2}}]}}""",
            },
        };
        account.Config.GoOnReading(new GlookoReadState(GlookoReadMode.V3, Importing: importing));

        await account.SyncAsync();

        account.Published.Where(p => p.Record is Bolus { Insulin: 2 }).Select(p => p.Origin)
            .Should().NotBeEmpty().And.OnlyContain(origin => origin == WriteOrigin.Live);
        account.Published.Where(p => p.Record is Bolus { Insulin: 4 }).Select(p => p.Origin)
            .Should().NotBeEmpty().And.OnlyContain(origin => origin == older);
    }

    /// <summary>The change took no note, so notes are stored for the first time, after the doses.</summary>
    [Fact]
    public async Task An_old_note_that_only_the_new_mode_reads_is_no_news()
    {
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
            History = { GlookoAccount.From("Etc/UTC", DateTime.MinValue) },
            Answers =
            {
                [GlookoConstants.Ssv2NotesPath] = $$"""{"notes":[{"guid":"n1","timestamp":"2026-06-20T09:00:00.000Z","value":"Felt low"}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"{{GlookoAccount.LastGuid}}"}""",
            },
        };
        account.Config.GoOnReading(new GlookoReadState(GlookoReadMode.Ssv2, Importing: true));

        await account.SyncAsync(new SyncRequest());

        account.Published.Where(p => p.Record is Note).Select(p => p.Origin)
            .Should().NotBeEmpty().And.OnlyContain(origin => origin == WriteOrigin.Backfill);
    }
}
