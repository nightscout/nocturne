using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="IDeletedTreatmentsReader"/>
public class DeletedTreatmentsReader(INocturneDbContextFactory contexts) : IDeletedTreatmentsReader
{
    /// <summary>How far the audit row of a delete can be from the time the record holds.</summary>
    private static readonly TimeSpan AuditMargin = TimeSpan.FromMinutes(1);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DeletedTreatment>> GetLatestAsync(
        IReadOnlyCollection<TreatmentRecordKind> kinds, int limit, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var found = new List<DeletedTreatment>();
        foreach (var kind in kinds.Distinct().Order())
            found.AddRange(await LatestAsync(db, kind, limit, ct));

        // A stable sort, so records of one delete keep the order the tables gave.
        var latest = found.OrderByDescending(r => r.DeletedAt).Take(limit).ToList();
        return await AttributeAsync(db, latest, ct);
    }

    private static Task<List<DeletedTreatment>> LatestAsync(
        NocturneDbContext db, TreatmentRecordKind kind, int limit, CancellationToken ct) => kind switch
        {
            TreatmentRecordKind.Bolus => LatestAsync(db, db.Boluses, kind, limit,
                (e, r) => r with { Bolus = BolusMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.Carbs => LatestAsync(db, db.CarbIntakes, kind, limit,
                (e, r) => r with { Carbs = CarbIntakeMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.BgCheck => LatestAsync(db, db.BGChecks, kind, limit,
                (e, r) => r with { BgCheck = BGCheckMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.Note => LatestAsync(db, db.Notes, kind, limit,
                (e, r) => r with { Note = NoteMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.DeviceEvent => LatestAsync(db, db.DeviceEvents, kind, limit,
                (e, r) => r with { DeviceEvent = DeviceEventMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.BasalInjection => LatestAsync(db, db.BasalInjections, kind, limit,
                (e, r) => r with { BasalInjection = BasalInjectionMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.TempBasal => LatestAsync(db, db.TempBasals, kind, limit,
                (e, r) => r with { TempBasal = TempBasalMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.Override => LatestSpansAsync(db, kind, StateSpanCategory.Override, limit, ct),
            TreatmentRecordKind.TemporaryTarget => LatestSpansAsync(db, kind, StateSpanCategory.TemporaryTarget, limit, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    private static Task<List<DeletedTreatment>> LatestSpansAsync(
        NocturneDbContext db, TreatmentRecordKind kind, StateSpanCategory category, int limit, CancellationToken ct)
    {
        var name = category.ToString();
        return LatestAsync(
            db, db.StateSpans.Where(s => s.Category == name).Where(IsNoCancel), kind, limit,
            (e, r) => r with { Span = StateSpanMapper.ToDomainModel(e) }, ct);
    }

    /// <summary>A cancel ends a temporary target, and no list shows it as one.</summary>
    private static readonly Expression<Func<StateSpanEntity, bool>> IsNoCancel = NotCancelled();

    private static Expression<Func<StateSpanEntity, bool>> NotCancelled()
    {
        var span = Expression.Parameter(typeof(StateSpanEntity));
        return Expression.Lambda<Func<StateSpanEntity, bool>>(
            Expression.Not(Expression.Invoke(
                TemporaryTargetStates.IsCancelledExpression,
                Expression.Property(span, nameof(StateSpanEntity.State)))),
            span);
    }

    private static async Task<List<DeletedTreatment>> LatestAsync<TEntity>(
        NocturneDbContext db,
        IQueryable<TEntity> rows,
        TreatmentRecordKind kind,
        int limit,
        Func<TEntity, DeletedTreatment, DeletedTreatment> withRecord,
        CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var latest = await WithoutCopies(db, rows.UserTombstones())
            .OrderByDescending(e => e.DeletedAt).ThenByDescending(e => EF.Property<Guid>(e, "Id"))
            .Take(limit)
            .Select(e => new { Row = e, Id = EF.Property<Guid>(e, "Id") })
            .ToListAsync(ct);
        return [.. latest.Select(e => withRecord(
            e.Row, new DeletedTreatment { Kind = kind, Id = e.Id, DeletedAt = e.Row.DeletedAt!.Value }))];
    }

    /// <summary>
    /// Leaves out the copies that one delete took with another row of their group, which come back with that row.
    /// A flagged row alone does not say that: when a delete leaves a live copy, that copy becomes the primary and
    /// the deleted row is flagged.
    /// </summary>
    private static IQueryable<TEntity> WithoutCopies<TEntity>(NocturneDbContext db, IQueryable<TEntity> tombstones)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is not { } type)
            return tombstones;

        var key = RecordTypeKeys.Key(type);
        var links = db.LinkedRecords.Where(l => l.RecordType == key);
        return tombstones.Where(e => !EF.Property<bool>(e, nameof(IDuplicateFlagged.IsDuplicate))
            || !links.Any(own => own.RecordId == EF.Property<Guid>(e, "Id")
                && links.Any(link => link.CanonicalId == own.CanonicalId
                    && tombstones.Any(mate => EF.Property<Guid>(mate, "Id") == link.RecordId
                        && mate.DeletedAt == e.DeletedAt
                        && (!EF.Property<bool>(mate, nameof(IDuplicateFlagged.IsDuplicate))
                            || EF.Property<Guid>(mate, "Id").CompareTo(EF.Property<Guid>(e, "Id")) < 0)))));
    }

    private sealed record AuditedDelete(
        string EntityType, Guid? EntityId, DateTime CreatedAt, Guid? SubjectId, string? Name, string? AuthType, Guid? TokenId)
    {
        public Guid? GrantId => AuditContextExtensions.GrantIdOf(AuthType, TokenId);

        public bool IsNear(DeletedTreatment record) => (CreatedAt - record.DeletedAt).Duration() <= AuditMargin;
    }

    /// <summary>
    /// Adds who deleted each record. A bulk delete writes one audit row that names no record, so it speaks for a
    /// record only when nobody else deleted that kind in bulk at the time.
    /// </summary>
    private static async Task<IReadOnlyList<DeletedTreatment>> AttributeAsync(
        NocturneDbContext db, List<DeletedTreatment> records, CancellationToken ct)
    {
        if (records.Count == 0)
            return records;

        string[] types = [.. records.Select(r => EntityNameOf(r.Kind)).Distinct()];
        var ids = records.Select(r => (Guid?)r.Id).ToArray();
        var rows = db.MutationAuditLog.AsNoTracking().Where(a => types.Contains(a.EntityType));
        var named = (await Read(rows.Where(a => a.Action == "delete" && ids.Contains(a.EntityId))))
            .ToLookup(a => (a.EntityType, a.EntityId!.Value));

        DeletedTreatment[] unnamed =
            [.. records.Where(r => !named[(EntityNameOf(r.Kind), r.Id)].Any(a => a.IsNear(r)))];
        ILookup<string, AuditedDelete> bulk = Array.Empty<AuditedDelete>().ToLookup(a => a.EntityType);
        if (unnamed.Length > 0)
        {
            var from = unnamed.Min(r => r.DeletedAt) - AuditMargin;
            var to = unnamed.Max(r => r.DeletedAt) + AuditMargin;
            bulk = (await Read(rows.Where(a => a.Action == "bulk_delete" && a.EntityId == null
                    && a.CreatedAt >= from && a.CreatedAt <= to
                    && a.AuthType != SystemAuditContext.SystemAuthType)))
                .ToLookup(a => a.EntityType);
        }

        var grants = named.SelectMany(d => d).Concat(bulk.SelectMany(d => d))
            .Select(a => a.GrantId).OfType<Guid>().Distinct().ToArray();
        var apps = await db.OAuthGrants.AsNoTracking()
            .Where(g => grants.Contains(g.Id))
            .Select(g => new { g.Id, Name = g.Label ?? g.Client!.DisplayName ?? g.Client.ClientName })
            .ToDictionaryAsync(g => g.Id, g => g.Name, ct);

        return [.. records.Select(record => DeleteOf(record) is { } delete ? WithDeleter(record, delete) : record)];

        async Task<List<AuditedDelete>> Read(IQueryable<MutationAuditLogEntity> audited) => await audited
            .Select(a => new AuditedDelete(
                a.EntityType, a.EntityId, a.CreatedAt, a.ActorSubjectId, a.ActorName, a.AuthType, a.TokenId))
            .ToListAsync(ct);

        AuditedDelete? DeleteOf(DeletedTreatment record)
        {
            var type = EntityNameOf(record.Kind);
            if (named[(type, record.Id)].Where(a => a.IsNear(record)).MaxBy(a => a.CreatedAt) is { } own)
                return own;
            var actors = bulk[type].Where(a => a.IsNear(record)).DistinctBy(a => (a.SubjectId, a.AuthType, a.GrantId)).ToList();
            return actors is [var only] ? only : null;
        }

        DeletedTreatment WithDeleter(DeletedTreatment record, AuditedDelete delete) =>
            AuditContextExtensions.WasPerson(delete.AuthType, delete.SubjectId, delete.GrantId)
                ? record with
                {
                    DeletedBy = TreatmentDeleter.Person,
                    DeletedByName = Guid.TryParse(delete.Name, out _) ? null : delete.Name,
                    DeletedBySubjectId = delete.SubjectId,
                }
                : record with
                {
                    DeletedBy = TreatmentDeleter.App,
                    DeletedByName = delete.GrantId is { } grant ? apps.GetValueOrDefault(grant) : null,
                };
    }

    private static string EntityNameOf(TreatmentRecordKind kind) => MutationAuditInterceptor.EntityName(kind switch
    {
        TreatmentRecordKind.Bolus => typeof(BolusEntity),
        TreatmentRecordKind.Carbs => typeof(CarbIntakeEntity),
        TreatmentRecordKind.BgCheck => typeof(BGCheckEntity),
        TreatmentRecordKind.Note => typeof(NoteEntity),
        TreatmentRecordKind.DeviceEvent => typeof(DeviceEventEntity),
        TreatmentRecordKind.BasalInjection => typeof(BasalInjectionEntity),
        TreatmentRecordKind.TempBasal => typeof(TempBasalEntity),
        _ => typeof(StateSpanEntity),
    });
}
