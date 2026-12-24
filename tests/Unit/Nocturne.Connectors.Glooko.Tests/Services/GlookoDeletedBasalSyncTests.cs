using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A basal Glooko deleted is not stored, and one stored before is removed.</summary>
public class GlookoDeletedBasalSyncTests
{
    private const string Night = "2025-11-02T01:10:00.000Z";

    private static readonly long Ten = GlookoAccount.Utc("10:00", 0).Ticks;

    private static readonly string[] BasalIds =
        [GlookoTempBasalId.V2Scheduled.Of(Ten), GlookoTempBasalId.V2Temporary.Of(Ten), GlookoTempBasalId.V2Suspend.Of(Ten)];

    private static readonly string SuspensionId = $"glooko_v2_suspend_{Ten}";

    private static string Record(bool deleted, string at = "2026-07-20T10:00:00.000Z") =>
        JsonSerializer.Serialize(new { timestamp = at, rate = 1, duration = 3600, softDeleted = deleted });

    private static string Page(string list, params string[] records) =>
        $$"""{"{{list}}":[{{string.Join(',', records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"last"}""";

    private static GlookoAccount Account(bool ssv2, params string[] records)
    {
        var account = new GlookoAccount
        {
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
            Answers =
            {
                [GlookoConstants.ScheduledBasalsPath] = Page("scheduledBasals", records),
                [GlookoConstants.TemporaryBasalsPath] = Page("temporaryBasals", records),
                [GlookoConstants.SuspendBasalsPath] = Page("suspendBasals", records),
            },
        };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = ssv2;
        return account;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_basal_is_not_stored_and_its_stored_rows_are_removed(bool ssv2)
    {
        var account = Account(ssv2, Record(deleted: true));

        var result = await account.SyncAsync();

        result.Success.Should().BeTrue();
        account.Of<TempBasal>().Should().BeEmpty();
        account.Of<StateSpan>().Should().BeEmpty();
        account.Removed.Distinct().Should().BeEquivalentTo([.. BasalIds, SuspensionId]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_basal_with_a_live_one_at_its_time_removes_nothing(bool ssv2)
    {
        var account = Account(ssv2, Record(deleted: true), Record(deleted: false));

        await account.SyncAsync();

        account.Of<TempBasal>().Select(span => span.LegacyId).Distinct().Should().BeEquivalentTo(BasalIds);
        account.Removed.Should().BeEmpty();
    }

    /// <summary>Its id can be the one of the basal of the other hour.</summary>
    [Fact]
    public async Task A_deleted_basal_of_the_repeated_hour_removes_nothing()
    {
        var account = Account(ssv2: true, Record(deleted: true, Night));

        await account.SyncAsync();

        account.Of<TempBasal>().Should().BeEmpty();
        account.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_basal_whose_time_cannot_be_read_does_not_count_as_a_record_that_was_missed()
    {
        var account = Account(ssv2: false, Record(deleted: true, at: ""));

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        new GlookoTempBasalMapper("glooko-connector", OneZoneGlookoTime.Unzoned(), NullLogger.Instance)
            .TransformV2ToTempBasals(new GlookoBatchData { TempBasals = [new GlookoTempBasal { SoftDeleted = true }] })
            .SkippedRecords.Should().Be(0);
    }

    [Fact]
    public async Task Only_the_types_a_run_syncs_lose_rows()
    {
        var basals = Account(ssv2: true, Record(deleted: true));
        await basals.SyncAsync(SyncDataType.TempBasals);
        basals.Removed.Should().BeEquivalentTo(BasalIds);

        var modes = Account(ssv2: true, Record(deleted: true));
        await modes.SyncAsync(SyncDataType.StateSpans);
        modes.Removed.Should().Equal(SuspensionId);
    }

    [Fact]
    public async Task While_insulin_is_held_no_basal_is_removed_and_the_deletion_is_read_again()
    {
        var account = Account(ssv2: true, Record(deleted: true));
        account.History.Clear();
        account.ProfileZone = "America/New_York";
        account.Fails[GlookoConstants.NormalBolusesPath] = HttpStatusCode.InternalServerError;

        await account.SyncAsync();

        account.Removed.Should().Equal(SuspensionId);
        account.State.Vendor.Should().NotContainKey(GlookoConstants.ScheduledBasalsPath);

        account.Fails.Clear();
        await account.SyncAsync();
        account.Removed.Should().Contain(BasalIds);
    }

    [Fact]
    public async Task Only_the_basal_feeds_are_asked_for_deleted_records()
    {
        var account = Account(ssv2: true, Record(deleted: false));

        await account.SyncAsync();

        account.Requests.Where(uri => uri.Query.Contains("sendSoftDeleted=true")).Select(uri => uri.AbsolutePath).Distinct()
            .Should().BeEquivalentTo(
                [GlookoConstants.ScheduledBasalsPath, GlookoConstants.TemporaryBasalsPath, GlookoConstants.SuspendBasalsPath]);
        account.Requests.Should().Contain(uri => uri.Query.Contains("sendSoftDeleted=false"));
    }

    [Theory]
    [InlineData(SyncDataType.CarbIntake, 0, 1)]
    [InlineData(SyncDataType.Boluses, 1, 0)]
    public async Task The_carbs_of_an_extended_bolus_are_stored_whichever_of_the_two_types_is_on(
        SyncDataType only, int boluses, int carbs)
    {
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.Ssv2ExtendedBolusesPath] = Page("extendedBoluses",
            """{"guid":"x1","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"carbsInput":45}""");

        (await account.SyncAsync(only)).Success.Should().BeTrue();

        account.Of<Bolus>().Should().HaveCount(boluses);
        account.Of<CarbIntake>().Select(intake => intake.Carbs).Should().Equal(Enumerable.Repeat(45.0, carbs));
        account.State.Vendor.Should().ContainKey(GlookoConstants.Ssv2ExtendedBolusesPath);
    }

    [Theory]
    [InlineData(SyncDataType.CarbIntake)]
    [InlineData(SyncDataType.Boluses)]
    public async Task An_extended_bolus_whose_dose_or_carbs_were_refused_is_read_again(SyncDataType refused)
    {
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.Ssv2ExtendedBolusesPath] = Page("extendedBoluses",
            """{"guid":"x1","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"carbsInput":45}""");
        account.Refuses = records => records[0] is Bolus && refused == SyncDataType.Boluses
            || records[0] is CarbIntake && refused == SyncDataType.CarbIntake;

        (await account.SyncAsync()).Success.Should().BeFalse();

        account.State.Vendor.Should().NotContainKey(GlookoConstants.Ssv2ExtendedBolusesPath);
    }
}
