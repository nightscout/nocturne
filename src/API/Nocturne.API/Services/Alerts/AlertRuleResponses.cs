using System.Text.Json;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The wire shape of a stored alert rule's parts, read by the rule editor and the setup hub.
/// </summary>
internal static class AlertRuleResponses
{
    public static AlertRuleChannelResponse Channel(AlertRuleChannelSnapshot c) => new()
    {
        Id = c.Id,
        ChannelType = c.ChannelType,
        Destination = c.Destination,
        DestinationLabel = c.DestinationLabel,
        SortOrder = c.SortOrder,
        FromLevel = c.FromLevel,
        SendsFollowUps = c.SendsFollowUps,
        Metadata = c.Metadata is null ? null : Json(c.Metadata),
        HasSecret = c.Secret is not null,
    };

    /// <summary>
    /// The channel for a caller who may edit alert rules, or without its address for one who may only
    /// read them. A destination can be enough to send to the receiver or to reach a person, so a
    /// reader gets none, for any channel type. The API stores whatever metadata a client sends with a
    /// channel, so of that a reader gets only the known capabilities of a device channel. The label is
    /// sent as it is typed.
    /// </summary>
    /// <param name="c">The stored channel.</param>
    /// <param name="mayEdit">Whether the caller holds <c>alerts.readwrite</c>.</param>
    /// <param name="callerId">The caller, or null when it is no person.</param>
    /// <param name="sameDestination"><see cref="SameDestinationIds"/> over the tenant's channels.</param>
    public static AlertRuleChannelResponse ChannelFor(
        AlertRuleChannelSnapshot c,
        bool mayEdit,
        Guid? callerId,
        IReadOnlyDictionary<(ChannelType, string), Guid> sameDestination)
    {
        var response = Channel(c);
        if (mayEdit)
            return response;

        response.Destination = null;
        if (ChannelDestinations.RoutesToMember(c.ChannelType))
            response.GoesToCaller = callerId is { } caller && Guid.TryParse(c.Destination, out var member) && member == caller;
        response.SameDestinationId = sameDestination[ChannelDestinations.Key(c.ChannelType, c.Destination)];
        response.Metadata = c.ChannelType == ChannelType.DeviceAction
            ? new { capabilities = DeviceCapabilities.ParseRequestedCapabilities(c.Metadata).Where(DeviceCapabilities.IsKnown).ToArray() }
            : null;
        return response;
    }

    /// <summary>
    /// One channel id for each type and destination among <paramref name="channels"/>: the lowest, so
    /// that two responses over the same channels agree.
    /// </summary>
    public static IReadOnlyDictionary<(ChannelType, string), Guid> SameDestinationIds(
        IEnumerable<AlertRuleChannelSnapshot> channels) =>
        channels
            .GroupBy(c => ChannelDestinations.Key(c.ChannelType, c.Destination), c => c.Id)
            .ToDictionary(g => g.Key, g => g.Min());

    /// <summary>A stored JSON tree as an object that serialises back to the same JSON; an empty object when it is not JSON.</summary>
    public static object Json(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return new { };
        }
    }
}
