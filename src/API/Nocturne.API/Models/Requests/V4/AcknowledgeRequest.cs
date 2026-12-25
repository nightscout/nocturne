using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Models.Requests.V4;

public class AcknowledgeRequest
{
    /// <summary>
    /// Who acknowledged. Used only when the credential names no person: the server otherwise records the
    /// signed-in member.
    /// </summary>
    public string? AcknowledgedBy { get; set; }

    /// <summary>
    /// The name of the app that sends the acknowledgement. It is kept beside the person, so that another
    /// app can tell an answer it must follow from one it must not.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// When the person gave the acknowledgement, if it is sent later, for example after a time offline. Leave
    /// it out when you send the acknowledgement at once. A time in the future, or before the alert opened, is
    /// not kept, and an acknowledgement of one alert still applies. An acknowledgement of all alerts leaves
    /// alone each alert that opened after this time. If a long gap in the data ended an earlier acknowledgement
    /// or mute of an alert after this time, the alert needs a new answer: this one does not apply, for one
    /// alert or for all. Without a time, it applies to every open alert.
    /// </summary>
    public DateTimeOffset? GivenAt { get; set; }

    internal AcknowledgementOrigin Origin() => new(App, GivenAt?.UtcDateTime);
}
