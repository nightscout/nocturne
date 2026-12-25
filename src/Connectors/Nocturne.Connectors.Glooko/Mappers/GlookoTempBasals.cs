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
    ///     The start by the general time of each span whose pump clock shows another one, by legacy id. A span stored
    ///     before the pump's clock was read is there. The second showing of a time that came twice is left out when its
    ///     id can be that of the first one (<see cref="GlookoV2Span{T}.GeneralStart"/>).
    /// </summary>
    public IReadOnlyDictionary<string, DateTime> GeneralStarts { get; init; } = new Dictionary<string, DateTime>();

    /// <summary>The legacy ids of the spans Glooko sent as deleted and that no span of <see cref="Spans"/> has.</summary>
    public IReadOnlySet<string> DeletedIds { get; init; } = new HashSet<string>();

    /// <summary>The legacy ids of the spans Glooko sent as deleted and that one of <see cref="Spans"/> has too.</summary>
    public IReadOnlySet<string> ReplacedIds { get; init; } = new HashSet<string>();
}
