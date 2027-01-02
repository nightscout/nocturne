using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>The decomposed treatment keys <paramref name="keys"/> holds, for a test to replace one member of.</summary>
internal class DelegatingDecomposedTreatmentKeys(IDecomposedTreatmentKeys keys) : IDecomposedTreatmentKeys
{
    public virtual Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => keys.RecordSentAsync(records, ct);

    public virtual Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => keys.RecordAppliedAsync(records, ct);

    public virtual Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => keys.RecordSendingAsync(records, ct);

    public virtual Task<IReadOnlySet<string>> GetDeletedAfterReplacedAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetDeletedAfterReplacedAsync(legacyIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetSentRowsAsync(rowIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetConnectorsOwnRowsAsync(rowIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetRowsInTheirDocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetRowsInTheirDocumentAsync(rowIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetSentDeletedRowsAsync(rowIds, ct);

    public virtual Task<IReadOnlyList<CopyBehindAConnectors>> GetCopiesBehindConnectorsAsync(
        IReadOnlyCollection<Guid> rowIds, bool withTheirMeals = false, CancellationToken ct = default)
        => keys.GetCopiesBehindConnectorsAsync(rowIds, withTheirMeals, ct);

    public virtual Task<IReadOnlySet<Guid>> GetRowsOnlyTheirDocumentHoldsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetRowsOnlyTheirDocumentHoldsAsync(rowIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetDeletedRowsWithADocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetDeletedRowsWithADocumentAsync(rowIds, ct);

    public virtual Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        keys.GetStayedDocumentsAsync(rowIds, ct);
    public virtual Task<IReadOnlyList<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, bool asOneDocument = false, CancellationToken ct = default)
        => keys.GetDeletedDocumentsAsync(rowIds, asOneDocument, ct);

    public virtual Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default)
        => keys.RecordRemovalAsync(key, remove, ct);

    public virtual Task<IReadOnlySet<Guid>> GetRowsWithASentCopyAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetRowsWithASentCopyAsync(rowIds, ct);

    public virtual Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetRowsWithLiveCopiesAsync(rowIds, ct);

    public virtual Task<IReadOnlyList<TakenBackCopy>> GetCopiesOfTakenBackAsync(IReadOnlyCollection<string> taken, CancellationToken ct = default)
        => keys.GetCopiesOfTakenBackAsync(taken, ct);

    public virtual Task<string?> GetHeldCopyKeyAsync(Guid recordId, CancellationToken ct = default)
        => keys.GetHeldCopyKeyAsync(recordId, ct);

    public virtual Task<string?> GetLegacyIdAsync(Guid rowId, CancellationToken ct = default)
        => keys.GetLegacyIdAsync(rowId, ct);

    public virtual Task<IReadOnlySet<Guid>> GetCarbsOfMealAsync(Guid bolusId, CancellationToken ct = default)
        => keys.GetCarbsOfMealAsync(bolusId, ct);

    public virtual Task<IReadOnlyDictionary<Guid, Type>> GetLiveRowsUnderAsync(string key, CancellationToken ct = default)
        => keys.GetLiveRowsUnderAsync(key, ct);

    public virtual Task<EverStored> GetEverStoredAsync(
        string? key, IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
        => keys.GetEverStoredAsync(key, rowIds, ct);

    public virtual Task<bool> IsWrittenOntoAsync(string key, CancellationToken ct = default)
        => keys.IsWrittenOntoAsync(key, ct);

    public virtual Task<IReadOnlyDictionary<(Type Model, string SyncIdentifier), string>> GetFreedSyncIdentifiersAsync(
        string source, IReadOnlyCollection<string> syncIdentifiers, CancellationToken ct = default)
        => keys.GetFreedSyncIdentifiersAsync(source, syncIdentifiers, ct);

    public virtual Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetHeldLegacyIdsAsync(legacyIds, ct);

    public virtual Task<IReadOnlyList<HeldClientIds>> GetHeldClientIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetHeldClientIdsAsync(legacyIds, ct);

    public virtual Task<StoredTreatmentRecords> GetStoredAtAsync(IReadOnlyCollection<DateTime> times, CancellationToken ct = default)
        => keys.GetStoredAtAsync(times, ct);

    public virtual Task<IReadOnlyList<StoredGroupRow>?> GetStoredGroupRowsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetStoredGroupRowsAsync(legacyIds, ct);

    public virtual Task<IReadOnlySet<string>> GetDeletedLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetDeletedLegacyIdsAsync(legacyIds, ct);

    public virtual Task<IReadOnlyList<string>> GetLiveInvalidLegacyIdsAsync(CancellationToken ct = default)
        => keys.GetLiveInvalidLegacyIdsAsync(ct);

    public virtual Task StoreDeletedAsync(
        IReadOnlyCollection<V4Models.IV4Record> records, IReadOnlyCollection<StateSpan> spans, CancellationToken ct = default)
        => keys.StoreDeletedAsync(records, spans, ct);

    public virtual Task<ClientIdRekey> RekeyClientIdsAsync(
        string source, IReadOnlyList<ClientIdEquivalent> equivalents, CancellationToken ct = default)
        => keys.RekeyClientIdsAsync(source, equivalents, ct);

    public virtual Task<int> GatherCopiesAsync(IReadOnlyCollection<SecondCopy> copies, CancellationToken ct = default) =>
        keys.GatherCopiesAsync(copies, ct);

    public virtual Task MarkCarbsKeptForSplitAsync(
        IReadOnlyDictionary<string, string> waiting, IReadOnlyCollection<string> written, CancellationToken ct = default) =>
        keys.MarkCarbsKeptForSplitAsync(waiting, written, ct);

    public virtual Task<IReadOnlySet<Guid>> HandOverAsync(
        IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct = default)
        => keys.HandOverAsync(handovers, ct);

    public virtual Task<IReadOnlyDictionary<string, IReadOnlyList<StoredFingerprint>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetFingerprintsFromSourceAsync(source, legacyIds, ct);

    public virtual Task MarkTempBasalsKeptForUnreadAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.MarkTempBasalsKeptForUnreadAsync(legacyIds, ct);

    public virtual Task<IReadOnlySet<string>> GetTempBasalsKeptForUnreadAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
        => keys.GetTempBasalsKeptForUnreadAsync(legacyIds, ct);

    public virtual Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default)
        => keys.StampUnfingerprintedAsync(source, fingerprints, ct);
}
