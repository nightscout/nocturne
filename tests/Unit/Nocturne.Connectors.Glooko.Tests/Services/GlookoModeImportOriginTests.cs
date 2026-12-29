using FluentAssertions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What a change of the mode has read again was stored before, so only its last day is news to alerts and followers.</summary>
public class GlookoModeImportOriginTests
{
    [Theory]
    [InlineData(true, WriteOrigin.Backfill)]
    [InlineData(false, WriteOrigin.Live)]
    public async Task Only_the_last_day_is_published_live_until_the_import_is_complete(bool importing, WriteOrigin older)
    {
        static long X(DateTime at) => new DateTimeOffset(at).ToUnixTimeSeconds();
        var recentAt = GlookoAccount.Now.AddHours(-10);
        var olderAt = GlookoAccount.Now.AddDays(-5);
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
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
}
