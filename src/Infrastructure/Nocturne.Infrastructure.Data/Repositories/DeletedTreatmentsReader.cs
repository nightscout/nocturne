using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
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
            TreatmentRecordKind.Bolus => LatestAsync(db.Boluses, kind, limit,
                (e, r) => r with { Bolus = BolusMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.Carbs => LatestAsync(db.CarbIntakes, kind, limit,
                (e, r) => r with { Carbs = CarbIntakeMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.BgCheck => LatestAsync(db.BGChecks, kind, limit,
                (e, r) => r with { BgCheck = BGCheckMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.Note => LatestAsync(db.Notes, kind, limit,
                (e, r) => r with { Note = NoteMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.DeviceEvent => LatestAsync(db.DeviceEvents, kind, limit,
                (e, r) => r with { DeviceEvent = DeviceEventMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.BasalInjection => LatestAsync(db.BasalInjections, kind, limit,
                (e, r) => r with { BasalInjection = BasalInjectionMapper.ToDomainModel(e) }, ct),
            TreatmentRecordKind.TempBasal => LatestAsync(db.TempBasals, kind, limit,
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
            db.StateSpans.Where(s => s.Category == name).Where(IsNoCancel), kind, limit,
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
        IQueryable<TEntity> rows,
        TreatmentRecordKind kind,
        int limit,
        Func<TEntity, DeletedTreatment, DeletedTreatment> withRecord,
        CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable
    {
        var latest = await rows.UserTombstones().ExcludeDuplicatesWhereFlagged()
            .OrderByDescending(e => e.DeletedAt).ThenByDescending(e => EF.Property<Guid>(e, "Id"))
            .Take(limit)
            .Select(e => new { Row = e, Id = EF.Property<Guid>(e, "Id") })
            .ToListAsync(ct);
        return [.. latest.Select(e => withRecord(
            e.Row, new DeletedTreatment { Kind = kind, Id = e.Id, DeletedAt = e.Row.DeletedAt!.Value }))];
    }

    private static async Task<IReadOnlyList<DeletedTreatment>> AttributeAsync(
        NocturneDbContext db, List<DeletedTreatment> records, CancellationToken ct)
    {
        if (records.Count == 0)
            return records;

        var ids = records.Select(r => (Guid?)r.Id).ToArray();
        string[] types = [.. records.Select(r => EntityNameOf(r.Kind)).Distinct()];
        var deletes = (await db.MutationAuditLog.AsNoTracking()
                .Where(a => a.Action == "delete" && types.Contains(a.EntityType) && ids.Contains(a.EntityId))
                .Select(a => new { a.EntityType, a.EntityId, a.CreatedAt, a.ActorSubjectId, a.ActorName, a.AuthType, a.TokenId })
                .ToListAsync(ct))
            .ToLookup(a => (a.EntityType, a.EntityId!.Value));

        var tokens = deletes.SelectMany(d => d).Select(a => a.TokenId).OfType<Guid>().Distinct().ToArray();
        var apps = await db.OAuthGrants.AsNoTracking()
            .Where(g => tokens.Contains(g.Id))
            .Select(g => new { g.Id, Name = g.Label ?? g.Client!.DisplayName ?? g.Client.ClientName })
            .ToDictionaryAsync(g => g.Id, g => g.Name, ct);

        return
        [
            .. records.Select(record =>
            {
                var delete = deletes[(EntityNameOf(record.Kind), record.Id)]
                    .Where(a => (a.CreatedAt - record.DeletedAt).Duration() <= AuditMargin)
                    .MaxBy(a => a.CreatedAt);
                if (delete is null)
                    return record;
                return IsPerson(delete.AuthType, delete.ActorSubjectId)
                    ? record with { DeletedBy = TreatmentDeleter.Person, DeletedByName = delete.ActorName }
                    : record with
                    {
                        DeletedBy = TreatmentDeleter.App,
                        DeletedByName = delete.TokenId is { } token ? apps.GetValueOrDefault(token) : null,
                    };
            }),
        ];
    }

    private static bool IsPerson(string? authType, Guid? subject) =>
        subject is not null
        && Enum.TryParse<AuthType>(authType, out var type)
        && (SessionCredentials.IsSession(type) || type == AuthType.PlatformAccess);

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
