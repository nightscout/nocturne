using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The temp basals a batch of basal records maps to.</summary>
/// <param name="Spans">One span per record the mapper could read.</param>
/// <param name="SkippedRecords">
///     How many basal records the mapper dropped because it could not read them: a null element, or a timestamp
///     that is empty or cannot be parsed. A stored span may be one of them, so a batch with any is not a complete
///     read of its range.
/// </param>
public sealed record GlookoTempBasals(List<TempBasal> Spans, int SkippedRecords);
