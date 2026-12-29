using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Extensions;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// The origins on a private network (<see cref="Nocturne.Infrastructure.Outbound.PrivateOrigins"/>) that a platform
/// administrator approved for a connector by naming them with a save, kept under <see cref="ConnectorVendorStateKeys.ApprovedAddresses"/>. What the
/// connector sends has the <see cref="Nocturne.Infrastructure.Outbound.PrivateAddressPermit"/> for them. The origins
/// are kept rather than a mark on the configuration, so a member who saves another address has no approval for it,
/// whatever is saved at the same time.
/// </summary>
internal static class ApprovedAddresses
{
    /// <summary>The problem code of a request that has to approve an address and does not.</summary>
    public const string NotApprovedCode = "private_address_not_approved";

    /// <summary>The refusal that names <paramref name="origins"/>, which the request has to approve.</summary>
    public static ObjectResult NotApproved(this ControllerBase controller, IReadOnlyCollection<string> origins, string whatToDo)
    {
        var refusal = controller.ProblemWithCode(
            NotApprovedCode,
            $"The connector uses an address on the private network of the server: {string.Join(", ", origins)}. {whatToDo}",
            StatusCodes.Status400BadRequest,
            "Bad Request");
        ((ProblemDetails)refusal.Value!).Extensions["origins"] = origins;
        return refusal;
    }

    /// <summary>What is stored for <paramref name="origins"/>.</summary>
    public static JsonNode ToStore(IReadOnlyCollection<string> origins) => JsonSerializer.SerializeToNode(origins)!;

    /// <summary>The origins of <paramref name="addresses"/>, without one that reads as no address.</summary>
    public static IEnumerable<string> Origins(IEnumerable<string> addresses) =>
        addresses
            .Select(address => ConnectorAddress.TryResolve(address, out var resolved) ? resolved.Origin : null)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The origins of <paramref name="addresses"/> that <paramref name="vendorStateJson"/> approves.</summary>
    public static IReadOnlyList<string> Among(string? vendorStateJson, IEnumerable<string> addresses)
    {
        if (string.IsNullOrEmpty(vendorStateJson))
            return [];

        var approved = Stored(vendorStateJson);
        return Origins(addresses).Where(approved.Contains).ToList();
    }

    private static HashSet<string> Stored(string vendorStateJson)
    {
        try
        {
            return JsonNode.Parse(vendorStateJson) is JsonObject state
                && state[ConnectorVendorStateKeys.ApprovedAddresses].Deserialize<string[]>() is { } origins
                    ? origins.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
