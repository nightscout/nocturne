using System.Data;
using Nocturne.API.Helpers;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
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
    public ProfileDeletionService(
        INocturneDbContextFactory contextFactory,
        ProfileStoreTimelineSource stores,
        IAuditContext auditContext,
        ILoopClosedLoopStamper closedLoop,
        TimeProvider time,
        ILogger<ProfileDeletionService> logger,
        IRecordChangePublisher? changes = null
    )
    {
        _contextFactory = contextFactory;
        _stores = stores;
        _auditContext = auditContext;
        _closedLoop = closedLoop;
        _time = time;
        _logger = logger;
        _changes = changes;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProfileStanding>> GetStandingsAsync(CancellationToken ct = default)
    {
        var stores = await _stores.GetAsync(ct);
        if (stores.Names.Count == 0)
            return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await StandingsAsync(ctx, stores, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the deletes run on one snapshot. A document that arrives after the check is not in it,
    /// so none of its rows are deleted; a write that changes a row the deletes reach makes the attempt
    /// fail and run again, check included.
    /// </remarks>
    public async Task<ProfileDeletionResult> DeleteByProfileNameAsync(
        string profileName,
        CancellationToken ct = default
    )
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var scope = $"profile_name={profileName}";
        List<DateTime> deletedStarts = [];

        // The therapy settings go last: the projection keys on them, so while a therapy-settings row
        // survives the profile still resolves. A roll-back therefore cannot leave a name whose schedules
        // are gone but which every legacy consumer still reads as present.
        var result = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var rows = await TherapySettingsRepository.StoreIndexOfAsync(ctx, token);
                var standing = (await StandingsAsync(ctx, ProfileStoreTimeline.From(rows), token))
                    .FirstOrDefault(s => string.Equals(s.ProfileName, profileName, StringComparison.Ordinal));
                if (standing is null)
                    return new ProfileDeletionResult(ProfileDeletionRefusal.NotFound, 0);
                if (standing.DeleteRefusal != ProfileDeletionRefusal.None)
                    return new ProfileDeletionResult(standing.DeleteRefusal, 0, standing.DefaultFrom);

                deletedStarts = rows
                    .Where(r => string.Equals(r.ProfileName, profileName, StringComparison.Ordinal))
                    .Select(r => r.Timestamp)
                    .ToList();

                return new ProfileDeletionResult(
                    ProfileDeletionRefusal.None,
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
                        _auditContext, scope, ct: token));
            },
            standsWithoutCheck: r => !r.Deleted,
            isolationLevel: IsolationLevel.RepeatableRead,
            ct: ct);

        if (!result.Deleted)
            return result;

        await _changes.PublishWrittenAsync(
            [typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule),
             typeof(SensitivitySchedule), typeof(TargetRangeSchedule)]);

        await _closedLoop.AfterLoopSettingsWrittenAsync(deletedStarts, ct);

        _logger.LogInformation(
            "Deleted therapy profile {ProfileName}: {Count} records across five tables",
            LogText.Sanitize(profileName),
            result.DeletedRecords
        );

        return result;
    }

    private async Task<IReadOnlyList<ProfileStanding>> StandingsAsync(
        NocturneDbContext ctx, ProfileStoreTimeline stores, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var nowMills = now.ToUnixTimeMilliseconds();
        var switched = await SwitchedFromAsync(ctx, now.UtcDateTime, nowMills, ct);
        var defaultNow = stores.DefaultAt(nowMills);
        var later = stores.NewestDefaultAfter(nowMills);

        return stores.Names
            .Order(StringComparer.Ordinal)
            .Select(name =>
            {
                var isDefault = string.Equals(name, defaultNow, StringComparison.Ordinal);
                var laterIsOther = later is { } l && !string.Equals(name, l.Store, StringComparison.Ordinal);
                var refusal =
                    stores.Names.Count == 1 ? ProfileDeletionRefusal.OnlyProfile
                    : isDefault ? ProfileDeletionRefusal.DefaultProfile
                    : later is not null && !laterIsOther ? ProfileDeletionRefusal.DefaultLater
                    : switched.Contains(name) ? ProfileDeletionRefusal.NamedByProfileSwitch
                    : ProfileDeletionRefusal.None;
                return new ProfileStanding(
                    name,
                    refusal,
                    refusal == ProfileDeletionRefusal.DefaultLater ? later!.Value.StartMills.ToUtcDateTime() : null,
                    CanMakeDefault: !isDefault || laterIsOther);
            })
            .ToList();
    }

    private static async Task<IReadOnlySet<string>> SwitchedFromAsync(
        NocturneDbContext ctx, DateTime now, long nowMills, CancellationToken ct)
    {
        var activations = await ProfileActivationRepository.UnendedAtAsync(ctx, now, ct);
        if (activations.Count == 0)
            return new HashSet<string>();

        var effective = ProfileActivationResolver.FirstEffective.Of(
            await ProfileActivationRepository.EffectiveSourcesOfAsync(ctx, ct));
        return ProfileActivationSelection.ProfilesAppliedFrom(
            ProfileActivationSelection.Eligible(
                activations, ProfileActivationResolver.FirstEffective.BySource(effective)),
            nowMills);
    }
}
