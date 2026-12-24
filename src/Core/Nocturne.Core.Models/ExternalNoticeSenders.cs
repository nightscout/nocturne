using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>Who sends a notice from outside Nocturne.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExternalNoticeSenderKind>))]
public enum ExternalNoticeSenderKind
{
    /// <summary>The operator of the server.</summary>
    [EnumMember(Value = "operator"), JsonStringEnumMemberName("operator")]
    Operator,

    /// <summary>A connected app that can send notices.</summary>
    [EnumMember(Value = "app"), JsonStringEnumMemberName("app")]
    App,
}

/// <summary>A sender whose notices can reach the calling member, and whether they receive them.</summary>
/// <param name="SenderId">The sender's identifier among those of its kind.</param>
/// <param name="Name">The name its notices show.</param>
/// <param name="Muted">Whether the member receives none of its notices.</param>
public sealed record ExternalNoticeSenderSetting(
    [property: Required] ExternalNoticeSenderKind Kind,
    [property: Required] string SenderId,
    [property: Required] string Name,
    [property: Required] bool Muted);

/// <summary>Mutes a sender for the calling member, or ends the mute.</summary>
public sealed record SetExternalNoticeSenderRequest(
    [property: Required] ExternalNoticeSenderKind Kind,
    [property: Required] string SenderId,
    [property: Required] bool Muted);
