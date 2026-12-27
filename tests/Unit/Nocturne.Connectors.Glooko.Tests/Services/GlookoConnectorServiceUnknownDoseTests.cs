using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A sync says how many boluses it left out because their delivered amount is unknown.</summary>
[Trait("Category", "Unit")]
public class GlookoConnectorServiceUnknownDoseTests
{
    private const string ProgrammedOnly = "\"programmedUnits\":6.0";

    /// <summary>One for every sync of a test, since the source dates its records by the window.</summary>
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly StoringConnectorPublisher _store = new();
    private readonly ListLogger<GlookoConnectorService> _log = new();

    private IEnumerable<string> DoseLines => _log.Messages.Where(message => message.Contains("v3 boluses Glooko sent"));

    private int Stored<T>() => _store.Stored.Keys.Count(key => key.Type == typeof(T).Name);

    private Task<SyncResult> SyncAsync(
        GlookoEndpointHandler handler, bool useV3Api, StaticGlookoTokenProvider? tokenProvider = null,
        int days = 3, params SyncDataType[] types) =>
        GlookoSyncHarness.Service(handler, publisher: _store, tokenProvider: tokenProvider, logger: _log)
            .SyncDataAsync(
                new SyncRequest { DataTypes = [.. types], From = _now.AddDays(-days) },
                GlookoSyncHarness.Config(useV3Api), CancellationToken.None);

    private static GlookoEndpointHandler UnknownDoses(params string[] forbiddenPaths) =>
        new(withBolusAndGlucose: true, v2BolusInsulin: "null", v3BolusAmounts: ProgrammedOnly,
            forbiddenPaths: forbiddenPaths, recoversAfterForbidden: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_with_an_unknown_dose_is_counted_and_only_its_carbs_are_stored(bool useV3Api)
    {
        var result = await SyncAsync(
            UnknownDoses(), useV3Api, types: [SyncDataType.Boluses, SyncDataType.CarbIntake]);

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(1);
        Stored<Bolus>().Should().Be(0);
        _store.Stored.Values.OfType<CarbIntake>().Should().Contain(carb => carb.Carbs == 30);
    }

    /// <remarks>
    /// The id of a V3 bolus holds its amount: the row of one stored with the amount it was programmed for is found, and
    /// that of one that was cut short is not.
    /// </remarks>
    [Theory]
    [InlineData("6.0", 1)]
    [InlineData("4.0", 0)]
    [InlineData(null, 0)]
    public async Task A_recorrection_counts_a_v3_bolus_as_moved_only_when_its_row_is_found(string? storedUnits, int redated)
    {
        // One window for both: the handler dates the bolus by the start of the window, and its id holds that time.
        var to = DateTime.UtcNow;
        var from = to.AddDays(-3);
        if (storedUnits is not null)
        {
            await RunAsync(
                $"\"programmedUnits\":6.0,\"deliveredUnits\":{storedUnits}",
                new SyncRequest { DataTypes = [SyncDataType.Boluses], From = from, To = to });
            Stored<Bolus>().Should().Be(1);
        }

        var result = await RunAsync("\"programmedUnits\":6.0", SyncRequest.Recorrection(from, to));

        result.Success.Should().BeTrue();
        (result.DosesUnreadable, result.DosesRedated).Should().Be((1, redated));

        Task<SyncResult> RunAsync(string amounts, SyncRequest request) =>
            GlookoSyncHarness.Service(new GlookoEndpointHandler(withBolusAndGlucose: true, v3BolusAmounts: amounts), publisher: _store)
                .SyncDataAsync(request, GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_recorrection_counts_a_temp_basal_with_an_unreadable_rate_as_moved_when_its_row_moves(bool useV3Api, bool refused)
    {
        _store.RefusesRedate = _ => refused;

        var result = await GlookoSyncHarness.Service(new GlookoEndpointHandler(tempBasalRate: "\"0,8\""), publisher: _store)
            .SyncDataAsync(
                SyncRequest.Recorrection(DateTime.UtcNow.AddDays(-3), DateTime.UtcNow),
                GlookoSyncHarness.Config(useV3Api), CancellationToken.None);

        result.Success.Should().Be(!refused);
        (result.DosesUnreadable, result.DosesRedated).Should().Be((1, refused ? 0 : 1));
    }

    [Fact]
    public async Task A_recorrection_that_cannot_read_which_boluses_it_moved_goes_on_and_counts_them_as_not_moved()
    {
        _store.FailReplacements = true;

        var result = await GlookoSyncHarness.Service(
                new GlookoEndpointHandler(
                    withHistoryMeals: true, withBolusAndGlucose: true, v3BolusAmounts: "\"programmedUnits\":6.0"),
                publisher: _store, logger: _log)
            .SyncDataAsync(
                SyncRequest.Recorrection(DateTime.UtcNow.AddDays(-20), DateTime.UtcNow),
                GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);

        (result.DosesUnreadable, result.DosesRedated).Should().Be((2, 0), "both chunks are read");
        _log.Warnings.Should().Contain(message => message.Contains("which left out boluses were moved"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_left_out_stands_until_a_sync_reads_its_dose(bool useV3Api)
    {
        await SyncAsync(UnknownDoses(), useV3Api, types: [SyncDataType.Boluses]);

        var standing = _store.Unread.Standing.Values.Should().ContainSingle().Subject;
        standing.Kind.Should().Be(UnreadRecordKind.Insulin);
        standing.At.Should().NotBeNull();

        await SyncAsync(UnknownDoses(), useV3Api, types: [SyncDataType.CarbIntake]);
        _store.Unread.Standing.Should().ContainSingle("a sync without boluses reads none");

        await SyncAsync(
            new GlookoEndpointHandler(withBolusAndGlucose: true, v3BolusAmounts: "\"programmedUnits\":2.5,\"deliveredUnits\":1.25"),
            useV3Api, types: [SyncDataType.Boluses]);
        _store.Unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_without_boluses_counts_none(bool useV3Api)
    {
        var result = await SyncAsync(UnknownDoses(), useV3Api, types: [SyncDataType.CarbIntake]);

        result.DosesUnreadable.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_is_counted_once_when_the_session_expires_after_it_was_read(bool useV3Api)
    {
        var tokenProvider = new StaticGlookoTokenProvider();

        var result = await SyncAsync(
            UnknownDoses(GlookoConstants.V3DeviceSettingsPath), useV3Api, tokenProvider,
            types: [SyncDataType.Boluses, SyncDataType.Profiles]);

        tokenProvider.AcquireCount.Should().Be(2);
        result.DosesUnreadable.Should().Be(1);
        DoseLines.Should().HaveCount(useV3Api ? 1 : 0);
    }

    [Theory]
    [InlineData("\"y\":null", 2, SyncDataType.Boluses, SyncDataType.BasalInjections)]
    [InlineData("\"y\":null", 1, SyncDataType.Boluses)]
    [InlineData("\"y\":null", 1, SyncDataType.BasalInjections)]
    [InlineData("\"y\":null", 0, SyncDataType.CarbIntake)]
    [InlineData("\"y\":0", 0, SyncDataType.Boluses, SyncDataType.BasalInjections)]
    public async Task A_v3_pen_dose_with_no_amount_is_counted_under_its_type(
        string amounts, int counted, params SyncDataType[] types)
    {
        var result = await SyncAsync(new GlookoEndpointHandler(v3PenAmounts: amounts), useV3Api: true, types: types);

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(counted);
        _log.Warnings.Count(message => message.Contains("with no known amount")).Should().Be(counted);
    }

    [Fact]
    public async Task The_log_says_how_the_doses_of_a_v3_series_were_read()
    {
        await SyncAsync(UnknownDoses(), useV3Api: true, types: [SyncDataType.Boluses]);

        _log.Warnings.Should().ContainSingle(message => message.Contains("deliveredBolus"))
            .Which.Should().EndWith(
                "deliveredBolus: 1 boluses, 1 with no deliveredUnits "
                + "(1 of them with programmedUnits, 0 read from y), 1 left out, "
                + "y agrees with only deliveredUnits in 0 and with only programmedUnits in 0");
    }

    [Fact]
    public async Task A_v3_sync_whose_doses_are_all_known_logs_the_counts_of_every_chunk_in_one_line_that_is_no_warning()
    {
        var handler = new GlookoEndpointHandler(
            withBolusAndGlucose: true, v3BolusAmounts: "\"programmedUnits\":2.5,\"deliveredUnits\":1.25");

        var result = await SyncAsync(handler, useV3Api: true, days: 20, types: [SyncDataType.Boluses]);

        result.DosesUnreadable.Should().Be(0);
        handler.WindowCount.Should().Be(2);
        Stored<Bolus>().Should().Be(2);
        DoseLines.Should().ContainSingle().Which.Should().EndWith(
            "sent: deliveredBolus: 2 boluses, 0 with no deliveredUnits "
            + "(0 of them with programmedUnits, 0 read from y), 0 left out, "
            + "y agrees with only deliveredUnits in 0 and with only programmedUnits in 2");
        _log.Warnings.Should().NotContain(message => message.Contains("v3 boluses Glooko sent"));
    }

    [Theory]
    [InlineData(false, SyncDataType.Boluses)]
    [InlineData(true, SyncDataType.CarbIntake)]
    public async Task A_v3_sync_that_reads_no_bolus_logs_no_counts(bool withBoluses, SyncDataType type)
    {
        await SyncAsync(new GlookoEndpointHandler(withBolusAndGlucose: withBoluses), useV3Api: true, types: [type]);

        DoseLines.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_temp_basal_with_a_rate_that_cannot_be_read_stands_until_a_sync_reads_its_rate(bool useV3Api)
    {
        var result = await SyncAsync(new GlookoEndpointHandler(tempBasalRate: "\"0,8\""), useV3Api, types: [SyncDataType.TempBasals]);

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(1);
        var standing = _store.Unread.Standing.Values.Should().ContainSingle().Subject;
        standing.Kind.Should().Be(UnreadRecordKind.Insulin);
        standing.At.Should().NotBeNull();

        await SyncAsync(new GlookoEndpointHandler(tempBasalRate: "0.8"), useV3Api, types: [SyncDataType.Boluses]);
        _store.Unread.Standing.Should().ContainSingle("a sync without temp basals reads none");

        await SyncAsync(new GlookoEndpointHandler(tempBasalRate: "0.8"), useV3Api, types: [SyncDataType.TempBasals]);
        _store.Unread.Standing.Should().BeEmpty();
    }
}
