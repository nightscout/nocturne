using Nocturne.Core.Models.LiveActivities;

namespace Nocturne.Core.Contracts.AppPush;

/// <summary>What a push token refreshes, as stored. The store takes any kind; the API takes those named here.</summary>
public static class AppPushTokenKinds
{
    public const string Widget = "widget";

    /// <summary>
    /// Changes the Live Activity that runs on the phone. A push to it holds a reading, so a token of this kind or of
    /// <see cref="LiveActivityStart"/> is stored only while the person has turned the Live Activity on: the row is their
    /// consent. An install has one of each kind.
    /// </summary>
    public const string LiveActivityUpdate = "liveActivityUpdate";

    /// <summary>Starts a Live Activity on the phone.</summary>
    public const string LiveActivityStart = "liveActivityStart";

    public static readonly IReadOnlyList<string> LiveActivity = [LiveActivityUpdate, LiveActivityStart];

    public static bool IsLiveActivity(string kind) => LiveActivity.Contains(kind, StringComparer.Ordinal);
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

    /// <summary>
    /// For <see cref="AppPushTokenKinds.LiveActivityUpdate"/>: when the activity started. Without it, it starts now.
    /// </summary>
    public DateTime? ActivityStartedAt { get; init; }
}

/// <summary>A stored push token without the token itself.</summary>
public sealed record AppPushTokenRecord(
    Guid Id, string Kind, string InstallId, string AppId, string Environment, DateTime CreatedAt, DateTime LastRegisteredAt);

/// <summary>
/// A push token with where it goes and what access it stands on. A class and not a record, whose text would hold the token.
/// </summary>
public sealed class AppPushTarget
{
    public required Guid Id { get; init; }
    public required AppPushOwner Owner { get; init; }
    public required string Kind { get; init; }
    public required string InstallId { get; init; }
    public required string Token { get; init; }
    public required string Environment { get; init; }
    public required string AppId { get; init; }

    /// <summary>The time of the newest reading a push was sent for, or null when none was.</summary>
    public required DateTime? LastPushedReadingAt { get; init; }

    /// <summary>When the last push was claimed, or null when none was.</summary>
    public required DateTime? LastPushAt { get; init; }

    /// <summary>What became of that push. Kept for the kinds of a Live Activity only.</summary>
    public required LiveActivityAnswer LastPushAnswer { get; init; }

    public required DateTime CreatedAt { get; init; }

    /// <summary>With <see cref="AppPushTokenKinds.LiveActivityUpdate"/>: when the activity started.</summary>
    public required DateTime? ActivityStartedAt { get; init; }

    /// <summary>With <see cref="AppPushTokenKinds.LiveActivityStart"/>, as the next two: <see cref="LiveActivityState.UnansweredStarts"/>.</summary>
    public required int UnansweredStarts { get; init; }

    /// <summary>When the person swiped the activity away. Null when they did not, or a token was registered since.</summary>
    public required DateTime? DismissedAt { get; init; }

    /// <summary>
    /// When a registration last showed that the app is about to start an activity itself: it ended a dismissal or answered
    /// a start, or the start token came with no activity running. Null when none did.
    /// </summary>
    public required DateTime? TurnedOnAt { get; init; }

    /// <summary>What the person let the app do, which their membership can bound further.</summary>
    public required IReadOnlyList<string> GrantScopes { get; init; }
}

/// <summary>The access token that a registration came with.</summary>
/// <param name="JwtId">Its <c>jti</c>.</param>
/// <param name="IssuedAt">When it was issued, in whole seconds.</param>
public sealed record AppPushSignIn(string? JwtId, DateTimeOffset IssuedAt);

/// <summary>What a registration came to.</summary>
public enum AppPushTokenOutcome
{
    Registered,

    /// <summary>The owner has no registration of the kind under the id it named.</summary>
    NotFound,

    /// <summary>The grant holds the most tokens of the kind already.</summary>
    LimitReached,

    /// <summary>
    /// The grant is not a connected app's of this person, or it ended, or the app is signed out everywhere, or it signed
    /// out on a phone after the access token was issued. An app that is still signed in gets a new one and tries again.
    /// </summary>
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
    /// <paramref name="replaces"/>, of the same kind. One of a Live Activity shows that its app is there, so it ends a
    /// dismissal and sets <see cref="AppPushTarget.UnansweredStarts"/> back.
    /// </summary>
    /// <param name="owner">The caller.</param>
    /// <param name="signIn">What the caller came with.</param>
    /// <param name="write">The token.</param>
    /// <param name="replaces">The id of the registration to replace, or null.</param>
    /// <param name="maxPerKind">The most tokens of one kind the grant may hold, which also holds with registrations at once.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)> RegisterAsync(
        AppPushOwner owner, AppPushSignIn signIn, AppPushTokenWrite write, Guid? replaces, int maxPerKind, CancellationToken ct = default);

    /// <summary>
    /// The tokens of <paramref name="kinds"/> last registered after <paramref name="registeredAfter"/> whose app is signed in
    /// at <paramref name="now"/>, on a site that is active. Empty on any other site. It does not ask whether the person may
    /// still read, which their membership says.
    /// </summary>
    Task<IReadOnlyList<AppPushTarget>> GetOfSignedInAppsAsync(
        IReadOnlyCollection<string> kinds, DateTime registeredAfter, DateTime now, CancellationToken ct = default);

    /// <summary>
    /// Claims a push to <paramref name="target"/> for the reading of <paramref name="readingAt"/>, in one statement, so that
    /// of any number of callers at once one gets it. The caller decided from <paramref name="target"/> that a push is due.
    /// False when that is not what the row says any more: another push was claimed since, the person swiped the activity
    /// away or opened the app, or it now holds another token, environment or app, or is gone. A claimed start counts as
    /// unanswered until its answer or a registration says otherwise.
    /// </summary>
    Task<bool> ClaimPushAsync(AppPushTarget target, DateTime readingAt, DateTime now, CancellationToken ct = default);

    /// <summary>
    /// Keeps what became of the push that was claimed at <paramref name="claimedAt"/>. A start that Apple did not take is no
    /// longer counted. Nothing changes when the row holds another claim or another token by now.
    /// </summary>
    Task RecordAnswerAsync(AppPushTarget target, DateTime claimedAt, LiveActivityAnswer answer, CancellationToken ct = default);

    /// <summary>
    /// Undoes the claim that <see cref="ClaimPushAsync"/> made at <paramref name="claimedAt"/>, for a push that certainly
    /// did not go out. Nothing changes when the row holds another claim or another token by now.
    /// </summary>
    Task GiveBackPushAsync(AppPushTarget target, DateTime readingAt, DateTime claimedAt, CancellationToken ct = default);

    /// <summary>
    /// Deletes the token of <paramref name="target"/>, which Apple calls dead since <paramref name="deadSince"/>. One that
    /// its app registered again after that stays, unless it is that of an activity, which does not come back. One that was
    /// replaced stays too.
    /// </summary>
    /// <param name="target">The dead token.</param>
    /// <param name="deadSince">Apple's time, or that of the claim when Apple gave none.</param>
    /// <param name="dismissed">
    /// When the person swiped the activity of <paramref name="target"/> away: the start token of the install, as it was read
    /// for that decision. It keeps the dismissal, unless a start was sent or the app registered the start token since.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    Task<bool> RemoveDeadAsync(
        AppPushTarget target, DateTime deadSince, AppPushTarget? dismissed = null, CancellationToken ct = default);

    /// <summary>Deletes the tokens that were last registered at or before <paramref name="cutoff"/>, and returns how many.</summary>
    Task<int> RemoveUnusedAsync(DateTime cutoff, CancellationToken ct = default);

    /// <summary>Deletes the owner's registration <paramref name="id"/>. False when it has none of that id.</summary>
    Task<bool> RemoveAsync(AppPushOwner owner, Guid id, CancellationToken ct = default);

    /// <summary>
    /// Deletes the owner's Live Activity tokens of <paramref name="installId"/>. A push that is not claimed by then is not
    /// sent, also by a job that read the tokens before.
    /// </summary>
    Task RemoveLiveActivityAsync(AppPushOwner owner, string installId, CancellationToken ct = default);
}
