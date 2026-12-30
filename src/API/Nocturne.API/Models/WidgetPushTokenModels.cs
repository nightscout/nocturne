namespace Nocturne.API.Models;

/// <summary>The push token of a widget, as its app registers it.</summary>
/// <remarks>A class and not a record, whose text would hold the token.</remarks>
public sealed class WidgetPushTokenRequest
{
    /// <summary>The app's own id of this install, 1 to 64 letters, digits, dots, hyphens or underscores. An install can register several tokens.</summary>
    public string InstallId { get; set; } = string.Empty;

    /// <summary>The token Apple gave the widget, in hex.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>The Apple push service the token is for: exactly <c>sandbox</c> or <c>production</c>.</summary>
    public string Environment { get; set; } = string.Empty;

    /// <summary>The bundle id of the app. The server accepts only the apps that its operator allowed.</summary>
    public string AppId { get; set; } = string.Empty;
}

/// <summary>A registered widget push token. It never holds the token itself.</summary>
public sealed class WidgetPushTokenDto
{
    public Guid Id { get; init; }
    public string InstallId { get; init; } = string.Empty;
    public string AppId { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime LastRegisteredAt { get; init; }
}

/// <summary>The answer to a registration.</summary>
public sealed class WidgetPushTokenRegistration
{
    public required WidgetPushTokenDto Registration { get; init; }

    /// <summary>
    /// Whether this server sends widget pushes. When false, the token is kept and no push comes, so the app refreshes
    /// its widgets by itself.
    /// </summary>
    public required bool CanSendPushes { get; init; }
}
