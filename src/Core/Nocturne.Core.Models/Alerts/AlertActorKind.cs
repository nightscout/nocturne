using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// Who did something to an alarm (saw it, snoozed it, acknowledged it), by the kind of access they had.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertActorKind>))]
public enum AlertActorKind
{
    /// <summary>A tenant member, named by their subject.</summary>
    [EnumMember(Value = "member"), JsonStringEnumMemberName("member")]
    Member,

    /// <summary>A guest link session, named by its grant and the label it was given.</summary>
    [EnumMember(Value = "guest"), JsonStringEnumMemberName("guest")]
    Guest,

    /// <summary>The tenant's public share link.</summary>
    [EnumMember(Value = "public_link"), JsonStringEnumMemberName("public_link")]
    PublicLink,

    /// <summary>A clock face, named by the face, for anyone at the screen showing it.</summary>
    [EnumMember(Value = "clock"), JsonStringEnumMemberName("clock")]
    Clock,

    /// <summary>
    /// An alert screen, such as a TV, named by the device's label, for anyone in the room. Only read from the
    /// screen's own record, never stored as an actor.
    /// </summary>
    [EnumMember(Value = "screen"), JsonStringEnumMemberName("screen")]
    Screen,

    /// <summary>A credential that acts for no member, such as an app's token, named by its grant.</summary>
    [EnumMember(Value = "app"), JsonStringEnumMemberName("app")]
    App,

    /// <summary>
    /// A credential with no grant and no member, such as the instance key, named by its fingerprint.
    /// </summary>
    [EnumMember(Value = "credential"), JsonStringEnumMemberName("credential")]
    Credential,

    /// <summary>
    /// A Nightscout client connected through the Socket.IO bridge whose credential names no member
    /// and no app, such as one holding a legacy access token.
    /// </summary>
    [EnumMember(Value = "nightscout_client"), JsonStringEnumMemberName("nightscout_client")]
    NightscoutClient,

    /// <summary>Nocturne itself: a background job such as the smart snooze or an automatic acknowledgement.</summary>
    [EnumMember(Value = "system"), JsonStringEnumMemberName("system")]
    System,
}

/// <summary>
/// Who did something to an alarm. <see cref="Label"/> is kept as it was then; a member is named from
/// their subject when read.
/// </summary>
/// <param name="Kind">The kind of access the actor had.</param>
/// <param name="Id">
/// The member's subject, the guest link's or app's grant, the Public subject, the clock face or the alert screen's device, by
/// <paramref name="Kind"/>; null for a credential, a Nightscout client or the system.
/// </param>
/// <param name="Label">The guest link's label, the clock face's or alert screen's name, the credential's fingerprint or the job's name.</param>
/// <param name="GrantId">For a member, the grant they acted through (an app's token); null for a session.</param>
public sealed record AlertActor(AlertActorKind Kind, Guid? Id, string? Label = null, Guid? GrantId = null)
{
    /// <summary>Nocturne itself, named by the job that acted.</summary>
    public static AlertActor System(string? job = null) => new(AlertActorKind.System, null, job);
}
