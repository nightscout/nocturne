namespace Nocturne.Core.Models.V4;

/// <summary>
/// The catalogue formulation a typed insulin name holds, from <see cref="InsulinCatalog.MatchName"/>.
/// </summary>
public record InsulinNameMatch
{
    /// <summary>
    /// The formulation the name holds, or <c>null</c> when the catalogue holds none for it.
    /// </summary>
    public InsulinFormulation? Formulation { get; init; }
}
