using System.Text.Json;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The audit row for an operator's change to which servers this one deals with. Every such change
/// decides for every site on the server, so each leaves one, in <c>auth_audit_log</c> with no
/// tenant whichever host the operator called, under whoever made it.
/// </summary>
public static class PeerOperatorAudit
{
    /// <param name="audit">The log.</param>
    /// <param name="http">The request the operator made, for who they are and where they called from.</param>
    /// <param name="eventType">One of the peer events of <see cref="AuthAuditEventType"/>.</param>
    /// <param name="details">What was changed. Addresses and key ids only; a key id is public.</param>
    /// <param name="error">Why the change was refused, or null when it was made.</param>
    public static Task LogPeerChangeAsync(
        this IAuthAuditService audit,
        HttpContext http,
        string eventType,
        Dictionary<string, object?> details,
        string? error = null) =>
        audit.LogInstanceWideAsync(
            eventType,
            success: error is null,
            ipAddress: http.GetClientAddress(),
            userAgent: http.Request.Headers.UserAgent.ToString(),
            errorMessage: error,
            detailsJson: JsonSerializer.Serialize(
                new Dictionary<string, object?>(details) { [AuthAuditKind.Key] = AuthAuditKind.Global }),
            actor: AuthAuditActor.From(http.GetAuthContext()));
}
