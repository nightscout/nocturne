using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Converters;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Writes alert rules and channels on its own context per call, saving each, or on the caller's
/// <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
public class AlertRuleRepository : IAlertRuleRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly TimeProvider _time;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public AlertRuleRepository(INocturneDbContextFactory contexts, TimeProvider time)
    {
        _contexts = contexts;
        _time = time;
    }

    /// <summary>
    /// A repository whose calls run on <paramref name="unit"/>, which the caller owns. A write is
    /// staged on the unit and not saved: the owner saves it, through <c>AlertRuleRearm</c> when the
    /// change invalidates a re-arm hold, so the save and the hold's clear land in one transaction.
    /// A read tracks its rows, so a write on the same unit edits the rows it read in place: no row
    /// is loaded twice, and only the columns the write changed are saved. A write to a rule another
    /// writer deleted since the read finds it gone, as on a repository that opens its own context:
    /// it returns <c>false</c> or null, changes nothing, and the unit forgets the rule. A rule
    /// deleted after the write, before the owner's save, fails that save with a
    /// <see cref="DbUpdateConcurrencyException"/>.
    /// </summary>
    public AlertRuleRepository(DbUnitOfWork unit, TimeProvider time)
    {
        _unit = unit;
        _time = time;
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private async ValueTask<NocturneDbContext> OpenForTenantAsync(Guid tenantId, CancellationToken ct) =>
        await (_contexts ?? throw new InvalidOperationException(
                "A repository over a unit of work runs on the unit's tenant and cannot pin another."))
            .CreateForTenantAsync(tenantId, ct);

    private Task SaveAsync(NocturneDbContext db, CancellationToken ct) =>
        _unit is null ? db.SaveChangesAsync(ct) : Task.CompletedTask;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private const int RelationLockClass = 0x4E41_5252;

    /// <summary>
    /// Holds the tenant's lock on the relations between its rules (<c>alert_state</c> references and
    /// <c>supersedes</c>) to the unit's commit. A writer takes it before it reads the relations it checks
    /// a write against, so two saves cannot each pass a check the other's write breaks, such as each
    /// adding one half of a cycle.
    /// </summary>
    /// <exception cref="InvalidOperationException">The repository has no unit, or no transaction is open on it.</exception>
    public Task LockRelationsAsync(CancellationToken ct)
    {
        var unit = _unit ?? throw new InvalidOperationException("The relation lock is held by a unit's transaction.");
        return unit.Context.LockForTransactionAsync(RelationLockClass, unit.Context.TenantId, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateAsync(NewAlertRule rule, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = NewEntity(db.TenantId, rule, Now);
        await LinkPresetAsync(db, entity, ct);
        db.AlertRules.Add(entity);
        await SaveAsync(db, ct);
        return entity.Id;
    }

    /// <summary>
    /// Links <paramref name="created"/> with the tenant's rules of the presets its preset supersedes
    /// or is superseded by (<see cref="AlertPreset.Supersedes"/>), whichever was created first. A link
    /// that would close a cycle with a relation the caller gave is left out.
    /// </summary>
    private static async Task LinkPresetAsync(NocturneDbContext db, AlertRuleEntity created, CancellationToken ct)
    {
        if (created.Preset is not { } preset)
            return;

        var stored = await db.AlertRules.Where(r => r.Id != created.Id).ToListAsync(ct);
        var staged = db.ChangeTracker.Entries<AlertRuleEntity>()
            .Where(e => e.State == EntityState.Added && e.Entity.Id != created.Id)
            .Select(e => e.Entity);
        var others = stored.Concat(staged).ToList();
        var relation = others.Append(created).ToDictionary(r => r.Id, r => r.Supersedes ?? []);
        void Link(AlertRuleEntity higher, AlertRuleEntity lower)
        {
            if (relation[higher.Id].Contains(lower.Id)
                || RuleGraph.Reaches([lower.Id], higher.Id, id => relation.GetValueOrDefault(id) ?? []))
                return;
            List<Guid> linked = [.. relation[higher.Id], lower.Id];
            higher.Supersedes = linked;
            relation[higher.Id] = linked;
        }

        foreach (var other in others.Where(r => r.Preset is not null))
        {
            if (AlertPresets.Supersedes(preset, other.Preset!))
                Link(created, other);
            if (AlertPresets.Supersedes(other.Preset!, preset))
                Link(other, created);
        }
    }

    /// <inheritdoc/>
    public virtual async Task<bool> UpdateAsync(Guid ruleId, AlertRuleWrite rule, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: false, ct);
        if (entity is null)
            return false;

        var wasEnabled = entity.IsEnabled;
        Apply(entity, rule);
        StampEnabled(entity, wasEnabled, Now);
        entity.UpdatedAt = Now;
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetManagedFieldsAsync(Guid ruleId, AlertRuleManagedFields fields, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: false, ct);
        if (entity is null)
            return false;

        if (fields.Name is { } name)
            entity.Name = name;
        if (fields.Description is { } description)
            entity.Description = description.Text;
        if (fields.ConditionType is { } conditionType)
            entity.ConditionType = conditionType;
        if (fields.ConditionParams is { } conditionParams)
            entity.ConditionParams = conditionParams;
        if (fields.ScopeClass is { } scopeClass)
            entity.ScopeClass = scopeClass;
        if (fields.Severity is { } severity)
            entity.Severity = severity;
        if (fields.AllowThroughDnd is { } allowThroughDnd)
            entity.AllowThroughDnd = allowThroughDnd;
        if (fields.AutoResolveParams is { } autoResolveParams)
            entity.AutoResolveParams = autoResolveParams;
        if (fields.IsEnabled is { } isEnabled)
        {
            var wasEnabled = entity.IsEnabled;
            entity.IsEnabled = isEnabled;
            StampEnabled(entity, wasEnabled, Now);
        }

        entity.UpdatedAt = Now;
        await StoreUnrecognizedAsync(
            db, ruleId, fields, AlertRuleUnreadableValues.ConditionType, r => r.ConditionType,
            AlertRuleMapper.Readable(EnumMemberValueConverter<AlertConditionType>.Unreadable), ct);
        await StoreUnrecognizedAsync(
            db, ruleId, fields, AlertRuleUnreadableValues.Severity, r => r.Severity,
            AlertRuleMapper.Readable(EnumMemberValueConverter<AlertRuleSeverity>.Unreadable), ct);
        await SaveAsync(db, ct);
        return true;
    }

    /// <summary>
    /// Stores <paramref name="column"/>'s review reason, and its stand-in when
    /// <see cref="AlertRuleManagedFields.StandInFor"/> names it, in one statement that matches the
    /// row only while the column still holds a value no member has. A tracked write could only
    /// compare with the caller's read, so it would store either over a member the owner saved since.
    /// The condition type's statement runs first, so its reason wins, as
    /// <see cref="AlertRuleRecord.StandInReviewReason"/> orders them.
    /// </summary>
    private static async Task StoreUnrecognizedAsync<TEnum>(
        NocturneDbContext db,
        Guid ruleId,
        AlertRuleManagedFields fields,
        AlertRuleUnreadableValues flag,
        Expression<Func<AlertRuleEntity, TEnum>> column,
        TEnum standIn,
        CancellationToken ct)
        where TEnum : struct, Enum
    {
        var storesStandIn = fields.StandInFor.HasFlag(flag);
        if (!storesStandIn && !fields.ReasonFor.HasFlag(flag))
            return;

        var reason = AlertRuleRecord.StandInReviewReason(flag);
        await db.AlertRules
            .Where(r => r.Id == ruleId)
            .Where(AlertRuleMapper.NamesNoMember(column))
            .ExecuteUpdateAsync(
                s =>
                {
                    s.SetProperty(r => r.ReviewReason, r => r.ReviewReason ?? reason);
                    if (storesStandIn)
                        s.SetProperty(column, standIn);
                },
                ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The replaced rows are deleted. The foreign key from deliveries to channels is SetNull, not
    /// Cascade, so the deliveries a replaced channel made stay as the audit trail of what was sent.
    /// </remarks>
    public virtual async Task<bool> ReplaceChannelsAsync(
        Guid ruleId,
        IReadOnlyList<AlertRuleChannelWrite> channels,
        Func<AlertRuleChannelSnapshot, bool>? kept,
        CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: true, ct);
        if (entity is null)
            return false;

        var keptRows = entity.Channels
            .Where(c => kept is not null && kept(AlertRuleMapper.ToSnapshot(c)))
            .OrderBy(c => c.SortOrder)
            .ToList();
        var retained = Retained.Of(
            entity.Channels,
            channels.Select(Retained.KeyOf).Concat(keptRows.Select(c => (c.ChannelType, c.Destination))));
        foreach (var replaced in entity.Channels.Except(keptRows).ToList())
        {
            entity.Channels.Remove(replaced);
            db.AlertRuleChannels.Remove(replaced);
        }

        var sortOrder = 0;
        var now = Now;
        foreach (var channel in channels)
            entity.Channels.Add(NewChannel(entity, channel, sortOrder++, retained, now));
        foreach (var keptRow in keptRows)
            keptRow.SortOrder = sortOrder++;

        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AddChannelAsync(Guid ruleId, AlertRuleChannelWrite channel, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: true, ct);
        if (entity is null)
            return false;

        var retained = Retained.Of(
            entity.Channels,
            entity.Channels.Select(c => (c.ChannelType, c.Destination)).Append(Retained.KeyOf(channel)));
        entity.Channels.Add(NewChannel(entity, channel, entity.Channels.Count, retained, Now));
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RemoveChannelAsync(Guid ruleId, Guid channelId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: true, ct);
        var channel = entity?.Channels.FirstOrDefault(c => c.Id == channelId);
        if (entity is null || channel is null)
            return false;

        entity.Channels.Remove(channel);
        db.AlertRuleChannels.Remove(channel);
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RestampChannelAsync(
        Guid ruleId, Guid channelId, Guid addedBySubjectId, DateTime? stopsAt, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: true, ct);
        var channel = entity?.Channels.FirstOrDefault(c => c.Id == channelId);
        if (channel is null)
            return false;

        channel.AddedBySubjectId = addedBySubjectId;
        channel.StopsAt = stopsAt;
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool?> ToggleEnabledAsync(Guid ruleId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: false, ct);
        if (entity is null)
            return null;

        var wasEnabled = entity.IsEnabled;
        entity.IsEnabled = !wasEnabled;
        StampEnabled(entity, wasEnabled, Now);
        entity.UpdatedAt = Now;
        await SaveAsync(db, ct);
        return wasEnabled;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> DeleteAsync(Guid ruleId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var entity = await LoadAsync(db, ruleId, withChannels: false, ct);
        if (entity is null)
            return false;

        db.AlertRules.Remove(entity);
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<Guid, AlertRuleRecord>> GetManagedRulesAsync(
        string managedBy, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        var rules = await RulesWithChannels(lease.Context)
            .Where(r => r.ManagedBy == managedBy)
            .ToListAsync(ct);
        return rules.ToDictionary(r => r.Id, AlertRuleMapper.ToRecord);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<StarterAlertKind, AlertRuleRecord>> GetStarterRulesAsync(
        CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        var rules = await RulesWithChannels(lease.Context)
            .Where(r => r.StarterKind != null)
            .ToListAsync(ct);
        return rules
            .GroupBy(r => r.StarterKind!.Value)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => AlertRuleMapper.ToRecord(g.OrderBy(r => r.CreatedAt).First()));
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>> GetChannelsAsync(
        IReadOnlyCollection<Guid> ruleIds, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        var ids = ruleIds.ToList();
        var channels = await lease.Context.AlertRuleChannels
            .AsNoTracking()
            .Where(c => ids.Contains(c.AlertRuleId))
            .OrderBy(c => c.SortOrder)
            .ToListAsync(ct);
        return channels
            .GroupBy(c => c.AlertRuleId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<AlertRuleChannelSnapshot>)g.Select(AlertRuleMapper.ToSnapshot).ToList());
    }

    /// <inheritdoc/>
    public virtual async Task<bool> ChannelExistsAsync(Guid channelId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        return await lease.Context.AlertRuleChannels.AnyAsync(c => c.Id == channelId, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AlertChannelSecret>> GetChannelSecretsAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        return await lease.Context.AlertRuleChannels
            .AsNoTracking()
            .Where(c => c.Secret != null)
            .OrderBy(c => c.AlertRule!.Name).ThenBy(c => c.SortOrder)
            .Select(c => new AlertChannelSecret(c.AlertRuleId, c.AlertRule!.Name, c.Destination, c.DestinationLabel, c.Secret!))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<string>> GetInAppDestinationsAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);

        var destinations = await lease.Context.AlertRuleChannels
            .AsNoTracking()
            .Where(c => c.ChannelType == ChannelType.InApp)
            .Select(c => c.Destination)
            .Distinct()
            .ToListAsync(ct);
        return destinations.ToHashSet();
    }

    /// <inheritdoc/>
    public virtual async Task<int> SetScopeClassAsync(
        Guid tenantId, RuleScopeClass scopeClass, IReadOnlyCollection<ClassifiedRule> rules, CancellationToken ct)
    {
        await using var db = await OpenForTenantAsync(tenantId, ct);

        var written = 0;
        foreach (var rule in rules)
        {
            written += await db.AlertRules
                .Where(r => r.Id == rule.Id
                    && r.ConditionType == rule.ConditionType
                    && r.ConditionParams == rule.ConditionParams)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScopeClass, scopeClass), ct);
        }

        return written;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetRenotifyIfNoneAsync(Guid ruleId, AlertRenotify renotify, CancellationToken ct)
    {
        if (_unit is not null)
            throw new InvalidOperationException("A unit stages the save, so the row lock would end before the write.");

        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var locked = await db.AlertRules
                    .FromSql($"SELECT * FROM alert_rules WHERE id = {ruleId} FOR UPDATE")
                    .ToListAsync(token);
                if (locked.SingleOrDefault() is not { Renotify: null } entity)
                    return false;

                entity.Renotify = AlertRenotify.ToStored(renotify);
                entity.UpdatedAt = Now;
                await SaveAsync(db, token);
                return true;
            },
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<SeededAlertRules> CreateMissingByNameAsync(
        IReadOnlyList<NewAlertRule> rules, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var idsByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        foreach (var rule in rules)
        {
            var name = rule.Rule.Name;
            var existing = await db.AlertRules.FirstOrDefaultAsync(r => r.Name == name, ct);
            if (existing is null)
            {
                existing = NewEntity(db.TenantId, rule, Now);
                db.AlertRules.Add(existing);
                created++;
            }

            idsByName[name] = existing.Id;
        }

        await SaveAsync(db, ct);
        return new SeededAlertRules(idsByName, created);
    }

    private IQueryable<AlertRuleEntity> RulesWithChannels(NocturneDbContext db) =>
        _unit is null
            ? db.AlertRules.AsNoTracking().Include(r => r.Channels)
            : db.AlertRules.Include(r => r.Channels);

    /// <summary>
    /// The rule as tracked, from the context first so a rule this unit has staged is found, with its
    /// channels loaded when asked for. A rule the context tracked from a read is looked up again in
    /// the database, so one deleted since is not found, and the context forgets it and its channels.
    /// </summary>
    private static async Task<AlertRuleEntity?> LoadAsync(
        NocturneDbContext db, Guid ruleId, bool withChannels, CancellationToken ct)
    {
        var tracked = db.AlertRules.Local.FirstOrDefault(r => r.Id == ruleId);
        if (tracked is not null
            && db.Entry(tracked).State != EntityState.Added
            && !await db.AlertRules.AsNoTracking().AnyAsync(r => r.Id == ruleId, ct))
        {
            Forget(db, tracked);
            return null;
        }

        var rule = tracked ?? await db.AlertRules.FirstOrDefaultAsync(r => r.Id == ruleId, ct);
        if (rule is null || !withChannels)
            return rule;

        var channels = db.Entry(rule).Collection(r => r.Channels);
        if (!channels.IsLoaded && db.Entry(rule).State != EntityState.Added)
            await channels.LoadAsync(ct);
        return rule;
    }

    private static void Forget(NocturneDbContext db, AlertRuleEntity rule)
    {
        foreach (var channel in db.ChangeTracker.Entries<AlertRuleChannelEntity>().Where(e => e.Entity.AlertRuleId == rule.Id).ToList())
            channel.State = EntityState.Detached;
        db.Entry(rule).State = EntityState.Detached;
    }

    private static AlertRuleEntity NewEntity(Guid tenantId, NewAlertRule rule, DateTime now)
    {
        var entity = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ManagedBy = rule.ManagedBy,
            StarterKind = rule.StarterKind,
            Preset = rule.Preset,
            CreatedAt = now,
            UpdatedAt = now,
        };
        Apply(entity, rule.Rule);
        StampEnabled(entity, wasEnabled: false, now);

        var sortOrder = 0;
        foreach (var channel in rule.Channels)
            entity.Channels.Add(NewChannel(entity, channel, sortOrder++, Retained.None, now));
        return entity;
    }

    /// <summary>
    /// Every write of <see cref="AlertRuleEntity.IsEnabled"/> passes here. A rule turned on is
    /// stamped with the instant; a rule left on, or turned off, keeps the stamp it has.
    /// </summary>
    private static void StampEnabled(AlertRuleEntity entity, bool wasEnabled, DateTime now)
    {
        if (entity.IsEnabled && !wasEnabled)
            entity.EnabledAt = now;
    }

    private static void Apply(AlertRuleEntity entity, AlertRuleWrite rule)
    {
        entity.Name = rule.Name;
        entity.Description = rule.Description;
        entity.ConditionType = rule.ConditionType;
        entity.ConditionParams = rule.ConditionParams;
        entity.ScopeClass = rule.ScopeClass;
        entity.Severity = rule.Severity;
        entity.IsEnabled = rule.IsEnabled;
        entity.SortOrder = rule.SortOrder;
        entity.AllowThroughDnd = rule.AllowThroughDnd;
        entity.AutoResolveEnabled = rule.AutoResolveEnabled;
        entity.AutoResolveParams = rule.AutoResolveParams;
        entity.ClientConfiguration = rule.ClientConfiguration;
        entity.ReviewReason = rule.ReviewReasonToStore;
        entity.OnUnknown = rule.OnUnknown;
        entity.GlucoseFreshnessMinutes = rule.GlucoseFreshnessMinutes;
        if (rule.Supersedes is { } supersedes)
            entity.Supersedes = [.. supersedes.Distinct()];
        entity.Renotify = AlertRenotify.ToStored(rule.Renotify);
    }

    private static AlertRuleChannelEntity NewChannel(
        AlertRuleEntity rule,
        AlertRuleChannelWrite channel,
        int sortOrder,
        Retained retained,
        DateTime now)
    {
        var key = (channel.ChannelType, channel.Destination);
        var stamps = retained.Stamps.GetValueOrDefault(key);
        return new AlertRuleChannelEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = rule.TenantId,
            AlertRuleId = rule.Id,
            ChannelType = channel.ChannelType,
            Destination = channel.Destination,
            DestinationLabel = channel.DestinationLabel,
            Metadata = channel.Metadata,
            Secret = channel.KeepsStoredSecret ? retained.Secrets.GetValueOrDefault(key) : channel.Secret,
            AddedBySubjectId = stamps is null ? channel.AddedBySubjectId : stamps.AddedBySubjectId,
            StopsAt = stamps is null ? channel.StopsAt : stamps.StopsAt,
            RecipientSubjectId = stamps is not null && ChannelDestinations.IsTypedIn(channel.ChannelType, stamps.RecipientSubjectId)
                ? null
                : channel.RecipientSubjectId ?? stamps?.RecipientSubjectId,
            SortOrder = sortOrder,
            FromLevel = channel.FromLevel,
            CreatedAt = now,
        };
    }

    /// <summary>
    /// What a replacement channel carries over from the stored channel of its type and destination:
    /// a replacement mints new ids, so that pair is all a caller can still name after a read.
    /// </summary>
    private sealed record Retained(
        IReadOnlyDictionary<(ChannelType, string), string> Secrets,
        IReadOnlyDictionary<(ChannelType, string), StoredStamps> Stamps)
    {
        public static readonly Retained None = new(
            new Dictionary<(ChannelType, string), string>(),
            new Dictionary<(ChannelType, string), StoredStamps>());

        /// <param name="stored">The rule's channels as stored.</param>
        /// <param name="incoming">The type and destination of every channel the rule holds after the write.</param>
        public static Retained Of(
            IEnumerable<AlertRuleChannelEntity> stored, IEnumerable<(ChannelType, string)> incoming) =>
            new(RetainedSecrets(stored), RetainedStamps(stored, incoming));

        public static (ChannelType, string) KeyOf(AlertRuleChannelWrite channel) =>
            (channel.ChannelType, channel.Destination);
    }

    private sealed record StoredStamps(Guid? AddedBySubjectId, DateTime? StopsAt, Guid? RecipientSubjectId);

    /// <summary>
    /// The stamps of every stored channel, so a channel sent back unchanged is not stamped again by
    /// whoever saves the rule next. As for <see cref="RetainedSecrets"/>, a pair is matched only when
    /// one stored channel and one channel after the write hold it: with duplicates the key cannot
    /// tell which copy is which, so each copy takes the stamps its writer gives it.
    /// </summary>
    private static IReadOnlyDictionary<(ChannelType, string), StoredStamps> RetainedStamps(
        IEnumerable<AlertRuleChannelEntity> stored, IEnumerable<(ChannelType, string)> incoming)
    {
        var single = incoming.GroupBy(k => k).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        return stored
            .GroupBy(c => (c.ChannelType, c.Destination))
            .Where(g => g.Count() == 1 && single.Contains(g.Key))
            .ToDictionary(
                g => g.Key,
                g => g.Select(c => new StoredStamps(c.AddedBySubjectId, c.StopsAt, c.RecipientSubjectId)).Single());
    }

    /// <summary>
    /// The stored ciphertext of every channel that carries a signing secret. The secret is never
    /// echoed back, so a channel arriving without one is matched to its predecessor (<see cref="Retained"/>).
    /// </summary>
    /// <remarks>
    /// A pair held by more than one stored secret retains none of them: the key cannot tell which
    /// of the duplicates an incoming channel descends from, and a guess would sign one receiver's
    /// alerts with another's secret. Ciphertext is compared rather than plaintext, so two channels
    /// sharing a destination are ambiguous even when the secret behind them is the same; they are
    /// re-entered rather than silently mismatched.
    /// </remarks>
    private static IReadOnlyDictionary<(ChannelType, string), string> RetainedSecrets(
        IEnumerable<AlertRuleChannelEntity> channels) => channels
            .Where(c => c.Secret is not null)
            .GroupBy(c => (c.ChannelType, c.Destination))
            .Select(g => (g.Key, Secrets: g.Select(c => c.Secret!).Distinct(StringComparer.Ordinal).ToArray()))
            .Where(g => g.Secrets.Length == 1)
            .ToDictionary(g => g.Key, g => g.Secrets[0]);
}
