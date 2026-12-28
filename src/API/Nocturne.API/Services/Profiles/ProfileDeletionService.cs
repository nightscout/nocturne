using System.Data;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Services.WriteBack;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles;

/// <inheritdoc />
internal sealed class ProfileDeletionService : IProfileDeletionService
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ProfileStoreTimelineSource _stores;
    private readonly IAuditContext _auditContext;
    private readonly ILoopClosedLoopStamper _closedLoop;
    private readonly TimeProvider _time;
    private readonly ILogger<ProfileDeletionService> _logger;
    private readonly IRecordChangePublisher? _changes;
    private readonly DetachedUpstreamRemoval? _upstream;

    /// <summary>
    /// Initializes a new instance of <see cref="ProfileDeletionService"/>.
    /// </summary>
    /// <param name="contextFactory">Creates the tenant-scoped context the cascade runs on.</param>
    /// <param name="stores">
    /// The scope's profile store, shared with the resolvers. Read for <see cref="GetStandingsAsync"/>
    /// only: the delete reads the store again in its own transaction.
    /// </param>
    /// <param name="auditContext">
    /// Attribution for the delete. It decides <c>deleted_by_user</c>, and so whether a later resync
    /// may re-create the rows — see <see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{T}"/>.
    /// </param>
    /// <param name="closedLoop">Restamps the Loop snapshots the deleted settings governed.</param>
    /// <param name="time">The clock the default profile is read at.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="changes">Told which profile models the committed delete wrote.</param>
    /// <param name="upstream">Removes the upstream copies of the documents the delete emptied.</param>
    public ProfileDeletionService(
        INocturneDbContextFactory contextFactory,
        ProfileStoreTimelineSource stores,
        IAuditContext auditContext,
        ILoopClosedLoopStamper closedLoop,
        TimeProvider time,
        ILogger<ProfileDeletionService> logger,
        IRecordChangePublisher? changes = null,
        DetachedUpstreamRemoval? upstream = null
    )
    {
        _contextFactory = contextFactory;
        _stores = stores;
        _auditContext = auditContext;
        _closedLoop = closedLoop;
        _time = time;
        _logger = logger;
        _changes = changes;
        _upstream = upstream;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProfileStanding>> GetStandingsAsync(CancellationToken ct = default) =>
        StandingsOf(await _stores.GetAsync(ct));

    /// <inheritdoc />
    /// <remarks>
    /// The check and the deletes run on one snapshot. A document that arrives after the check is not in it,
    /// so none of its rows are deleted; a write that changes a row the deletes reach makes the attempt
    /// fail and run again, check included. A new default saved after the snapshot that touches no such row
    /// leaves what it would have left had it been saved after the delete.
    /// <para>
    /// An upstream copy holds a whole document, so only one that no live profile is left in is removed there.
    /// </para>
    /// </remarks>
    public async Task<ProfileDeletionResult> DeleteByProfileNameAsync(
        string profileName,
        CancellationToken ct = default
    )
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var scope = $"profile_name={profileName}";
        List<DateTime> deletedStarts = [];
        IReadOnlyCollection<string> emptied = [];

        // The therapy settings go last: the projection keys on them, so while a therapy-settings row
        // survives the profile still resolves. A roll-back therefore cannot leave a name whose schedules
        // are gone but which every legacy consumer still reads as present.
        var result = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var rows = await TherapySettingsRepository.StoreIndexOfAsync(ctx, token);
                var standing = StandingsOf(ProfileStoreTimeline.From(rows))
                    .FirstOrDefault(s => string.Equals(s.ProfileName, profileName, StringComparison.Ordinal));
                if (standing is null)
                    return new ProfileDeletionResult(ProfileDeletionRefusal.NotFound, 0);
                if (standing.DeleteRefusal != ProfileDeletionRefusal.None)
                    return new ProfileDeletionResult(
                        standing.DeleteRefusal, 0, standing.DefaultFrom, standing.DefaultUntil);

                var versions = rows.Where(r => string.Equals(r.ProfileName, profileName, StringComparison.Ordinal)).ToList();
                deletedStarts = versions.Select(r => r.Timestamp).ToList();

                var deleted =
                    await ctx.AuditedSoftDeleteAsync(
                        ctx.BasalSchedules.Where(e => e.ProfileName == profileName),
                        _auditContext, scope, ct: token)
                    + await ctx.AuditedSoftDeleteAsync(
                        ctx.CarbRatioSchedules.Where(e => e.ProfileName == profileName),
                        _auditContext, scope, ct: token)
                    + await ctx.AuditedSoftDeleteAsync(
                        ctx.SensitivitySchedules.Where(e => e.ProfileName == profileName),
                        _auditContext, scope, ct: token)
                    + await ctx.AuditedSoftDeleteAsync(
                        ctx.TargetRangeSchedules.Where(e => e.ProfileName == profileName),
                        _auditContext, scope, ct: token)
                    + await ctx.AuditedSoftDeleteAsync(
                        ctx.TherapySettings.Where(e => e.ProfileName == profileName),
                        _auditContext, scope, ct: token);
                emptied = await ProfileSentIds.OfEmptiedDocumentsAsync(ctx, versions.Select(r => r.DocumentId).ToHashSet(), token);
                return new ProfileDeletionResult(ProfileDeletionRefusal.None, deleted);
            },
            standsWithoutCheck: r => !r.Deleted,
            isolationLevel: IsolationLevel.RepeatableRead,
            ct: ct);

        if (!result.Deleted)
            return result;

        // Started before anything the caller can cancel, since the delete stands.
        var removal = _upstream?.RemoveAsync<Profile>(emptied) ?? Task.CompletedTask;

        await _changes.PublishWrittenAsync(
            [typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule),
             typeof(SensitivitySchedule), typeof(TargetRangeSchedule)]);

        await _closedLoop.AfterLoopSettingsWrittenAsync(deletedStarts, ct);

        _logger.LogInformation(
            "Deleted therapy profile {ProfileName}: {Count} records across five tables",
            LogText.Sanitize(profileName),
            result.DeletedRecords
        );

        await removal;
        return result;
    }

    private IReadOnlyList<ProfileStanding> StandingsOf(ProfileStoreTimeline stores)
    {
        var nowMills = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var defaultNow = stores.DefaultAt(nowMills);
        var later = stores.DefaultsAfter(nowMills).ToList();

        return stores.Names
            .Order(StringComparer.Ordinal)
            .Select(name =>
            {
                var isDefault = string.Equals(name, defaultNow, StringComparison.Ordinal);
                var own = later.Where(l => string.Equals(l.Store, name, StringComparison.Ordinal)).ToList();
                var planned = own.Where(l => !l.FollowsChoice).ToList();
                // A planned default comes before the reasons that ask for another choice, which would not end it.
                var refusal =
                    stores.Names.Count == 1 ? ProfileDeletionRefusal.OnlyProfile
                    : planned.Count > 0 ? ProfileDeletionRefusal.DefaultPlanned
                    : isDefault ? ProfileDeletionRefusal.DefaultProfile
                    : own.Count > 0 ? ProfileDeletionRefusal.DefaultLater
                    : ProfileDeletionRefusal.None;
                return new ProfileStanding(
                    name,
                    refusal,
                    refusal == ProfileDeletionRefusal.DefaultLater ? own[0].StartMills.ToUtcDateTime() : null,
                    refusal == ProfileDeletionRefusal.DefaultPlanned ? planned[^1].EndMills?.ToUtcDateTime() : null,
                    CanMakeDefault: !isDefault
                        || later.Any(l => l.FollowsChoice && !string.Equals(l.Store, name, StringComparison.Ordinal)));
            })
            .ToList();
    }
}
