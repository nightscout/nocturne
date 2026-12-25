namespace Nocturne.Core.Contracts.Uploads;

/// <summary>
/// Walks the records of the caller's tenant that keep the unknown fields of an uploaded document, deleted ones too, for
/// the <see cref="Nocturne.Core.Models.UploadedCredentials"/> that were stored with them before uploads lost them.
/// </summary>
public interface IStoredCredentialSweep
{
    /// <summary>How many tables the walk has; a table is named by its position.</summary>
    int TableCount { get; }

    /// <summary>The next <paramref name="pageSize"/> rows of <paramref name="table"/> after <paramref name="after"/>, by id.</summary>
    Task<StoredCredentialPage> ReadAsync(int table, Guid after, int pageSize, CancellationToken ct = default);

    /// <summary>
    /// Removes the credentials from the rows <paramref name="page"/> holds, and nothing else of them: no other column, no
    /// audit row, no change event. A read that is cached from them is cleared.
    /// </summary>
    /// <returns>How many rows lost one.</returns>
    Task<int> RemoveAsync(int table, StoredCredentialPage page, CancellationToken ct = default);
}

/// <param name="Last">The id of the last row read, or null when there was none.</param>
/// <param name="Holding">The rows that hold a credential.</param>
/// <param name="Values">The different texts they hold as one. Never log them.</param>
public sealed record StoredCredentialPage(Guid? Last, IReadOnlyList<Guid> Holding, IReadOnlyList<string> Values)
{
    /// <summary>Without <see cref="Values"/>, so the page cannot carry one into a log.</summary>
    public override string ToString() => $"{Holding.Count} rows to {Last}";
}
