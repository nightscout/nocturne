using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Stores each address a tenant's connector configurations still hold only in the configuration as a
/// save stores it (<see cref="ConnectorAddressStore.Seal"/>): encrypted, with the configuration
/// holding its shown form. A configuration saved before the encrypted store holds its addresses in
/// full until this runs.
/// </summary>
/// <remarks>
/// An empty tenant may add an origin-only connector before it has an encryption key. Its ledger row
/// must remain resumable until a key is configured; <see cref="MissingKeyRetryAfter"/> bounds the wait after restart.
/// A row whose stored address does not decrypt is left as it is and logged. A row
/// whose configuration changed between this run's read and its write (a save, or the connector
/// turned on or off) is not written
/// (<see cref="IConnectorConfigurationRepository.SealAddressesAsync"/>) and counts as left too. While
/// any row is left, the job comes due again <see cref="RetryAfter"/> later, so the row is sealed
/// without a save once it can be.
/// </remarks>
internal sealed class ConnectorAddressBackfillJob(ILogger<ConnectorAddressBackfillJob> logger) : IScheduledJob
{
    internal const string JobName = "connector-address-encryption-backfill-v2";

    internal static readonly TimeSpan MissingKeyRetryAfter = TimeSpan.FromMinutes(1);

    internal static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var encryption = run.Services.GetRequiredService<ISecretEncryptionService>();
        if (!encryption.IsConfigured)
            return JobOutcome.Resume(null, run.StartedAt + MissingKeyRetryAfter);

        var configurations = run.Services.GetRequiredService<IConnectorConfigurationRepository>();

        var sealedCount = 0;
        var left = 0;
        foreach (var record in await configurations.ListAsync(ct))
        {
            var addresses = ConnectorAddresses.Of(record.ConnectorName);
            var ciphertexts = SecretMap.Parse(record.EncryptedAddressesJson);
            using var stored = JsonDocument.Parse(record.ConfigurationJson);
            if (addresses.Named(stored).Keys.All(ciphertexts.ContainsKey))
                continue;

            var decrypted = encryption.DecryptEach(record.EncryptedAddressesJson);
            if (decrypted.Values.Any(value => value is null))
            {
                logger.LogWarning(
                    "Left the addresses of connector {ConnectorName} of tenant {TenantId} in the configuration: a stored address does not decrypt",
                    record.ConnectorName, tenantId);
                left++;
                continue;
            }

            // Only the raw row holds legacy addresses; Reveal deliberately makes them unreadable.
            var document = JsonNode.Parse(record.ConfigurationJson)!.AsObject();
            foreach (var (key, address) in decrypted)
            {
                if (address is { Length: > 0 })
                    document[key] = address;
            }
            using var full = JsonDocument.Parse(document.ToJsonString());

            string configurationJson;
            string? encryptedAddressesJson;
            try
            {
                (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(encryption, addresses, full);
            }
            catch (SecretEncryptionNotConfiguredException)
            {
                logger.LogWarning(
                    "Left the addresses of connector {ConnectorName} of tenant {TenantId} in the configuration: secret encryption is not configured",
                    record.ConnectorName, tenantId);
                left++;
                continue;
            }

            if (encryptedAddressesJson is null)
                continue;

            if (await configurations.SealAddressesAsync(
                    record.ConnectorName, record.ConfigurationJson, configurationJson, encryptedAddressesJson, ct))
            {
                sealedCount++;
                foreach (var invalidator in run.Services.GetServices<IConnectorCacheInvalidator>())
                    invalidator.Invalidate(record.ConnectorName, tenantId);
            }
            else
                left++;
        }

        if (sealedCount > 0)
            logger.LogInformation(
                "Encrypted the addresses of {Count} connector configuration(s) of tenant {TenantId}", sealedCount, tenantId);

        return left == 0 ? JobOutcome.Done : JobOutcome.Resume(null, run.StartedAt + RetryAfter);
    }
}
