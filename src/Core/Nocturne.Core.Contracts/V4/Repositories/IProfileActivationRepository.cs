using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>Repository for <see cref="ProfileActivation"/> records.</summary>
public interface IProfileActivationRepository
    : ILegacyKeyedRepository<ProfileActivation>,
      ISyncKeyedRepository<ProfileActivation>,
      IDeviceAttributedRepository<ProfileActivation>
{
    /// <summary>
    /// The live activations that overlap <paramref name="from"/>..<paramref name="to"/>, by start, oldest
    /// first: started at or before <paramref name="to"/>, and open or ended after <paramref name="from"/>.
    /// </summary>
    Task<IReadOnlyList<ProfileActivation>> GetOverlappingAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="GetOverlappingAsync"/>, with <see cref="ProfileActivation.Snapshot"/> and
    /// <see cref="V4RecordBase.AdditionalProperties"/> left null: they are most of an activation, and which one
    /// applies does not depend on them.
    /// </summary>
    Task<IReadOnlyList<ProfileActivation>> GetOverlappingWithoutSnapshotsAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default);

    /// <summary>The live activations that start after <paramref name="after"/>, oldest first.</summary>
    Task<IReadOnlyList<ProfileActivation>> GetStartingAfterAsync(
        DateTime after, int limit, CancellationToken ct = default);

    /// <summary>The live requested activations started at or before <paramref name="at"/>, newest first.</summary>
    Task<IReadOnlyList<ProfileActivation>> GetRequestedAtOrBeforeAsync(
        DateTime at, int limit, CancellationToken ct = default);

    /// <summary>
    /// The data source, app and uploader of every live effective activation, one row per distinct
    /// combination, with the earliest one's start: the sources whose requested activations from then on
    /// never resolve on their own.
    /// </summary>
    Task<IReadOnlyList<(string? DataSource, string? App, string? EnteredBy, DateTime FirstStart)>> GetEffectiveSourcesAsync(
        CancellationToken ct = default);

    /// <summary>The activations with <paramref name="ids"/>, deleted or not.</summary>
    Task<IReadOnlyList<ProfileActivation>> GetIncludingDeletedAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// The live activations that end at one of <paramref name="starts"/> or confirm one of
    /// <paramref name="ids"/>, oldest first.
    /// </summary>
    Task<IReadOnlyList<ProfileActivation>> GetSettledByAsync(
        IReadOnlyCollection<DateTime> starts, IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Whether the live activation under this key was stored by a treatment, a connector or a person rather than
    /// sent by an uploader through the V4 API. Reads past the caller's history clamp, as the upsert of the key does.
    /// </summary>
    Task<bool> IsHeldByAnotherWriterAsync(
        string dataSource, string syncIdentifier, CancellationToken ct = default);

    /// <summary>
    /// Writes activations' ends, and the requested activation each effective one confirms or none, in
    /// one save; ids with no live row are skipped.
    /// </summary>
    Task<int> SettleAsync(
        IReadOnlyDictionary<Guid, DateTime?> ends, IReadOnlyDictionary<Guid, Guid?> confirms, CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes every activation written by <paramref name="dataSource"/> and writes
    /// <paramref name="activations"/> in their place in one transaction. For the sample-data seeder's
    /// idempotent re-seed only.
    /// </summary>
    Task ReplaceByDataSourceAsync(
        string dataSource, IReadOnlyCollection<ProfileActivation> activations, CancellationToken ct = default);
}
