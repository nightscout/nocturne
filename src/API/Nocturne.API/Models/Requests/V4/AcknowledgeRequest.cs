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
    /// it out when you send the acknowledgement at once. If a long gap in the data ended an earlier
    /// acknowledgement or mute of an alert after this time, this acknowledgement does not apply to that alert,
    /// which needs a new answer. An acknowledgement of all alerts also leaves alone each alert that opened after
    /// this time. For an acknowledgement of one alert, a time before the alert opened counts as no time, and so
    /// does a time in the future for any acknowledgement. Without a time, it applies to every open alert.
    /// </summary>
    public DateTimeOffset? GivenAt { get; set; }

    internal AcknowledgementOrigin Origin() => new(App, GivenAt?.UtcDateTime);
}
