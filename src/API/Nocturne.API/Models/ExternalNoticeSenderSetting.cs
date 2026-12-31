using System.ComponentModel.DataAnnotations;
using Nocturne.API.Services.Notifications.External;

namespace Nocturne.API.Models;

/// <summary>
/// A sender outside Nocturne whose notices can reach the calling member, and whether they get them.
/// <paramref name="SenderId"/> identifies it among those of its kind (<see cref="ExternalNotificationSender.MuteId"/>),
/// <paramref name="Name"/> is what its notices show, and <paramref name="Muted"/> says that the member muted it.
/// <paramref name="RemindsInSpiteOfAMute"/> says that its reminders reach the member also then, as the operator's reach an owner.
/// </summary>
public sealed record ExternalNoticeSenderSetting(
    [property: Required] ExternalSenderKind Kind,
    [property: Required] string SenderId,
    [property: Required] string Name,
    [property: Required] bool Muted,
    [property: Required] bool RemindsInSpiteOfAMute);
