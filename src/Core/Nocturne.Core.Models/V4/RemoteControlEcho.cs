using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// What a <see cref="RemoteControlRegistration"/> served on the profile document, as
/// <see cref="ProfileUploaderFields.EchoOf"/> fingerprints it: one hash of its remote-control fields, and one of each
/// of its extra fields. A document saved back after that registration was replaced or deleted is told from an upload
/// by these (<see cref="ProfileUploaderFields.Keep"/>), and they hold no token a command could be sent with.
/// </summary>
/// <param name="Fields">The SHA-256 of the remote-control fields as served, in a canonical JSON form.</param>
/// <param name="ExtraFields">The SHA-256 of each extra field as served, key and value.</param>
/// <param name="DataSource">The registration's data source, whose purge forgets it.</param>
public sealed record RemoteControlEcho(
    [property: JsonPropertyName("fields")] string Fields,
    [property: JsonPropertyName("extraFields")] IReadOnlyList<string> ExtraFields,
    [property: JsonPropertyName("dataSource")] string? DataSource = null);
