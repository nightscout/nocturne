using Nocturne.Core.Contracts.AppPush;

namespace Nocturne.API.Models;

/// <summary>A push token, as its app registers it.</summary>
/// <remarks>A class and not a record, whose text would hold the token.</remarks>
public sealed class AppPushTokenRequest
{
    /// <summary>
    /// What the token is for: <c>widget</c>, or for a Live Activity <c>liveActivityUpdate</c>, the token of the activity that
    /// runs, or <c>liveActivityStart</c>, the one that starts a new activity.
    /// </summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The app's own id of this install, 1 to 64 letters, digits, dots, hyphens or underscores. An install can register several widget tokens, and one of each Live Activity kind: a new one takes the place of the last.</summary>
    public string InstallId { get; set; } = string.Empty;

    /// <summary>The token Apple gave the app, in hex.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>The Apple push service the token is for: exactly <c>sandbox</c> or <c>production</c>.</summary>
    public string Environment { get; set; } = string.Empty;

    /// <summary>The bundle id of the app. The server accepts only the apps that its operator allowed.</summary>
    public string AppId { get; set; } = string.Empty;

    /// <summary>
    /// For the Live Activity kinds, and required there: true says that this person turned the Live Activity on, on this
    /// phone. Its pushes hold the glucose reading, which then goes through the push service and Apple. The server stores no
    /// such token without it.
    /// </summary>
    public bool LiveActivityTurnedOn { get; set; }

    /// <summary>
    /// For <c>liveActivityUpdate</c>, and required there: when the activity started, in Unix milliseconds. The server renews
    /// the activity from this time, and knows from it whether an activity that ended was swiped away.
    /// </summary>
    public long? ActivityStartedMills { get; set; }
}

/// <summary>The answer to a registration.</summary>
public sealed class AppPushTokenRegistration
{
    public required AppPushTokenRecord Registration { get; init; }

    /// <summary>
    /// Whether this server sends pushes to tokens of this kind. When false, the token is kept and no push comes, so the
    /// app refreshes by itself.
    /// </summary>
    public required bool CanSendPushes { get; init; }
}
