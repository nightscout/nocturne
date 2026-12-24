using System.ComponentModel.DataAnnotations;
using Nocturne.API.Services.Notifications.External;

namespace Nocturne.API.Models;

/// <summary>A sender outside Nocturne whose notices can reach the calling member, and whether they get them.</summary>
/// <param name="SenderId">The sender's identifier among those of its kind (<see cref="ExternalNotificationSender.MuteId"/>).</param>
/// <param name="Name">The name its notices show.</param>
/// <param name="Muted">Whether the member gets none of its notices.</param>
public sealed record ExternalNoticeSenderSetting(
    [property: Required] ExternalSenderKind Kind,
    [property: Required] string SenderId,
    [property: Required] string Name,
    [property: Required] bool Muted);
