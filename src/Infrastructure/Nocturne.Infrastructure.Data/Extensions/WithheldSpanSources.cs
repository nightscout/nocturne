using System.Linq.Expressions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Withholds from a history-clamped reader who wrote a span that the clamp shows only because a clamped write reopened
/// it (<see cref="StateSpanEntity.ReopenedIntoWindow"/>). A write that moves or deletes a span the writer can read
/// releases the spans that one ended, which can be hidden ones, and the timeline stays right only if it goes through.
/// So does one that opens a span from a hidden record (<see cref="OpenedFromHidden"/>).
/// </summary>
/// <remarks>
/// The source, the one a connector displaced into the metadata (<see cref="StateSpanMetadataExtensions.OriginSourceKey"/>)
/// and the credential that wrote the row are withheld. <c>enteredBy</c> and the other names an uploader typed into the
/// metadata are part of the span and are served, as its state and times are.
/// </remarks>
public static class WithheldSpanSources
{
    /// <summary>
    /// Whether <paramref name="span"/>, as stored before a release or a settle ends it at <paramref name="end"/>, is in the
    /// window only because of a clamped write: this one, or an earlier one that marked it, if it has not left the window since.
    /// </summary>
    internal static bool ReopenedIntoWindow(NocturneDbContext db, StateSpanEntity span, DateTime? end) =>
        ReopenedIntoWindow(db, span.EndTimestamp, span.ReopenedIntoWindow, end);

    /// <inheritdoc cref="ReopenedIntoWindow(NocturneDbContext, StateSpanEntity, DateTime?)"/>
    internal static bool ReopenedIntoWindow(NocturneDbContext db, DateTime? storedEnd, bool marked, DateTime? end)
    {
        var now = db.Clock.GetUtcNow().UtcDateTime;
        return HistoryClamp.Shows(end, now)
            && (HistoryClamp.Shows(storedEnd, now) ? marked : OfClampedWriter(db));
    }

    internal static bool OfClampedWriter(NocturneDbContext db) => db.HistoryClamped || ClampedWriteScope.IsOpen;

    /// <summary>
    /// Whether a clamped write opens <paramref name="span"/> from a stored record the clamp hides, as a late resume does
    /// that cuts the suspension over a hidden suspend. The span has the source of that record.
    /// </summary>
    internal static bool OpenedFromHidden(NocturneDbContext db, StateSpan span) =>
        OfClampedWriter(db) && span.OpenedFromRecordAt is { } at && !HistoryClamp.Shows(at, db.Clock.GetUtcNow().UtcDateTime);

    /// <summary><paramref name="span"/>, mapped from <paramref name="row"/>, as the caller of <paramref name="db"/> is answered it.</summary>
    internal static StateSpan AsAnswered(this NocturneDbContext db, StateSpanEntity row, StateSpan span)
    {
        if (!db.HistoryClamped || !row.ReopenedIntoWindow)
            return span;
        span.Source = null;
        span.Metadata?.Remove(StateSpanMetadataExtensions.OriginSourceKey);
        return span;
    }

    /// <summary>
    /// Puts the displaced source <paramref name="row"/> holds back onto <paramref name="edit"/>, which hands back the
    /// metadata its editor read without it.
    /// </summary>
    internal static void KeepDisplacedSource(NocturneDbContext db, StateSpanEntity row, StateSpan edit)
    {
        if (db.HistoryClamped && row.ReopenedIntoWindow
            && StateSpanMapper.ToDomainModel(row).Metadata?.GetValueOrDefault(StateSpanMetadataExtensions.OriginSourceKey) is { } displaced)
            (edit.Metadata ??= [])[StateSpanMetadataExtensions.OriginSourceKey] = displaced;
    }

    /// <summary>The ones of <paramref name="spans"/> whose source the reader of <paramref name="db"/> may know.</summary>
    internal static IQueryable<StateSpanEntity> WhoseSourceIsShownTo(this IQueryable<StateSpanEntity> spans, NocturneDbContext db) =>
        db.HistoryClamped ? spans.Where(s => !s.ReopenedIntoWindow) : spans;

    /// <summary>
    /// <paramref name="spans"/> as the reader of <paramref name="db"/> may know them. The source is left out before a
    /// query filters or groups by it, so a reader cannot learn it by asking for a source.
    /// </summary>
    public static IQueryable<StateSpanEntity> WithSourcesShownTo(this IQueryable<StateSpanEntity> spans, NocturneDbContext db) =>
        !db.HistoryClamped
            ? spans
            : spans.Select(WithSourceWithheld);

    internal static readonly Expression<Func<StateSpanEntity, StateSpanEntity>> WithSourceWithheld = s => new StateSpanEntity
    {
        Id = s.Id,
        TenantId = s.TenantId,
        Category = s.Category,
        State = s.State,
        StartTimestamp = s.StartTimestamp,
        EndTimestamp = s.EndTimestamp,
        Source = s.ReopenedIntoWindow ? null : s.Source,
        WriterGrantId = s.ReopenedIntoWindow ? null : s.WriterGrantId,
        MetadataJson = s.MetadataJson,
        LegacyId = s.LegacyId,
        LegacyIdHash = s.LegacyIdHash,
        SupersededById = s.SupersededById,
        ReopenedIntoWindow = s.ReopenedIntoWindow,
        IsDuplicate = s.IsDuplicate,
        WrittenLive = s.WrittenLive,
        UpstreamFingerprint = s.UpstreamFingerprint,
        WriteBackSentFingerprint = s.WriteBackSentFingerprint,
        EditedFields = s.EditedFields,
        DeletedAt = s.DeletedAt,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        SysCreatedAt = s.SysCreatedAt,
        SysUpdatedAt = s.SysUpdatedAt,
    };
}
