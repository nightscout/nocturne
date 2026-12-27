using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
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
}
