using System.Text.Json;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Stores each address a tenant's connector configurations still hold only in the configuration as a
/// save stores it (<see cref="ConnectorAddressStore.Seal"/>): encrypted, with the configuration
/// holding its shown form. A configuration saved before the encrypted store holds its addresses in
/// full until this runs; readers take them from there meanwhile.
/// </summary>
/// <remarks>
/// A row whose addresses cannot be sealed (encryption not configured and an address holds more than
/// its origin, or an address already stored does not decrypt) is left as it is and logged. A row
/// whose configuration changed between this run's read and its write (a save, or the connector
/// turned on or off) is not written
/// (<see cref="IConnectorConfigurationRepository.SealAddressesAsync"/>) and counts as left too. While
/// any row is left, the job comes due again <see cref="RetryAfter"/> later, so the row is sealed
/// without a save once it can be.
/// </remarks>
internal sealed class ConnectorAddressBackfillJob(ILogger<ConnectorAddressBackfillJob> logger) : IScheduledJob
{
    internal const string JobName = "connector-address-encryption-backfill";

    internal static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.Tenant!.TenantId;
        var configurations = run.Services.GetRequiredService<IConnectorConfigurationRepository>();
        var encryption = run.Services.GetRequiredService<ISecretEncryptionService>();

        var sealedCount = 0;
        var left = 0;
        foreach (var record in await configurations.ListAsync(ct))
        {
            var addresses = ConnectorAddresses.Of(record.ConnectorName);
            var ciphertexts = SecretMap.Parse(record.EncryptedAddressesJson);
            using var stored = JsonDocument.Parse(record.ConfigurationJson);
            if (addresses.Named(stored).Keys.All(ciphertexts.ContainsKey))
                continue;

            using var full = ConnectorAddressStore.Reveal(
                encryption, record.ConfigurationJson, record.EncryptedAddressesJson, out var unreadable);
            if (unreadable.Count > 0)
            {
                logger.LogWarning(
                    "Left the addresses of connector {ConnectorName} of tenant {TenantId} in the configuration: a stored address does not decrypt",
                    record.ConnectorName, tenantId);
                left++;
                continue;
            }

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
                sealedCount++;
            else
                left++;
        }

        if (sealedCount > 0)
            logger.LogInformation(
                "Encrypted the addresses of {Count} connector configuration(s) of tenant {TenantId}", sealedCount, tenantId);

        return left == 0 ? JobOutcome.Done : JobOutcome.Resume(null, run.StartedAt + RetryAfter);
    }
}
