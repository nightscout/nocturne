using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout;

public class NightscoutConnectorInstaller()
    : TenantUrlConnectorInstaller<NightscoutConnectorConfiguration, NightscoutConnectorService>(
        new ConnectorOptions(),
        config => config.Url)
{
    /// <summary>The client the real-time listener's Socket.IO polling and WebSocket transports send through.</summary>
    public const string RealtimeHttpClientName = "NightscoutRealtime";

    /// <summary>
    ///     The write-back breaker is registered on an instance that turns the connector off too: the
    ///     transition status endpoint reads it there.
    /// </summary>
    protected override void InstallUnconditional(
        IServiceCollection services,
        NightscoutConnectorConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<NightscoutCircuitBreaker>();
        services.AddSingleton<IConnectorWriteBackPauses>(sp => sp.GetRequiredService<NightscoutCircuitBreaker>());
        services.AddSingleton<IConnectorWriteBackBreaker>(sp => sp.GetRequiredService<NightscoutCircuitBreaker>());
        services.AddConnectorCacheInvalidator<NightscoutCircuitBreaker>();
    }

    /// <summary>
    ///     Every client of this connector keeps the site's path out of its telemetry
    ///     (<see cref="NightscoutClientBuilderExtensions.KeepNightscoutPathOutOfTelemetry"/>).
    /// </summary>
    protected override IHttpClientBuilder ConfigureClient(
        IHttpClientBuilder builder,
        NightscoutConnectorConfiguration config) =>
        base.ConfigureClient(builder, config).KeepNightscoutPathOutOfTelemetry();

    protected override void InstallAdditional(
        IServiceCollection services,
        NightscoutConnectorConfiguration config)
    {
        services.TryAddSingleton<NightscoutLookups>();

        void RegisterWriteBackClient<TSink>() where TSink : class =>
            ConfigureClient(services.AddHttpClient<TSink>(), config);

        RegisterWriteBackClient<NightscoutEntryWriteBackSink>();
        RegisterWriteBackClient<NightscoutTreatmentWriteBackSink>();
        RegisterWriteBackClient<NightscoutDeviceStatusWriteBackSink>();
        RegisterWriteBackClient<NightscoutProfileWriteBackSink>();
        RegisterWriteBackClient<NightscoutFoodWriteBackSink>();
        RegisterWriteBackClient<NightscoutActivityWriteBackSink>();
        services.AddTransient<ITreatmentUpstreamDeletion>(sp => sp.GetRequiredService<NightscoutTreatmentWriteBackSink>());
        services.AddTransient<ITreatmentUpstream>(sp => sp.GetRequiredService<NightscoutTreatmentWriteBackSink>());
        services.AddTransient<IUpstreamDeletion<Activity>>(sp => sp.GetRequiredService<NightscoutActivityWriteBackSink>());
        services.AddTransient<IUpstreamDeletion<Entry>>(sp => sp.GetRequiredService<NightscoutEntryWriteBackSink>());
        services.AddTransient<IUpstreamDeletion<DeviceStatus>>(sp => sp.GetRequiredService<NightscoutDeviceStatusWriteBackSink>());
        services.AddTransient<IUpstreamDeletion<Food>>(sp => sp.GetRequiredService<NightscoutFoodWriteBackSink>());
        services.AddTransient<IUpstreamDeletion<Profile>>(sp => sp.GetRequiredService<NightscoutProfileWriteBackSink>());

        ConfigureClient(services.AddHttpClient(RealtimeHttpClientName), config);
    }
}
