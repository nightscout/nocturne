using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>Why an action behind <see cref="RequireInteractiveSessionAttribute"/> admits a remote person's session.</summary>
public enum RemoteSessionOpening
{
    /// <summary>
    /// Claiming a chat link on the site the person follows. Alerts are not sent between servers, so a
    /// follower from another server adds their own destination here, as a member of this one does.
    /// The link is no way to sign in: it names a chat account for the membership and mints no
    /// credential, and every delivery and every bot command through it reads again that the
    /// membership is live and its account active.
    /// </summary>
    ChatLinkClaim,
}

/// <summary>
/// Opens one action behind <see cref="RequireInteractiveSessionAttribute"/> to a remote person's
/// session (<see cref="AuthType.RemoteSession"/>).
/// </summary>
/// <remarks>
/// The refusal stays the rule: an action is open only while it carries this, and
/// <c>RemoteSessionRefusalTests</c> lists every action that does.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OpenToRemoteSessionAttribute(RemoteSessionOpening opening) : Attribute
{
    public RemoteSessionOpening Opening { get; } = opening;
}
