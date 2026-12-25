using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The configuration keys of the connector settings one startup reader could not read. The keys
///     only: a secret can be written under the wrong key.
/// </summary>
public sealed record RefusedConnectorSettings(IReadOnlyCollection<string> Keys);

/// <summary>
///     Warns once per key of the connector settings that could not be read. Connectors are bound while services
///     are registered, before there is a logger, and all of them read the shared section.
/// </summary>
internal sealed class RefusedConnectorSettingsWarning(
    IEnumerable<RefusedConnectorSettings> refused,
    ILogger<RefusedConnectorSettingsWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var key in refused.SelectMany(settings => settings.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            logger.LogWarning("The value of the connector setting {SettingKey} cannot be used. An Enabled in a section is then read as if it said false; any other setting is ignored", key);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
