using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The body the API posts to the web app's chat dispatch route for one chat delivery.
/// </summary>
public record ChatAlertDispatch
{
    /// <summary>The <c>alert_deliveries</c> row the bot records the outcome on.</summary>
    public required Guid DeliveryId { get; init; }

    public required ChannelType ChannelType { get; init; }

    /// <summary>The platform's id of the user or channel the alert is posted to.</summary>
    public required string Destination { get; init; }

    /// <summary>
    /// The slug of the tenant the alert belongs to. The route resolves the tenant from it and not
    /// from a forwarded host header, which the edge does not sanitise.
    /// </summary>
    public required string TenantSlug { get; init; }

    public required AlertPayload Payload { get; init; }

    /// <summary>
    /// On the dispatch and not the payload, which every channel of the alert shares.
    /// </summary>
    public required ChatAlertRecipient Recipient { get; init; }
}

/// <summary>
/// What the person a chat delivery goes to may change, so the card instructs only someone who can
/// follow the instruction.
/// </summary>
public record ChatAlertRecipient
{
    /// <summary>A group, or a destination no member of the tenant is linked to.</summary>
    public static readonly ChatAlertRecipient Unknown = new();

    /// <summary>Whether they hold <c>therapy.readwrite</c>.</summary>
    public bool CanSetTherapy { get; init; }

    /// <summary>Whether they hold <c>alerts.readwrite</c>, which every change to a rule needs.</summary>
    public bool CanChangeRule { get; init; }

    /// <summary>Whether they hold full access, which the guided setup pages need.</summary>
    public bool HasFullAccess { get; init; }

    /// <summary>
    /// On an <see cref="AlertPayloadKind.ForecastOff"/> notice for a setting only the therapy profile holds, to
    /// someone who can set therapy: where the profile in use comes from, and so where that setting is set. Null
    /// otherwise, and when it could not be read.
    /// </summary>
    public TherapySource? ProfileSource { get; init; }

    /// <summary>The app that sent the profile <see cref="ProfileSource"/> is about, when it says.</summary>
    public string? ProfileApp { get; init; }
}
