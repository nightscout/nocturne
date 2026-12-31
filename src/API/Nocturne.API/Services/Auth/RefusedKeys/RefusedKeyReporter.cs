using System.Collections.Concurrent;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth.RefusedKeys;

/// <summary>
/// Decides whether a finished request was refused for its key, and reports it: names the key, counts
/// it in <see cref="RefusedKeyLog"/> and brings the owners' notices up to date.
/// </summary>
/// <remarks>
/// The request only queues what the report needs, so the answer never waits for the naming, which
/// reads the database. A site names one refusal at a time and queues at most <see cref="MaxQueued"/>;
/// a flood past that is counted without a line. The notices follow at most once per
/// <see cref="NoticeInterval"/>, the last refusal included, and one that fails is sent again after it.
/// </remarks>
public sealed class RefusedKeyReporter(
    IServiceScopeFactory scopes,
    RefusedKeyLog log,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<RefusedKeyReporter> logger)
{
    /// <summary>
    /// The user agent of the web bridge, which signs in to the API with a socket client's credential
    /// (<c>API_USER_AGENT</c> in <c>src/Web/packages/bridge/src/lib/socketio-server.ts</c>). Its
    /// requests carry the server's address, which would tell an owner nothing.
    /// </summary>
    internal const string BridgeUserAgent = "Nocturne-Bridge";

    internal const int MaxQueued = 32;
    internal static readonly TimeSpan NoticeInterval = TimeSpan.FromMinutes(1);

    private const string Actor = "service:refused-keys";

    private readonly ConcurrentDictionary<Guid, Site> _sites = new();

    /// <summary>Reports the request if its key was refused. Never throws.</summary>
    public void Observe(HttpContext context)
    {
        try
        {
            if (context.GetPresentedKeys() is not { Count: > 0 } keys
                || context.GetTenantContext() is not { } tenant
                || !WasRefused(context))
                return;

            var userAgent = context.Request.Headers.UserAgent.FirstOrDefault();
            if (userAgent == BridgeUserAgent)
                return;

            Queue(tenant, new Refusal(
                [.. keys],
                RefusedKeyText.Plain(context.GetClientAddress()),
                RefusedKeyText.AppOf(userAgent),
                time.GetUtcNow()));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record a refused key");
        }
    }

    /// <remarks>
    /// A share host and a socket evaluate no key here: the one ignores every credential, and the hubs
    /// answer for their own. A dead session cookie ends the sign-in before any key beside it is judged,
    /// so such a request presents none.
    /// </remarks>
    private static bool WasRefused(HttpContext context) =>
        context.GetAuthContext() is not { IsAuthenticated: true }
        && !context.HasExchangedKey()
        && !context.IsShareAccess()
        && !context.IsWrappedPublicAccess()
        && !context.Request.Path.StartsWithSegments("/hubs");

    private void Queue(TenantContext tenant, Refusal refusal)
    {
        var site = _sites.GetOrAdd(tenant.TenantId, _ => new Site());
        lock (site)
        {
            if (site.Queued.Count >= MaxQueued)
            {
                if (!refusal.MayNotCount)
                    log.Record(tenant.TenantId, source: null, refusal.At);
                return;
            }

            site.Queued.Enqueue(refusal);
            if (site.IsDraining)
                return;
            site.IsDraining = true;
        }

        Detach(() => DrainAsync(tenant, site));
    }

    private static void Detach(Func<Task> work) => _ = ExecutionFlow.WithoutFlow(() => Task.Run(work));

    private async Task DrainAsync(TenantContext tenant, Site site)
    {
        while (true)
        {
            Refusal refusal;
            lock (site)
            {
                if (!site.Queued.TryDequeue(out refusal!))
                {
                    site.IsDraining = false;
                    return;
                }
            }

            RefusedKeySource? source = null;
            try
            {
                source = await NameAsync(tenant, refusal);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not name a refused key of tenant {TenantId}", tenant.TenantId);
            }

            if (source is null && refusal.MayNotCount)
                continue;

            log.Record(tenant.TenantId, source, refusal.At);
            ScheduleNotice(tenant, site);
        }
    }

    /// <returns>Null when no key of the request turns out to be a refused one.</returns>
    private async Task<RefusedKeySource?> NameAsync(TenantContext tenant, Refusal refusal)
    {
        await using var scope = TenantJobScope.Open(scopes, tenant, Actor);
        var grants = scope.ServiceProvider.GetRequiredService<IOAuthGrantRepository>();
        var members = scope.ServiceProvider.GetRequiredService<ITenantMembershipRepository>();

        foreach (var key in refusal.Keys)
        {
            if (await FindAsync(grants, key) is { } grant
                && (!key.CountsOnlyIfGrantEnded || grant.IsRevoked || grant.ExpiresAt <= refusal.At.UtcDateTime))
                return new RefusedKeySource(
                    refusal.Address, refusal.App, await KindOfAsync(members, tenant.TenantId, grant, refusal.At.UtcDateTime), grant.Id,
                    RefusedKeyText.Plain(grant.Label)
                    ?? (grant.GrantType == OAuthGrantTypes.Direct ? null : RefusedKeyText.Plain(grant.Client?.DisplayName)));
        }

        return refusal.MayNotCount
            ? null
            : new RefusedKeySource(refusal.Address, refusal.App, RefusedKeyKind.UnknownKey, null, null);
    }

    private static async Task<OAuthGrantRecord?> FindAsync(IOAuthGrantRepository grants, PresentedKey key)
    {
        if (key.GrantId is { } grantId)
            return await grants.GetAsync(grantId, CancellationToken.None);

        foreach (var lookup in key.Lookups)
        {
            if (await grants.FindNewestDirectGrantAsync(lookup, CancellationToken.None) is { } grant)
                return grant;
        }

        return null;
    }

    /// <remarks>
    /// A pause goes before what the grant itself is, because it refuses every key of the member. A grant that is
    /// neither revoked nor expired was otherwise refused because its holder is inactive or no longer a member,
    /// which an owner knows as a revoked key.
    /// </remarks>
    private static async Task<RefusedKeyKind> KindOfAsync(
        ITenantMembershipRepository members, Guid tenantId, OAuthGrantRecord grant, DateTime at)
    {
        var isKey = grant.GrantType == OAuthGrantTypes.Direct;
        if (await members.FindMemberAsync(tenantId, grant.SubjectId, CancellationToken.None) is { Pause: not null } holder
            && !MembershipLiveness.HasEnded(holder.AccessEndsAt, at))
            return isKey ? RefusedKeyKind.PausedMemberKey : RefusedKeyKind.PausedMemberAppConnection;

        var expired = !grant.IsRevoked && grant.ExpiresAt <= at;
        return isKey
            ? expired ? RefusedKeyKind.ExpiredKey : RefusedKeyKind.RevokedKey
            : expired ? RefusedKeyKind.ExpiredAppConnection : RefusedKeyKind.RevokedAppConnection;
    }

    private void ScheduleNotice(TenantContext tenant, Site site)
    {
        if (log.GetOpen(tenant.TenantId) is null)
            return;

        TimeSpan wait;
        lock (site)
        {
            if (site.IsNoticeDue)
                return;
            site.IsNoticeDue = true;
            wait = site.NoticeSentAt + NoticeInterval - time.GetUtcNow() ?? TimeSpan.Zero;
        }

        Detach(() => SendNoticeAsync(tenant, site, wait));
    }

    private async Task SendNoticeAsync(TenantContext tenant, Site site, TimeSpan wait)
    {
        try
        {
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, time, lifetime.ApplicationStopping);

            lock (site)
            {
                site.IsNoticeDue = false;
                site.NoticeSentAt = time.GetUtcNow();
            }

            if (log.GetOpen(tenant.TenantId) is not { } notice)
                return;

            await using var scope = TenantJobScope.Open(scopes, tenant, Actor);
            if (!await scope.ServiceProvider.GetRequiredService<RefusedKeyNotifier>()
                    .NotifyAsync(tenant.TenantId, notice, lifetime.ApplicationStopping))
                ScheduleNotice(tenant, site);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not tell the owners of tenant {TenantId} about refused keys", tenant.TenantId);
            ScheduleNotice(tenant, site);
        }
    }

    private sealed record Refusal(IReadOnlyList<PresentedKey> Keys, string? Address, string? App, DateTimeOffset At)
    {
        /// <summary>Whether it counts only once a key of it is named, because each may be a token that merely ran out.</summary>
        internal bool MayNotCount => Keys.All(key => key.CountsOnlyIfGrantEnded);
    }

    private sealed class Site
    {
        internal Queue<Refusal> Queued { get; } = new();

        internal bool IsDraining { get; set; }

        internal bool IsNoticeDue { get; set; }

        internal DateTimeOffset? NoticeSentAt { get; set; }
    }
}
