using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>The result of a named-profile delete.</summary>
/// <param name="Refusal">Why nothing was deleted, or <see cref="ProfileDeletionRefusal.None"/>.</param>
/// <param name="DeletedRecords">Rows soft-deleted across the five profile-scoped tables.</param>
/// <param name="DefaultFrom">See <see cref="ProfileStanding.DefaultFrom"/>.</param>
/// <param name="DefaultUntil">See <see cref="ProfileStanding.DefaultUntil"/>.</param>
public readonly record struct ProfileDeletionResult(
    ProfileDeletionRefusal Refusal,
    int DeletedRecords,
    DateTime? DefaultFrom = null,
    DateTime? DefaultUntil = null
)
{
    /// <summary>True when the delete ran.</summary>
    public bool Deleted => Refusal == ProfileDeletionRefusal.None;
}

/// <summary>
/// Deletes a whole named therapy profile: every <see cref="TherapySettings"/>,
/// <see cref="BasalSchedule"/>, <see cref="CarbRatioSchedule"/>, <see cref="SensitivitySchedule"/>
/// and <see cref="TargetRangeSchedule"/> row carrying that profile name.
/// </summary>
/// <remarks>
/// A profile name is not a row — it is the key five tables share, one row per name per upstream
/// upload document. Nothing else in the API removes that whole set. The per-record deletes take a
/// single id. The V3 profile delete keys on the upload document, so it takes every *other* name in
/// that upload with it.
/// </remarks>
public interface IProfileDeletionService
{
    /// <summary>
    /// Every stored profile with what can be done with it, by name, from one read for all of them. The
    /// refusal is the one <see cref="DeleteByProfileNameAsync"/> would answer now.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProfileStanding>> GetStandingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every profile-scoped record whose profile name matches
    /// <paramref name="profileName"/> exactly, in one transaction that also decides whether it may.
    /// </summary>
    /// <param name="profileName">
    /// The profile name, matched case-sensitively — <c>Default</c> and <c>default</c> are two
    /// profiles, which is the case this exists for.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProfileDeletionResult> DeleteByProfileNameAsync(
        string profileName,
        CancellationToken ct = default
    );
}
