using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Glooko.Configurations;

/// <summary>
///     Has every sync go on in the mode the stored records are of (<see cref="GlookoReadState"/>), whatever changed the
///     setting: a person, the server configuration or a new default. Only a confirmed change moves it, or a connector
///     that holds no records.
/// </summary>
public sealed class GlookoConfigurationLoader(
    ConnectorConfigurationLoader<GlookoConnectorConfiguration> inner,
    IConnectorConfigurationRepository configurations,
    ISourceOwnedDataReader records,
    IConnectorFoodEntryRepository foodEntries,
    ISystemEventRepository alarms,
    TimeProvider clock,
    ILogger<GlookoConfigurationLoader> logger)
    : IConnectorConfigurationLoader<GlookoConnectorConfiguration>
{
    private static readonly string ConnectorName =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoConnectorConfiguration)).ConnectorName;

    public async Task<GlookoConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
    {
        var configuration = await inner.LoadForTenantAsync(ct);
        if (!configuration.Enabled)
            return configuration;

        var asked = configuration.ReadMode();
        var state = GlookoReadState.Read(await configurations.GetVendorStateAsync(
            ConnectorName, ConnectorVendorStateKeys.ReadMode, ct));
        if (state is null || (state.Mode != asked && !state.DeleteStopped && !await HoldsRecordsAsync(ct)))
        {
            var mode = state is not null ? asked : await GlookoModeKinds.OfNewestDayAsync(
                configuration, await records.LatestTreatmentTimestampAsync(DataSources.GlookoConnector, ct),
                (kind, prefix) => records.DaysOfIdsAsync(DataSources.GlookoConnector, kind, prefix, ct));
            var alarm = (await alarms.GetSystemEventsAsync(
                to: clock.GetUtcNow().ToUnixTimeMilliseconds(), source: DataSources.GlookoConnector, count: 1,
                cancellationToken: ct)).FirstOrDefault();
            state = new GlookoReadState(mode, NotBefore: GlookoModeKinds.AlarmsNotBefore(mode, alarm, state));
            await configurations.SetVendorStateAsync(ConnectorName, ConnectorVendorStateKeys.ReadMode, state.ToJson(), ct);
        }

        if (state.Mode != asked)
            logger.LogInformation(
                "Glooko goes on in the mode {Mode}, since the change to {Asked} is not confirmed", state.Mode, asked);
        configuration.GoOnReading(state);
        return configuration;
    }

    private async Task<bool> HoldsRecordsAsync(CancellationToken ct) =>
        await records.HoldsRowsByDataSourceAsync(DataSources.GlookoConnector, ct)
        || await foodEntries.DescribeSourceAsync(DataSources.GlookoConnector, null, clock.GetUtcNow().UtcDateTime, ct) is not null;
}
