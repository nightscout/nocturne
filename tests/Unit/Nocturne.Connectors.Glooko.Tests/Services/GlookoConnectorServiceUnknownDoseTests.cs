using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A sync says how many boluses it left out because their delivered amount is unknown.</summary>
[Trait("Category", "Unit")]
public class GlookoConnectorServiceUnknownDoseTests
{
    private const string ProgrammedOnly = "\"programmedUnits\":6.0";

    private readonly StoringConnectorPublisher _store = new();
    private readonly ListLogger<GlookoConnectorService> _log = new();

    private int Stored<T>() => _store.Stored.Keys.Count(key => key.Type == typeof(T).Name);

    private Task<SyncResult> SyncAsync(
        GlookoEndpointHandler handler, bool useV3Api, StaticGlookoTokenProvider? tokenProvider = null,
        params SyncDataType[] types) =>
        GlookoSyncHarness.Service(handler, publisher: _store, tokenProvider: tokenProvider, logger: _log)
            .SyncDataAsync(
                new SyncRequest { DataTypes = [.. types], From = DateTime.UtcNow.AddDays(-3) },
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
            SyncDataType.Boluses, SyncDataType.Profiles);

        tokenProvider.AcquireCount.Should().Be(2);
        result.DosesUnreadable.Should().Be(1);
    }

    [Fact]
    public async Task The_log_says_how_the_doses_of_a_v3_series_were_read()
    {
        await SyncAsync(UnknownDoses(), useV3Api: true, types: [SyncDataType.Boluses]);

        _log.Warnings.Should().ContainSingle(message => message.Contains("deliveredBolus"))
            .Which.Should().EndWith(
                "deliveredBolus: 1 boluses, 1 with no deliveredUnits "
                + "(1 of them with programmedUnits, 0 read from y), 1 left out");
    }

    [Fact]
    public async Task A_v3_sync_whose_doses_are_all_known_logs_nothing_about_them()
    {
        var result = await SyncAsync(
            new GlookoEndpointHandler(withBolusAndGlucose: true), useV3Api: true, types: [SyncDataType.Boluses]);

        result.DosesUnreadable.Should().Be(0);
        Stored<Bolus>().Should().Be(1);
        _log.Warnings.Should().NotContain(message => message.Contains("deliveredBolus"));
    }
}
