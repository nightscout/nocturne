using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Raises the stamp of the rows that depended on a therapy settings row at its old time once a write
/// moves it to another (<see cref="ProfileMoveStamper"/>).
/// </summary>
public interface IProfileMoveStamper
{
    /// <summary>
    /// The rows that depend on <paramref name="stored"/> at its time, read before a write that may move
    /// it to <paramref name="to"/>.
    /// </summary>
    Task<ProfileMove> BeforeWriteAsync(TherapySettings stored, DateTime to, CancellationToken ct);

    /// <summary>Raises the stamp of the rows <paramref name="move"/> read, when <paramref name="written"/> moved.</summary>
    /// <remarks>Takes no cancellation token, for the reason <see cref="V4.ITempBasalRateReresolver"/> gives.</remarks>
    Task AfterWriteAsync(ProfileMove move, TherapySettings written);
}

/// <summary>What <see cref="IProfileMoveStamper.BeforeWriteAsync"/> read, for <see cref="IProfileMoveStamper.AfterWriteAsync"/>.</summary>
public sealed class ProfileMove
{
    internal static readonly ProfileMove None = new(default, []);

    internal ProfileMove(DateTime from, IReadOnlyList<Guid> dependents)
    {
        From = from;
        Dependents = dependents;
    }

    internal DateTime From { get; }

    internal IReadOnlyList<Guid> Dependents { get; }
}

/// <summary>
/// The v3 history read finds the documents a settings write changes from the timeline after it
/// (<see cref="ProfileStoreTimeline.DependentsOf"/>), which no longer shows what depended on a moved
/// row at its old time. Those rows are stamped by the move instead, so the read finds them by their
/// own stamp.
/// </summary>
/// <remarks>
/// A system-derived write, attributed to <see cref="AuditEndpoint"/>, in job scopes of its own that
/// read as no one, as <see cref="V4.LoopClosedLoopStamper"/> is. Settings rows carry no history clamp,
/// but these scopes would still read and stamp rows older than a clamped writer's window if they
/// gained one. The stamp is raised after the write has committed, so it is later than the write's,
/// and never fails the write: a database error is logged and the stamps are left as they were.
/// </remarks>
internal sealed class ProfileMoveStamper(
    IServiceProvider scope,
    ILogger<ProfileMoveStamper> logger) : IProfileMoveStamper
{
    public const string AuditEndpoint = "profile-move";

    public async Task<ProfileMove> BeforeWriteAsync(TherapySettings stored, DateTime to, CancellationToken ct)
    {
        if (to == stored.Timestamp)
            return ProfileMove.None;

        IReadOnlyList<Guid> dependents = [];
        await RunAsync(async repo =>
        {
            var timeline = ProfileStoreTimeline.From(await repo.GetStoreIndexAsync(ct));
            dependents = timeline.DependentsOf(TherapySettings.DocumentIdOf(stored))
                .Select(id => Guid.TryParse(id, out var row) ? row : (Guid?)null)
                .OfType<Guid>()
                .ToList();
        }, "read the rows that depend on a moved therapy settings row");
        return new ProfileMove(stored.Timestamp, dependents);
    }

    public Task AfterWriteAsync(ProfileMove move, TherapySettings written) =>
        move.Dependents.Count == 0 || written.Timestamp == move.From
            ? Task.CompletedTask
            : RunAsync(repo => repo.RaiseModifiedAtAsync(move.Dependents, CancellationToken.None),
                "stamp the rows that depended on a moved therapy settings row");

    private async Task RunAsync(Func<ITherapySettingsRepository, Task> work, string what)
    {
        if (scope.GetRequiredService<ITenantAccessor>() is not { IsResolved: true, Context: { } tenant })
            return;

        try
        {
            await using var job = TenantJobScope.Open(scope, tenant, AuditEndpoint);
            await work(job.ServiceProvider.GetRequiredService<ITherapySettingsRepository>());
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not {What}", what);
        }
    }
}
