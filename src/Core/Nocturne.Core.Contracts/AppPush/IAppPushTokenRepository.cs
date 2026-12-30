namespace Nocturne.Core.Contracts.AppPush;

/// <summary>What a push token refreshes, as stored. The store takes any kind; the API takes those named here.</summary>
public static class AppPushTokenKinds
{
    public const string Widget = "widget";
}

/// <summary>The person and the grant a caller acts under. A caller reaches only the tokens of both.</summary>
public readonly record struct AppPushOwner(Guid SubjectId, Guid GrantId);

/// <summary>A push token to store. A class and not a record, whose text would hold the token.</summary>
public sealed class AppPushTokenWrite
{
    public required string Kind { get; init; }
    public required string InstallId { get; init; }

    /// <summary>The token in hex, in either case.</summary>
    public required string Token { get; init; }

    public required string Environment { get; init; }
    public required string AppId { get; init; }
}

/// <summary>A stored push token without the token itself.</summary>
public sealed record AppPushTokenRecord(
    Guid Id, string Kind, string InstallId, string AppId, string Environment, DateTime CreatedAt, DateTime LastRegisteredAt);

/// <summary>What a registration came to.</summary>
public enum AppPushTokenOutcome
{
    Registered,

    /// <summary>The owner has no registration of the kind under the id it named.</summary>
    NotFound,

    /// <summary>The grant holds the most tokens of the kind already.</summary>
    LimitReached,

    /// <summary>The grant is not a connected app's of this person, or it ended.</summary>
    GrantEnded,
}

/// <summary>The push tokens apps registered on the current tenant.</summary>
/// <remarks>
/// A token of one kind belongs to the last grant that registered it. One that comes again under another grant is
/// deleted and inserted anew, so no id, time or install of the earlier owner passes to the new one.
/// </remarks>
public interface IAppPushTokenRepository
{
    /// <summary>The tokens of <paramref name="owner"/>, the last registered first.</summary>
    Task<IReadOnlyList<AppPushTokenRecord>> GetAsync(AppPushOwner owner, CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="write"/> under <paramref name="owner"/>, or puts it in the place of the owner's registration
    /// <paramref name="replaces"/>, of the same kind.
    /// </summary>
    /// <param name="owner">The caller.</param>
    /// <param name="write">The token.</param>
    /// <param name="replaces">The id of the registration to replace, or null.</param>
    /// <param name="maxPerKind">The most tokens of one kind the grant may hold, which also holds with registrations at once.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)> RegisterAsync(
        AppPushOwner owner, AppPushTokenWrite write, Guid? replaces, int maxPerKind, CancellationToken ct = default);

    /// <summary>Deletes the owner's registration <paramref name="id"/>. False when it has none of that id.</summary>
    Task<bool> RemoveAsync(AppPushOwner owner, Guid id, CancellationToken ct = default);
}
