using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Contracts.SetupHub;

/// <summary>
/// One item on the setup hub. An implementation registered in DI is all the server needs to list
/// it; <see cref="SetupHubItemKey"/> gives it its place in the order.
/// </summary>
public interface ISetupHubItem
{
    SetupHubItemKey Key { get; }

    /// <summary>
    /// Whether to list the item for a tenant it has never been listed for. Once listed it stays
    /// listed, so this is asked at most until the first time it answers yes.
    /// </summary>
    Task<bool> IsOfferedAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>
    /// Whether what the item sets up already works, judged from the tenant's own data. A yes marks
    /// the item <see cref="SetupHubItemState.Done"/> for good, unless it is an
    /// <see cref="ILapsingSetupHubItem"/>.
    /// </summary>
    Task<bool> WorksAsync(CancellationToken ct);
}

/// <summary>
/// An item that is asked on every read whether it still works. Once done, it is shown open while it
/// has a problem and done again when it has none; the stored state stays done, so nothing has to be
/// set up again. Only for what a person relies on without looking, such as alerts.
/// </summary>
public interface ILapsingSetupHubItem : ISetupHubItem
{
    /// <summary>What keeps the item from working, or null when it works; <paramref name="wasDone"/> says that it is stored as done.</summary>
    Task<AlertsProblem?> ProblemAsync(bool wasDone, CancellationToken ct);

    async Task<bool> ISetupHubItem.WorksAsync(CancellationToken ct) => await ProblemAsync(wasDone: false, ct) is null;
}

/// <summary>
/// The therapy settings the current tenant lacks that turn a calculation off for it: insulin action
/// time and sensitivity while it has recorded insulin in the last <see cref="Window"/>, carb ratio and
/// absorption rate while it has recorded carbs in it, and targets as for sensitivity, where the server
/// makes the forecast. In <see cref="MissingTherapySetting"/> order.
/// </summary>
public interface ITherapySettingGapReader
{
    static readonly TimeSpan Window = TimeSpan.FromDays(30);

    Task<IReadOnlyList<TherapySettingGap>> ReadAsync(CancellationToken ct);
}

/// <summary>
/// The current tenant's setup hub. Every read settles each item against current data. The caller
/// decides only <see cref="SetupHubStatus.Handover"/>, which says whether they are the helper.
/// </summary>
public interface ISetupHubService
{
    Task<SetupHubStatus> GetAsync(Guid? callerId, CancellationToken ct);

    /// <summary>
    /// Marks a listed item <see cref="SetupHubItemState.NotForMe"/> or reopens it.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The item is not listed for this tenant.</exception>
    /// <exception cref="ConflictRefusedException">The item is stored as done, also while it is shown open (<see cref="ILapsingSetupHubItem"/>).</exception>
    Task<SetupHubStatus> SetStateAsync(Guid? callerId, SetupHubItemKey key, SetupHubItemState state, CancellationToken ct);

    /// <summary>
    /// Records that the owner saved the About step, so it is done even with every optional field
    /// left blank. Kept against the patient record's id, like a confirmed therapy profile.
    /// </summary>
    /// <exception cref="ConflictRefusedException">There is no patient record to confirm.</exception>
    Task<SetupHubStatus> ConfirmAboutAsync(Guid? callerId, CancellationToken ct);

    /// <summary>
    /// Hides the dashboard strip until the hub's revision moves on from <paramref name="revision"/>. It
    /// is not hidden while alerts are not sent (<see cref="AlertsProblem.NotSent"/>).
    /// </summary>
    Task<SetupHubStatus> DismissStripAsync(Guid? callerId, string revision, CancellationToken ct);
}
