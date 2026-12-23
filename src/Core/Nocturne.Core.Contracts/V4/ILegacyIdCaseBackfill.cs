namespace Nocturne.Core.Contracts.V4;

/// <summary>What <see cref="ILegacyIdCaseBackfill"/> lower-cases in one pass.</summary>
public enum LegacyIdCaseScope
{
    /// <summary>The legacy ids of every record table but the profile tables, and the recreation blocks kept under them.</summary>
    Records,

    /// <summary>The document ids of the five profile tables' keys, and the recreation blocks kept under them.</summary>
    ProfileDocuments,
}

/// <summary>
/// Lower-cases the uuid-shaped legacy ids the caller's tenant stored before they were stored under
/// <c>LegacyIdCase.Stored</c>, and the state span keys a Pump Suspend treatment's id was prefixed into
/// (<c>PumpSuspensionSpanKeys.DeviceEventPrefix</c>), table by table in history order, one bounded window per call.
/// A profile table's key is <c>"{documentId}:{store}"</c>, of which only the document id is lower-cased
/// (<c>LegacyIdCase.StoredDocumentKey</c>).
/// </summary>
public interface ILegacyIdCaseBackfill
{
    /// <summary>
    /// Lower-cases the next window of rows of <paramref name="scope"/> from <paramref name="position"/>, in one
    /// transaction. Where a live row would take an id a live row already holds in another case, every live row of
    /// that id but the one that arrived first is soft-deleted beforehand; in <see cref="LegacyIdCaseScope.ProfileDocuments"/>
    /// the unit is the whole document in all five tables, and the one written newest stays. After the record tables,
    /// the recreation blocks kept under a legacy id are lower-cased the same way, the extra blocks of an id dropped.
    /// </summary>
    Task<LegacyIdCaseBackfillStep> RunAsync(
        LegacyIdCaseScope scope, LegacyIdCaseBackfillPosition position, CancellationToken ct = default);
}

/// <param name="Table">The index of the table the window is in; past the record tables, the recreation blocks.</param>
/// <param name="At">The <c>sys_updated_at</c> of the row the window starts after.</param>
/// <param name="After">The id of the row the window starts after.</param>
public sealed record LegacyIdCaseBackfillPosition(int Table, DateTime At, Guid After)
{
    /// <summary>The start of the first table.</summary>
    public static LegacyIdCaseBackfillPosition Start { get; } = new(0, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Guid.Empty);
}

/// <param name="Next">Where the next window starts, or null once no uuid-shaped legacy id is left in another case.</param>
/// <param name="Lowered">The rows and blocks whose legacy id was lower-cased.</param>
/// <param name="Retired">The live rows soft-deleted because another live row held their id in another case.</param>
/// <param name="Merged">The recreation blocks deleted because another block held their id in another case.</param>
public sealed record LegacyIdCaseBackfillStep(LegacyIdCaseBackfillPosition? Next, int Lowered, int Retired, int Merged);
