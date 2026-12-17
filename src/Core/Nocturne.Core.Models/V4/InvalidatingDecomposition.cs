namespace Nocturne.Core.Models.V4;

/// <summary>
/// The decomposition of a batch of legacy <typeparamref name="TRecord"/> records, with the records that
/// deleted a stored one and those a user's delete refused.
/// </summary>
public sealed class InvalidatingDecomposition<TRecord> : DecompositionResult
    where TRecord : class
{
    private readonly HashSet<TRecord> _invalidated = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TRecord> _refused = new(ReferenceEqualityComparer.Instance);

    /// <summary>The records sent with <c>isValid: false</c> that deleted the live record their id names.</summary>
    public IReadOnlySet<TRecord> Invalidated => _invalidated;

    /// <summary>The records of which nothing was written, because the user had deleted every part of them.</summary>
    public IReadOnlySet<TRecord> Refused => _refused;

    public void AddInvalidated(TRecord record) => _invalidated.Add(record);

    public void AddRefused(TRecord record) => _refused.Add(record);
}
