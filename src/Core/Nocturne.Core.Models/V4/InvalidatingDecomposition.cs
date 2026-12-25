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
    private readonly HashSet<TRecord> _superseded = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TRecord, string> _rejected = new(ReferenceEqualityComparer.Instance);

    /// <summary>The records sent with <c>isValid: false</c> that deleted the live record their id names.</summary>
    public IReadOnlySet<TRecord> Invalidated => _invalidated;

    /// <summary>
    /// The records of a document refused whole: one with no live row of which its user deleted or erased some part, or
    /// one every store of which its user deleted; and the superseded versions of such a document.
    /// </summary>
    public IReadOnlySet<TRecord> Refused => _refused;

    /// <summary>
    /// Every version of a document except the one written, or except the last one when no version carries a store.
    /// </summary>
    public IReadOnlySet<TRecord> Superseded => _superseded;

    /// <summary>The records the store refuses however often they are sent, each with why, fit to show the client.</summary>
    public IReadOnlyDictionary<TRecord, string> Rejected => _rejected;

    public void Reject(TRecord record, string reason) => _rejected.TryAdd(record, reason);

    public void AddInvalidated(TRecord record) => _invalidated.Add(record);

    public void AddRefused(TRecord record) => _refused.Add(record);

    public void AddSuperseded(TRecord record) => _superseded.Add(record);
}
