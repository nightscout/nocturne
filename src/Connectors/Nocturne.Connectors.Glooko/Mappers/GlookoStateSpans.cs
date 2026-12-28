using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>The state spans a batch maps to.</summary>
public sealed class GlookoStateSpans : List<StateSpan>
{
    /// <summary>As <see cref="GlookoTempBasals.SkippedRecords"/>, for the records of state spans.</summary>
    public int SkippedRecords { get; set; }
}
