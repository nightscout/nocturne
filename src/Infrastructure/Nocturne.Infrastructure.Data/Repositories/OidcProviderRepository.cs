using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IOidcProviderRepository"/> over <see cref="NocturneDbContext"/>: one context per
/// call, saving each write, or the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// Writes are tracked reads and saves.
/// </summary>
public class OidcProviderRepository : IOidcProviderRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly ILogger<OidcProviderRepository> _logger;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public OidcProviderRepository(INocturneDbContextFactory contexts, ILogger<OidcProviderRepository>? logger = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger ?? NullLogger<OidcProviderRepository>.Instance;
    }

    /// <summary>
    /// A repository whose calls run on <paramref name="unit"/>, which the caller owns and saves, so
    /// a provider row created for a provisioned owner's identity lands with the owner.
    /// </summary>
    public OidcProviderRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
        _logger = NullLogger<OidcProviderRepository>.Instance;
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private Task SaveAsync(NocturneDbContext db, CancellationToken ct) =>
        _unit is null ? db.SaveChangesAsync(ct) : Task.CompletedTask;

    private IQueryable<OidcProviderEntity> Providers(NocturneDbContext db) =>
        _unit is null ? db.OidcProviders.AsNoTracking() : db.OidcProviders;

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<OidcProviderRecord>> ListAsync(bool enabledOnly, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var providers = Providers(lease.Context);
        if (enabledOnly)
            providers = providers.Where(p => p.IsEnabled);
        var rows = await providers.OrderBy(p => p.DisplayOrder).ThenBy(p => p.Name).ToListAsync(ct);
        return rows.Select(ToRecord).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<OidcProviderRecord?> GetAsync(Guid providerId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var provider = await Providers(lease.Context).FirstOrDefaultAsync(p => p.Id == providerId, ct);
        return provider is null ? null : ToRecord(provider);
    }

    /// <inheritdoc/>
    public virtual async Task<OidcProviderRecord?> FindNocturneRelayAsync(string issuer, CancellationToken ct)
    {
        var stored = OidcIssuer.Stored(issuer);
        await using var lease = await OpenAsync(ct);
        var provider = await Providers(lease.Context)
            .FirstOrDefaultAsync(p => p.ProviderType == OidcProvider.NocturneRelayType && p.IssuerUrl == stored, ct);
        return provider is null ? null : ToRecord(provider);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> FindOrCreateByIssuerAsync(NewOidcProvider provider, CancellationToken ct)
    {
        if (_unit is null)
            throw new InvalidOperationException("Only a unit's transaction holds the sync lock until the new row commits.");

        var issuer = OidcIssuer.Stored(provider.IssuerUrl);
        // Stryker disable once Statement : the lock is a no-op on SQLite; TenantServiceProvisionOidcProviderPostgresTests pins it on PostgreSQL, which this project's mutate run does not reach
        await _unit.Context.LockOidcConfigSyncAsync(ct);
        var rows = await _unit.Context.OidcProviders.ToListAsync(ct);
        return ByStoredIssuer(rows, issuer)?.Id ?? await CreateAsync(provider with { IssuerUrl = issuer }, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateAsync(NewOidcProvider provider, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var entity = new OidcProviderEntity
        {
            Id = provider.Id ?? Guid.CreateVersion7(),
            Name = provider.Name,
            ProviderType = provider.ProviderType,
            OAuth2SettingsJson = provider.OAuth2SettingsJson,
            AppleSettingsJson = provider.AppleSettingsJson,
            IssuerUrl = provider.IssuerUrl,
            ClientId = provider.ClientId,
            ClientSecretEncrypted = provider.ClientSecretEncrypted,
            IsEnabled = provider.IsEnabled,
            DisplayOrder = provider.DisplayOrder,
            Icon = provider.Icon,
            ButtonColor = provider.ButtonColor,
            TrustEmailForAccountMatching = provider.TrustEmailForAccountMatching,
        };
        if (provider.Scopes is not null)
            entity.Scopes = [.. provider.Scopes];
        if (provider.ClaimMappingsJson is not null)
            entity.ClaimMappingsJson = provider.ClaimMappingsJson;
        if (provider.DefaultRoles is not null)
            entity.DefaultRoles = [.. provider.DefaultRoles];

        lease.Context.OidcProviders.Add(entity);
        await SaveAsync(lease.Context, ct);
        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<OidcProviderRecord?> UpdateAsync(Guid providerId, OidcProviderEdit edit, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var entity = await lease.Context.OidcProviders.FirstOrDefaultAsync(p => p.Id == providerId, ct);
        if (entity is null)
            return null;

        entity.Name = edit.Name;
        entity.ProviderType = edit.ProviderType;
        entity.OAuth2SettingsJson = edit.OAuth2SettingsJson;
        entity.AppleSettingsJson = edit.AppleSettingsJson;
        SetIssuer(lease.Context, entity, edit.IssuerUrl);
        entity.ClientId = edit.ClientId;
        if (edit.ClientSecretEncrypted is not null || edit.RemovesClientSecret)
        {
            entity.ClientSecretEncrypted = edit.ClientSecretEncrypted;
            entity.ClientSecretUnreadable = false;
            // Written even when it was false as read: a start may have marked the old secret since.
            lease.Context.Entry(entity).Property(p => p.ClientSecretUnreadable).IsModified = true;
        }
        entity.Scopes = [.. edit.Scopes];
        entity.ClaimMappingsJson = edit.ClaimMappingsJson;
        entity.DefaultRoles = [.. edit.DefaultRoles];
        entity.IsEnabled = edit.IsEnabled;
        entity.DisplayOrder = edit.DisplayOrder;
        entity.Icon = edit.Icon;
        entity.ButtonColor = edit.ButtonColor;
        entity.TrustEmailForAccountMatching = edit.TrustEmailForAccountMatching;

        await SaveAsync(lease.Context, ct);
        return ToRecord(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> DeleteAsync(Guid providerId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var entity = await lease.Context.OidcProviders.FirstOrDefaultAsync(p => p.Id == providerId, ct);
        if (entity is null)
            return false;

        lease.Context.OidcProviders.Remove(entity);
        await SaveAsync(lease.Context, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetEnabledAsync(Guid providerId, bool enabled, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var entity = await lease.Context.OidcProviders.FirstOrDefaultAsync(p => p.Id == providerId, ct);
        if (entity is null)
            return false;

        entity.IsEnabled = enabled;
        await SaveAsync(lease.Context, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> ReplaceSecretAsync(
        Guid providerId, byte[] stored, byte[] secret, bool unreadable, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.OidcProviders
            .Where(p => p.Id == providerId && p.ClientSecretEncrypted == stored)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ClientSecretEncrypted, secret)
                .SetProperty(p => p.ClientSecretUnreadable, unreadable), ct) > 0;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> CacheDiscoveryDocumentAsync(
        Guid providerId, string issuerUrl, string documentJson, DateTime cachedAt, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.OidcProviders
            .Where(p => p.Id == providerId && p.IssuerUrl == issuerUrl)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.DiscoveryDocumentJson, documentJson)
                .SetProperty(p => p.DiscoveryCachedAt, cachedAt)
                .SetProperty(p => p.UpdatedAt, cachedAt), ct) > 0;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">
    /// A unit stages the save, so the lock would end before the write.
    /// </exception>
    public virtual async Task<IReadOnlyDictionary<string, Guid>> SyncConfiguredAsync(IReadOnlyList<NewOidcProvider> configured, DateTime now, CancellationToken ct)
    {
        if (_unit is not null)
            throw new InvalidOperationException("A unit stages the save, so the sync lock would end before the write.");

        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockOidcConfigSyncAsync(token);
                return await SyncLockedAsync(db, configured, now, token);
            },
            ct: ct);
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">
    /// A unit stages the save, so the lock would end before the write.
    /// </exception>
    public virtual async Task SaveNocturneRelayAsync(string issuer, string? clientId, bool enabled, DateTime now, CancellationToken ct)
    {
        if (_unit is not null)
            throw new InvalidOperationException("A unit stages the save, so the sync lock would end before the write.");

        var stored = OidcIssuer.Stored(issuer);
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockOidcConfigSyncAsync(token);
                var rows = await db.OidcProviders
                    .Where(p => p.ProviderType == OidcProvider.NocturneRelayType || p.IssuerUrl == stored)
                    .ToListAsync(token);
                var target = rows.FirstOrDefault(p => p.IssuerUrl == stored)
                    ?? rows.FirstOrDefault(p => p.ProviderType == OidcProvider.NocturneRelayType);

                foreach (var other in rows.Where(p => p != target && p.IsEnabled))
                {
                    other.IsEnabled = false;
                    other.UpdatedAt = now;
                }

                if (target is null)
                {
                    if (!enabled || clientId is null)
                    {
                        await db.SaveChangesAsync(token);
                        return;
                    }

                    target = new OidcProviderEntity { Id = Guid.CreateVersion7(), CreatedAt = now };
                    db.OidcProviders.Add(target);
                }

                var changed = target.ProviderType != OidcProvider.NocturneRelayType
                    || target.IssuerUrl != stored
                    || clientId is not null && target.ClientId != clientId
                    || target.IsEnabled != enabled
                    || target.ClientSecretEncrypted is not null
                    || target.OAuth2SettingsJson is not null
                    || db.Entry(target).State == EntityState.Added;
                if (changed)
                {
                    target.Name = NocturneRelayName;
                    target.ProviderType = OidcProvider.NocturneRelayType;
                    target.OAuth2SettingsJson = null;
                    SetIssuer(db, target, stored);
                    if (clientId is not null)
                        target.ClientId = clientId;
                    target.ClientSecretEncrypted = null;
                    target.ClientSecretUnreadable = false;
                    target.Scopes = ["openid", "email", "profile"];
                    target.ClaimMappingsJson = "{}";
                    target.DefaultRoles = [];
                    target.IsEnabled = enabled;
                    target.DisplayOrder = int.MaxValue;
                    target.UpdatedAt = now;
                }

                await db.SaveChangesAsync(token);
            },
            ct: ct);
    }

    /// <summary>The name the relay row is shown by, in the linked sign-in methods of an account.</summary>
    public const string NocturneRelayName = "Nocturne Relay";

    private async Task<IReadOnlyDictionary<string, Guid>> SyncLockedAsync(
        NocturneDbContext db, IReadOnlyList<NewOidcProvider> configured, DateTime now, CancellationToken ct)
    {
        // The relay row is written only by SaveNocturneRelayAsync. It still holds its issuer, so it
        // stays a plan that the issuer checks below can be refused by.
        var all = await db.OidcProviders.ToListAsync(ct);
        var existing = all.Where(p => p.ProviderType != OidcProvider.NocturneRelayType).ToList();
        var kept = new HashSet<Guid>();
        var ids = new Dictionary<string, Guid>();

        var matched = new OidcProviderEntity?[configured.Count];
        for (var i = 0; i < configured.Count; i++)
        {
            var id = configured[i].Id ?? throw new ArgumentException("A configured provider names its id.", nameof(configured));
            matched[i] = existing.FirstOrDefault(p => p.Id == id);
            if (matched[i] is { } byId)
                kept.Add(byId.Id);
        }

        for (var i = 0; i < configured.Count; i++)
        {
            if (matched[i] is not null)
                continue;

            matched[i] = ByStoredIssuer(existing.Where(p => !kept.Contains(p.Id)), OidcIssuer.Stored(configured[i].IssuerUrl));
            if (matched[i] is { } byIssuer)
                kept.Add(byIssuer.Id);
        }

        var plans = configured
            .Select((config, i) => new IssuerPlan(matched[i]?.Id ?? config.Id!.Value, matched[i]?.IssuerUrl, OidcIssuer.Stored(config.IssuerUrl)))
            .ToList();
        CancelUnwritableIssuers([.. plans, .. all.Where(p => !kept.Contains(p.Id)).Select(p => new IssuerPlan(p.Id, p.IssuerUrl, p.IssuerUrl))]);

        var inserts = new List<OidcProviderEntity>();
        for (var i = 0; i < configured.Count; i++)
        {
            if (plans[i].Final is not { } finalIssuer)
                continue;

            var config = configured[i];
            var entity = matched[i];
            if (entity is null)
            {
                entity = new OidcProviderEntity { Id = plans[i].Id };
                inserts.Add(entity);
            }
            else
            {
                entity.UpdatedAt = now;
            }

            ids[OidcIssuer.Stored(config.IssuerUrl)] = entity.Id;
            entity.Name = config.Name;
            entity.ProviderType = config.ProviderType;
            entity.OAuth2SettingsJson = config.OAuth2SettingsJson;
            entity.AppleSettingsJson = config.AppleSettingsJson;
            SetIssuer(db, entity, finalIssuer);
            entity.ClientId = config.ClientId;
            entity.IsEnabled = config.IsEnabled;
            entity.DisplayOrder = config.DisplayOrder;
            entity.Scopes = [.. config.Scopes ?? []];
            entity.DefaultRoles = [.. config.DefaultRoles ?? []];
            entity.Icon = config.Icon;
            entity.ButtonColor = config.ButtonColor;
            entity.TrustEmailForAccountMatching = config.TrustEmailForAccountMatching;
        }

        foreach (var stale in existing.Where(p => !kept.Contains(p.Id) && p.IsEnabled))
        {
            stale.IsEnabled = false;
        }

        await db.SaveChangesAsync(ct);
        if (inserts.Count > 0)
        {
            db.OidcProviders.AddRange(inserts);
            await db.SaveChangesAsync(ct);
        }

        return ids;
    }

    /// <summary>The kept discovery document names the endpoints of the issuer it was read from, so it goes with that issuer.</summary>
    private static void SetIssuer(NocturneDbContext db, OidcProviderEntity entity, string issuerUrl)
    {
        if (entity.IssuerUrl == issuerUrl)
            return;
        entity.IssuerUrl = issuerUrl;
        entity.DiscoveryDocumentJson = null;
        entity.DiscoveryCachedAt = null;

        var entry = db.Entry(entity);
        if (entry.State is EntityState.Added or EntityState.Detached)
            return;
        // Written even when they were null as read: a document may have been kept since.
        entry.Property(p => p.DiscoveryDocumentJson).IsModified = true;
        entry.Property(p => p.DiscoveryCachedAt).IsModified = true;
    }

    /// <summary>
    /// The row among <paramref name="rows"/> whose issuer in stored form is <paramref name="issuer"/>,
    /// preferring one already stored in that form.
    /// </summary>
    private static OidcProviderEntity? ByStoredIssuer(IEnumerable<OidcProviderEntity> rows, string issuer)
    {
        var candidates = rows.Where(p => OidcIssuer.Stored(p.IssuerUrl) == issuer).ToList();
        return candidates.FirstOrDefault(p => p.IssuerUrl == issuer) ?? candidates.FirstOrDefault();
    }

    private sealed class IssuerPlan(Guid id, string? current, string? final)
    {
        public Guid Id { get; } = id;
        public string? Current { get; } = current;
        public string? Final { get; set; } = final;
        public bool Moves => Final is not null && Final != Current;
    }

    /// <summary>
    /// Cancels each planned issuer move or insert the unique issuer index refuses: one whose issuer
    /// another row will hold, or one in a cycle of moves no save order can write. A cancelled move
    /// keeps its current issuer and a cancelled insert holds none, which can block another plan, so
    /// it repeats until nothing changes. Each round decides every plan at once, so the result does
    /// not depend on the order of the configuration.
    /// </summary>
    private void CancelUnwritableIssuers(List<IssuerPlan> plans)
    {
        while (true)
        {
            var blocked = plans.Where(p => p.Moves)
                .Select(p => (Plan: p, HolderId: plans.FirstOrDefault(o => o.Id != p.Id && o.Final == p.Final)?.Id))
                .Where(b => b.HolderId is not null)
                .ToList();
            if (blocked.Count == 0)
                blocked = InCycles(plans);
            if (blocked.Count == 0)
                return;

            foreach (var (plan, holderId) in blocked)
            {
                if (plan.Current is null)
                {
                    _logger.LogError(
                        "The configured OIDC provider with issuer {Issuer} has no row, and row {HolderId} holds that issuer. "
                        + "It is not added and is not served. An operator must remove or change the issuer of that row.",
                        plan.Final, holderId);
                }
                else
                {
                    _logger.LogError(
                        "The configured OIDC provider with issuer {Issuer} is kept on row {KeptId}, but row {HolderId} holds that issuer. "
                        + "That row keeps its stored issuer {StoredIssuer} and is still served. An operator must remove or change the issuer of one of the rows.",
                        plan.Final, plan.Id, holderId, plan.Current);
                }

                plan.Final = plan.Current;
            }
        }

        static List<(IssuerPlan Plan, Guid? HolderId)> InCycles(List<IssuerPlan> plans)
        {
            var holders = plans.Where(p => p.Current is not null)
                .GroupBy(p => p.Current!)
                .ToDictionary(g => g.Key, g => g.First().Id);
            var pending = plans.Where(p => p.Moves).ToList();
            while (pending.Find(p => !holders.ContainsKey(p.Final!)) is { } next)
            {
                if (next.Current is not null)
                    holders.Remove(next.Current);
                holders[next.Final!] = next.Id;
                pending.Remove(next);
            }

            return [.. pending.Select(p => (p, (Guid?)holders[p.Final!]))];
        }
    }

    /// <inheritdoc/>
    public virtual async Task<DateTime?> LastModifiedAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.OidcProviders.AsNoTracking()
            .OrderByDescending(p => p.UpdatedAt)
            .Select(p => (DateTime?)p.UpdatedAt)
            .FirstOrDefaultAsync(ct);
    }

    private static OidcProviderRecord ToRecord(OidcProviderEntity p) => new(
        p.Id,
        p.Name,
        p.ProviderType,
        p.OAuth2SettingsJson,
        p.IssuerUrl,
        p.ClientId,
        p.ClientSecretEncrypted,
        p.DiscoveryDocumentJson,
        p.DiscoveryCachedAt,
        [.. p.Scopes],
        p.ClaimMappingsJson,
        [.. p.DefaultRoles],
        p.IsEnabled,
        p.DisplayOrder,
        p.Icon,
        p.ButtonColor,
        p.CreatedAt,
        p.UpdatedAt,
        p.AppleSettingsJson,
        p.TrustEmailForAccountMatching,
        p.ClientSecretUnreadable);
}
