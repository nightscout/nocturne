using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Uploads;

/// <summary>
/// Removes the <see cref="UploadedCredentials"/> a tenant's records were stored with before uploads lost them
/// (<see cref="IStoredCredentialSweep"/>), and tells the owners of each API key that still opens the site, since
/// everyone who could read those records could read it.
/// </summary>
/// <remarks>
/// <para>
/// The keys of a page are looked up and their notices sent before the page is written, so a notice that fails fails the
/// run with the values still there to look up again. A value found is in no log, cursor, exception or notice.
/// </para>
/// <para>
/// A pass that removed something is followed by another, for a row an older replica wrote behind it during a deploy.
/// <see cref="JobCursor.Page"/> is the table, plus <see cref="PassRemoved"/> once the pass has removed something.
/// </para>
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Removes the secret and token an upload left in the unknown fields a record keeps (additional_properties, metadata, extras), in SQL. The upstream copy keeps them, and no identity or fingerprint column is written.")]
internal sealed class RemoveStoredCredentialsJob(
    OwnerNotices ownerNotices, ILogger<RemoveStoredCredentialsJob> logger, int pagesPerRun = RemoveStoredCredentialsJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "remove-stored-credentials";

    internal const int PagesPerRun = 20;

    /// <summary>More than the tables ever are, so a table added to the walk moves no saved cursor.</summary>
    internal const int PassRemoved = 1000;

    /// <summary>The source and the ledger kind of the notice.</summary>
    internal const string NoticeSource = "stored-credentials";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="BackfillJobs.MaxConcurrency"/>
    public int MaxConcurrency => BackfillJobs.MaxConcurrency;

    public string ConcurrencyGroup => BackfillJobs.ConcurrencyGroup;

    /// <summary>Spreads the tenants' first runs over an hour, so a deploy does not start them all at once.</summary>
    public TimeSpan Spread => TimeSpan.FromHours(1);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var sweep = run.Services.GetRequiredService<IStoredCredentialSweep>();
        var (pass, table) = Math.DivRem(run.Cursor?.Page ?? 0, PassRemoved);
        var after = run.Cursor is { At: { } at, Id: { } id } ? new StoredCredentialPosition(at, id) : null;
        var (passRemoved, removed) = (pass > 0, 0);
        try
        {
            for (var pages = 0; pages < pagesPerRun; pages++)
            {
                var page = await sweep.ReadAsync(table, after, TenantSweepPaging.PageSize, ct);
                if (page.Holding.Count > 0)
                {
                    await TellOwnersAsync(run, page.Values, ct);
                    removed += await sweep.RemoveAsync(table, page, ct);
                    passRemoved = true;
                }

                if (page.Last is { } last)
                {
                    after = last;
                    await Task.Delay(page.Holding.Count > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
                    continue;
                }

                (table, after) = (table + 1, null);
                if (table < sweep.TableCount)
                    continue;
                if (!passRemoved)
                    return JobOutcome.Done;
                (table, passRemoved) = (0, false);
            }

            return JobOutcome.Resume(new JobCursor(after?.At, after?.Id, table + (passRemoved ? PassRemoved : 0)), run.StartedAt);
        }
        finally
        {
            if (removed > 0)
                logger.LogInformation(
                    "Removed an API secret or token from {Count} stored record(s) of tenant {TenantId}", removed, run.RequiredTenant.TenantId);
        }
    }

    private async Task TellOwnersAsync(JobRun run, IReadOnlyList<string> values, CancellationToken ct)
    {
        var tenant = run.RequiredTenant.TenantId;
        var keys = new Dictionary<Guid, DirectGrantCredential>();
        foreach (var value in values)
        {
            await foreach (var key in OpenedByAsync(run, value, ct))
                keys.TryAdd(key.Id, key);
        }

        if (keys.Count == 0)
            return;

        var subjects = run.Services.GetRequiredService<ISubjectRepository>();
        var devices = await subjects.FindDeviceSubjectAsync(ct);
        var owners = await run.Services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenant, ct);
        foreach (var key in keys.Values)
        {
            foreach (var owner in owners)
            {
                // Connections lists an owner their own keys and those of the site's devices.
                var listed = key.SubjectId == devices || key.SubjectId.ToString() == owner;
                await ownerNotices.ReconcileAsync(
                    run.Services, tenant, owner,
                    Notice(key, listed),
                    clear: false, ct);
            }
        }
    }

    /// <summary>
    /// The live keys of the tenant that <paramref name="value"/> is, by each way a request can present it: as a token,
    /// as the hash of a secret, or as the secret itself. The lookup does not count as a use of the key.
    /// </summary>
    /// <remarks>A signed access token ends by itself after some minutes, so it is not looked up.</remarks>
    private static async IAsyncEnumerable<DirectGrantCredential> OpenedByAsync(
        JobRun run, string value, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (value.Length == 0 || value.StartsWith("eyJ", StringComparison.Ordinal))
            yield break;

        var grants = run.Services.GetRequiredService<IOAuthGrantRepository>();
        var tenant = run.RequiredTenant.TenantId;
        var now = run.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (await DirectGrantTokenHandler.FindActiveGrantAsync(
                grants, DirectGrantTokenHandler.WithPrefix(value), tenant, now, ct, legacyToken: value) is { } token)
            yield return token.Grant;

        foreach (var hash in (string[])[value.ToLowerInvariant(), HashUtils.Sha1Hex(value)])
        {
            if (await grants.FindLiveDirectGrantAsync(tenant, new DirectGrantLookup.ByLegacySecretHash(hash), now, ct) is { } secret)
                yield return secret.Grant;
        }
    }

    private static OwnerNotice Notice(DirectGrantCredential key, bool listed)
    {
        var metadata = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(key.Label))
            metadata[NotificationParameters.KeyName] = key.Label;

        return new OwnerNotice(
            NoticeSource, NoticeSource, InAppNotificationType.ApiKeyStoredInRecords, key.Id.ToString(),
            NotificationLabel.ApiKeyInRecords, NotificationUrgency.Warn)
        {
            Subtitle = (listed, key.Scopes.Contains(Scope.FullAccess)) switch
            {
                (true, true) => NotificationLabel.ApiKeyInRecordsFullAccessSubtitle,
                (true, false) => NotificationLabel.ApiKeyInRecordsSubtitle,
                (false, true) => NotificationLabel.ApiKeyInRecordsMemberFullAccessSubtitle,
                (false, false) => NotificationLabel.ApiKeyInRecordsMemberSubtitle,
            },
            Metadata = metadata,
            Actions =
            [
                new NotificationActionDto
                {
                    ActionId = NotificationActionId.ManageKeys.ToWireString(),
                    Label = NotificationLabel.ManageKeys.ToWireString(),
                },
            ],
            // Each key has a notice of its own.
            Supersedes = _ => false,
        };
    }
}
