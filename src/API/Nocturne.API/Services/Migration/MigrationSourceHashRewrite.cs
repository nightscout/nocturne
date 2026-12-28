using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.API.Authorization;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Migration;

/// <summary>
/// Keys every migration source stored before its digests were keyed: wraps an unkeyed
/// <c>source_identifier</c> and <c>nightscout_api_secret_hash</c> in the instance-keyed HMAC that
/// <see cref="MigrationJob.ApiSourceIdentifier"/>, <see cref="MigrationJob.MongoSourceIdentifier"/> and
/// <see cref="MigrationJob.HashNightscoutApiSecret"/> compute, over the SHA-256 digest the row already
/// holds, so the pass needs neither the URL nor the secret.
/// </summary>
/// <remarks>
/// A data pass of <c>DatabaseStartup</c>, so it finishes before the server serves: an import, or the
/// pending-migration check, that met an unkeyed row would not find it, and would take the site for a
/// new source. Each tenant's rows are read and written through a context pinned to it, which FORCE ROW
/// LEVEL SECURITY requires. A keyed value carries <see cref="HashUtils.HmacSha256Prefix"/> and is left
/// alone, so a later run writes nothing.
/// </remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Writes only source_identifier and nightscout_api_secret_hash of migration_sources, which write-back never sends. The guard reads the file of the import job, whose key derivation the pass calls, as written, hence the declaration.")]
internal static class MigrationSourceHashRewrite
{
    /// <summary>What a run did, for its summary line.</summary>
    internal readonly record struct Summary(int TenantsChecked, int Rewritten, IReadOnlyList<Guid> FailedTenants)
    {
        public int TenantsFailed => FailedTenants.Count;
    }

    /// <summary>Keys every tenant's sources through the root-resolved context factory.</summary>
    public static Task<Summary> RunAsync(IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(
            services.GetRequiredService<ITenantRepository>(),
            services.GetRequiredService<INocturneDbContextFactory>(),
            InstanceKeyDigest.ResolveKey(services.GetRequiredService<IConfiguration>()),
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigrationSourceHashRewrite)),
            ct);

    /// <param name="contexts">
    /// A factory whose contexts read as no reader: each tenant's sources are read and written through a
    /// context pinned to it.
    /// </param>
    /// <param name="instanceKey">
    /// The key the digests are keyed with. Empty only where the API starts without one (tests), and then
    /// no source can be keyed, so the pass writes nothing.
    /// </param>
    internal static async Task<Summary> RunAsync(
        ITenantRepository tenantRepository,
        INocturneDbContextFactory contexts,
        string instanceKey,
        ILogger logger,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(instanceKey))
        {
            logger.LogWarning("No instance key is configured, so the migration source digests stay unkeyed");
            return new Summary(0, 0, []);
        }

        var hmacKey = MigrationJob.DeriveSourceHmacKey(instanceKey);
        var tenants = await tenantRepository.ListIdsAsync(activeOnly: false, ct);
        var rewritten = 0;
        var failedTenants = new List<Guid>();
        foreach (var tenant in tenants)
        {
            try
            {
                await using var db = await contexts.CreateForTenantAsync(tenant, ct);
                var unkeyed = await db.MigrationSources
                    .Where(s => !s.SourceIdentifier.StartsWith(HashUtils.HmacSha256Prefix)
                        || (s.NightscoutApiSecretHash != null
                            && !s.NightscoutApiSecretHash.StartsWith(HashUtils.HmacSha256Prefix)))
                    .ToListAsync(ct);
                if (unkeyed.Count == 0)
                    continue;

                foreach (var source in unkeyed)
                {
                    if (!HashUtils.IsHmacSha256(source.SourceIdentifier))
                        source.SourceIdentifier = HashUtils.HmacSha256OverDigest(hmacKey, source.SourceIdentifier);

                    if (source.NightscoutApiSecretHash is { Length: > 0 } secretHash && !HashUtils.IsHmacSha256(secretHash))
                        source.NightscoutApiSecretHash = HashUtils.HmacSha256OverDigest(hmacKey, secretHash);
                }

                await db.SaveChangesAsync(ct);
                rewritten += unkeyed.Count;
            }
            catch (DbUpdateException ex)
            {
                failedTenants.Add(tenant);
                LogTenantFailed(logger, ex, tenant);
            }
            catch (DbException ex)
            {
                failedTenants.Add(tenant);
                LogTenantFailed(logger, ex, tenant);
            }
            catch (RetryLimitExceededException ex)
            {
                failedTenants.Add(tenant);
                LogTenantFailed(logger, ex, tenant);
            }
        }

        logger.LogInformation(
            "Migration source digests: keyed {Rewritten} source(s) of {Tenants} tenant(s), failed on {TenantsFailed} tenant(s)",
            rewritten, tenants.Count, failedTenants.Count);
        return new Summary(tenants.Count, rewritten, failedTenants);
    }

    private static void LogTenantFailed(ILogger logger, Exception ex, Guid tenant) =>
        logger.LogError(ex, "Keying the migration source digests failed for tenant {TenantId}", tenant);
}
