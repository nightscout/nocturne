namespace Nocturne.Core.Models.V4;

/// <summary>
/// The scalars of an <see cref="ApsSnapshot"/> that decide its device COB beside the
/// <see cref="ApsSnapshot.Cob"/> column (<see cref="ApsStoredColumns.DeviceCob(double?, long, ApsCobFacts)"/>),
/// so a series read can carry them without the command blobs and their prediction arrays.
/// </summary>
/// <param name="Algorithm">The snapshot's algorithm; Loop reads its own COB, any other reads its stored commands.</param>
/// <param name="FromDeviceStatus">
/// Whether a v1 device status was decomposed into the snapshot, which a native v4 upload never is: it
/// reads whether the row has a <see cref="V4RecordBase.LegacyId"/>. A native snapshot that a legacy replacement
/// (v1/v3 PUT or socket update) rekeyed and the native client then resent under its sync key keeps that
/// <c>LegacyId</c>, so it reads as decomposed.
/// </param>
/// <param name="LoopCobTimestamp">The <c>timestamp</c> of the <c>cob</c> in the stored Loop status.</param>
/// <param name="EnactedCob">The <c>COB</c> of the stored enacted command.</param>
/// <param name="EnactedTimestamp">The <c>timestamp</c> of the stored enacted command.</param>
/// <param name="SuggestedCob">The <c>COB</c> of the stored suggested command.</param>
/// <param name="SuggestedTimestamp">The <c>timestamp</c> of the stored suggested command.</param>
public readonly record struct ApsCobFacts(
    AidAlgorithm Algorithm = default,
    bool FromDeviceStatus = false,
    string? LoopCobTimestamp = null,
    double? EnactedCob = null,
    string? EnactedTimestamp = null,
    double? SuggestedCob = null,
    string? SuggestedTimestamp = null);
