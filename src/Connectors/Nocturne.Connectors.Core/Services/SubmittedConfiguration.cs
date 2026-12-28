using System.Text.Json;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Binds the configuration and secrets of a form that is not saved over the connector's startup defaults,
///     into a transient configuration a caller signs in with once. Nothing is persisted.
/// </summary>
internal sealed class SubmittedConfiguration<TConfig>(
    IConnectorRegistration<TConfig> registration,
    IConnectorConfigurationService configService)
    where TConfig : BaseConnectorConfiguration, new()
{
    private readonly ConnectorConfigurationReader<TConfig> _reader = new(registration, configService);

    /// <param name="configuration">The non-secret values, or null for none.</param>
    /// <param name="secrets">The submitted secrets, keyed by camelCase property name.</param>
    /// <param name="storedSecrets">
    ///     The secrets to take from the store. When any are named, the stored configuration is bound and
    ///     <paramref name="configuration"/> is only compared with it.
    /// </param>
    /// <param name="differs">Whether the submitted configuration (second) departs from the stored one (first).</param>
    /// <param name="ct">Cancels the reads of the store.</param>
    /// <exception cref="InvalidVerificationRequestException">
    ///     A stored key is not a secret of the connector or is also submitted.
    /// </exception>
    public async Task<BoundSubmission<TConfig>> BindAsync(
        JsonDocument? configuration,
        Dictionary<string, string> secrets,
        IReadOnlyCollection<string> storedSecrets,
        Func<TConfig, TConfig, bool> differs,
        CancellationToken ct)
    {
        TConfig config;
        if (storedSecrets.Count == 0)
        {
            config = ConnectorConfigurationReader<TConfig>.Seed(await _reader.DefaultsWithoutSecretsAsync(ct), configuration);
        }
        else
        {
            var secretKeys = ConnectorConfigurationBinder.SecretKeyNames(typeof(TConfig));
            foreach (var key in storedSecrets)
            {
                if (!secretKeys.Contains(key))
                    throw new InvalidVerificationRequestException("A stored secret the request names is not a secret of this connector.");
                if (secrets.ContainsKey(key))
                    throw new InvalidVerificationRequestException($"'{key}' is both submitted and stored.");
            }

            try
            {
                // A stored secret is only ever sent where the tenant's stored configuration already
                // sends it, so a caller cannot point it at a server of their choosing.
                var defaults = await _reader.DefaultsWithoutSecretsAsync(ct);
                config = await _reader.ReadConfigurationAsync(defaults, ct)
                         ?? ConnectorConfigurationReader<TConfig>.Seed(defaults, null);
                if (configuration != null
                    && differs(config, ConnectorConfigurationReader<TConfig>.Seed(config, configuration)))
                    return new(BoundSubmissionState.DiffersFromStored, null);

                await _reader.ApplySecretsAsync(config, storedSecrets, ct);
            }
            catch (JsonException)
            {
                return new(BoundSubmissionState.StoredUnreadable, null);
            }
        }

        ConnectorConfigurationBinder.ApplySecretsToConfig(secrets, config);

        if (config.MissingRequiredProperties().Count > 0)
            return new(BoundSubmissionState.Incomplete, null);

        // One attempt, whatever the submitted budget says. A sync retries a provider that is
        // briefly unwell; a caller waiting on "test these credentials" wants an answer, and
        // ProductionRetryDelayStrategy's backoff starts at 30 seconds — at the default three
        // attempts a retryable 503 would hold the request for a minute and a half.
        config.MaxRetryAttempts = 0;

        return new(BoundSubmissionState.Bound, config);
    }
}

internal enum BoundSubmissionState
{
    Bound,

    /// <summary>A required value is neither submitted, stored nor a default.</summary>
    Incomplete,

    /// <summary>The stored configuration or secrets do not parse.</summary>
    StoredUnreadable,

    /// <summary>A stored secret was asked for, and the submitted configuration is not the one it belongs to.</summary>
    DiffersFromStored,
}

/// <param name="State">Whether the submission can be signed in with, or why not.</param>
/// <param name="Config">The bound configuration; null unless <paramref name="State"/> is <see cref="BoundSubmissionState.Bound"/>.</param>
internal sealed record BoundSubmission<TConfig>(BoundSubmissionState State, TConfig? Config);
