using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The temp basals a batch of basal records maps to.</summary>
/// <param name="Spans">One span per record the mapper kept. Its rate is null when Glooko gave none that can be read.</param>
/// <param name="SkippedRecords">
///     How many basal records the mapper could not read: a null element, or a timestamp that is empty or cannot be
///     parsed. A stored span may be one of them, so a batch with any is not a complete read of its range.
/// </param>
public sealed record GlookoTempBasals(List<TempBasal> Spans, int SkippedRecords)
{
    /// <summary>
    ///     The legacy ids of the records read but left out of <see cref="Spans"/>, because a known span starts with
    ///     them. Glooko still has them, so a span stored under one of these ids is not one it removed.
    /// </summary>
    public IReadOnlySet<string> LeftOutIds { get; init; } = new HashSet<string>();

    /// <summary>
    ///     The start by the general time of each span whose pump clock shows another one, by legacy id
    ///     (<see cref="GlookoV2Span{T}.GeneralStart"/>).
    /// </summary>
    public IReadOnlyDictionary<string, DateTime> GeneralStarts { get; init; } = new Dictionary<string, DateTime>();

    /// <summary>The legacy ids of the spans Glooko sent as deleted and that no span of <see cref="Spans"/> has.</summary>
    public IReadOnlySet<string> DeletedIds { get; init; } = new HashSet<string>();

    /// <summary>
    ///     The legacy ids that a deleted record and one span of <see cref="Spans"/> have. The id does not hold the start by
    ///     the pump's clock, so the span can start at another time than the stored one.
    /// </summary>
    public IReadOnlySet<string> ReplacedIds { get; init; } = new HashSet<string>();

    /// <summary>
    ///     The legacy ids of the records whose rate was sent and cannot be read. A record with no rate is not among
    ///     them: a temp basal can be sent as a percentage alone.
    /// </summary>
    public IReadOnlySet<string> UnreadRateIds { get; init; } = new HashSet<string>();

    /// <summary>Whether the time of each V2 record could be read (<see cref="GlookoV2SpanFeed{T}.Times"/>).</summary>
    public IReadOnlyList<FeedRecord> Times { get; init; } = [];

    /// <summary>
    ///     The basal records of the batch. A span with a rate that cannot be read counts as unread although it is
    ///     stored, since the insulin it gave is not counted.
    /// </summary>
    public IReadOnlyList<FeedRecord> Records =>
    [
        .. Spans.Select(span => new FeedRecord(
            KeyOf(span.LegacyId!), span.StartTimestamp, IsUnread(span))),
        .. LeftOutIds.Concat(DeletedIds).Select(id => new FeedRecord(KeyOf(id), At: null, IsUnread: false)),
        .. Times,
    ];

    /// <summary>The keys of the unread ones of <see cref="Records"/> that are stored nevertheless.</summary>
    public IEnumerable<string> UnreadSpanKeys =>
        Spans.Where(IsUnread).Select(span => KeyOf(span.LegacyId!));

    private bool IsUnread(TempBasal span) => span.Rate is null && UnreadRateIds.Contains(span.LegacyId!);

    private static string KeyOf(string legacyId) => UnreadRecord.KeyOf("basal", legacyId);
}
