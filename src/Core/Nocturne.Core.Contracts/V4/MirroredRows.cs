namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// What this tenant holds of the patient devices or insulins of another instance it mirrors. Those tables keep no
/// source, so a copy is known by its id, which is made from the tenant and the id the row has there.
/// </summary>
/// <remarks>
/// A tenant copies the rows when it has none of its own, and follows them from then on: a row added there is
/// added, and a copied one is written as it is there, over a change made here. A row a person added here is left
/// alone, and a copy a person deleted here stays deleted. A tenant with rows of its own and no copy copies none.
/// </remarks>
public sealed class MirroredRows
{
    private readonly Func<Guid, Guid>? _localIdOf;
    private readonly IReadOnlySet<Guid> _held;

    /// <param name="localIdOf">Gives the id of the copy of the row the other instance names by an id.</param>
    /// <param name="held">The ids of the live copies.</param>
    public MirroredRows(Func<Guid, Guid> localIdOf, IReadOnlySet<Guid> held)
    {
        _localIdOf = localIdOf;
        _held = held;
    }

    private MirroredRows() => _held = new HashSet<Guid>();

    /// <summary>A tenant that copies none.</summary>
    public static MirroredRows None { get; } = new();

    /// <summary>Whether the tenant holds copies and follows them.</summary>
    public bool Follows => _localIdOf is not null;

    /// <summary>
    /// The id of the copy of <paramref name="id"/>, whether or not the tenant holds it yet, or null when it
    /// copies none.
    /// </summary>
    public Guid? CopyOf(Guid id) => _localIdOf?.Invoke(id);

    /// <summary>The id of the live copy of <paramref name="id"/>, or null when there is none to refer to.</summary>
    public Guid? HeldCopyOf(Guid id) => CopyOf(id) is { } copy && _held.Contains(copy) ? copy : null;
}
