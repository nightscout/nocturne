using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// What the pages of an import stored so far say about whose record a row holds, so a page can give a row its
/// record's own legacy id when an earlier page read the other half: that the row was written with another record,
/// or that the treatment it is stored under was re-typed.
/// </summary>
/// <remarks>
/// An import can run for hours in many processes, so <see cref="Notes"/> goes with its checkpoint. A live row is
/// alone under its legacy id in its table, so the two name it.
/// </remarks>
public sealed class ImportedRows
{
    private readonly Dictionary<(string Table, string LegacyId), ImportedRow> _rows = [];

    public ImportedRows(IEnumerable<ImportedRow>? notes = null)
    {
        foreach (var note in notes ?? [])
            _rows[(note.Table, note.LegacyId)] = note;
    }

    /// <summary>Everything noted, in the form a checkpoint stores.</summary>
    public IReadOnlyCollection<ImportedRow> Notes => _rows.Values;

    /// <summary>Notes the record last written onto a row, or with a null <paramref name="record"/> that it holds its own.</summary>
    public void NoteWritten(Type model, string legacyId, Guid rowId, string? record) =>
        Set(Of(model, legacyId) with { RowId = record is null ? null : rowId, Record = record });

    /// <summary>Notes whether the treatment <paramref name="legacyId"/> was last read without the part this table holds of it.</summary>
    public void NoteRetyped(Type model, string legacyId, bool retyped) =>
        Set(Of(model, legacyId) with { Retyped = retyped });

    /// <summary>Whether the treatment <paramref name="legacyId"/> was last read without the part this table holds of it.</summary>
    public bool IsRetyped(Type model, string legacyId) => Of(model, legacyId).Retyped;

    /// <summary>Whether the row under <paramref name="legacyId"/> was last written with another record.</summary>
    public bool HoldsAnother(Type model, string legacyId) => Of(model, legacyId).Record is not null;

    /// <summary>The handover of the row under <paramref name="legacyId"/>, or null while either half is unknown.</summary>
    public LegacyIdHandover? HandoverOf(Type model, string legacyId) =>
        Of(model, legacyId) is { Retyped: true, RowId: { } rowId, Record: { } record }
            ? new LegacyIdHandover(model, rowId, legacyId, record)
            : null;

    /// <summary>Forgets a row that no longer holds the id it was noted under.</summary>
    public void Forget(LegacyIdHandover handedOver) => _rows.Remove((handedOver.Model.Name, handedOver.From));

    private ImportedRow Of(Type model, string legacyId) =>
        _rows.GetValueOrDefault((model.Name, legacyId)) ?? new ImportedRow(model.Name, legacyId);

    private void Set(ImportedRow row)
    {
        if (row is { Record: null, Retyped: false })
            _rows.Remove((row.Table, row.LegacyId));
        else
            _rows[(row.Table, row.LegacyId)] = row;
    }
}

/// <summary>One row of <see cref="ImportedRows"/>.</summary>
/// <param name="Table">The name of the model its table is served as.</param>
/// <param name="LegacyId">The legacy id it is stored under.</param>
/// <param name="RowId">Its id, when it was written with another record.</param>
/// <param name="Record">The legacy id of that record.</param>
/// <param name="Retyped">Whether the treatment <paramref name="LegacyId"/> names was re-typed.</param>
public sealed record ImportedRow(
    string Table, string LegacyId, Guid? RowId = null, string? Record = null, bool Retyped = false);
