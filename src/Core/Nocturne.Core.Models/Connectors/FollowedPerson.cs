using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>A person an account can see, as its source lists them.</summary>
/// <param name="Id">The id the source reads the person's data by.</param>
/// <param name="Name">What the source calls the person, where it says so.</param>
public sealed record ListedPerson(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name);

/// <summary>
/// The person whose data a connector stores, kept between its runs. An account can come to list somebody else
/// alone, and a site holds the data of one person, so a run then stores nothing until a person of the site says
/// that the other one is right.
/// </summary>
/// <param name="Person">The person whose data the site holds.</param>
/// <param name="Other">The person the account lists now, while nobody has said that they are right.</param>
public sealed record FollowedPerson(
    [property: JsonPropertyName("person")] ListedPerson Person,
    [property: JsonPropertyName("other")] ListedPerson? Other)
{
    /// <summary>The key a connector keeps its <see cref="FollowedPerson"/> under in its vendor state.</summary>
    public const string VendorStateKey = "followedPerson";

    /// <summary>What is stored under <see cref="VendorStateKey"/>, or null when nothing is or it cannot be read.</summary>
    public static FollowedPerson? FromStored(JsonNode? stored)
    {
        try { return stored?.Deserialize<FollowedPerson>() is { Person.Id.Length: > 0 } followed ? followed : null; }
        catch (JsonException) { return null; }
    }
}
