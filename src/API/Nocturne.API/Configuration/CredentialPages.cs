using System.Text.RegularExpressions;
using Nocturne.API.Services.Telemetry;

namespace Nocturne.API.Configuration;

/// <summary>
/// The pages of the web app whose address is itself a credential. The web server redacts them from its
/// own telemetry, and the API from the return address of a sign-in.
/// </summary>
public static partial class CredentialPages
{
    /// <summary>Each page's address, with the page's own parameter name at the credential.</summary>
    public static readonly IReadOnlyList<string> Addresses =
        ["/clock/config/{id}", "/clock/{id}", "/guest/{code}", "/wrapped-link/{token}"];

    public static readonly IReadOnlyList<CredentialRoute> Routes = CredentialRoute.WithExcepts(
        Addresses.Select(address => Parse(address.Split('/', StringSplitOptions.RemoveEmptyEntries))),
        [.. PageRouteIds.All.Select(id => Address(id).Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => segment.StartsWith('{') ? null : segment)
            .ToArray())]);

    /// <summary>
    /// The address of a page: its route id without the groups, and with <c>[name]</c>,
    /// <c>[[name]]</c> and <c>[name=matcher]</c> as <c>{name}</c>.
    /// </summary>
    public static string Address(string routeId) =>
        Parameter().Replace(Group().Replace(routeId, ""), "{$1}");

    private static CredentialRoute Parse(string[] segments) =>
        new(
            [.. segments.Select(segment => segment.StartsWith('{') ? null : segment)],
            [.. segments.Select(segment => segment.StartsWith('{') ? segment.Trim('{', '}') : null)]);

    [GeneratedRegex(@"/\([^)/]*\)")]
    private static partial Regex Group();

    [GeneratedRegex(@"\[{1,2}(?:\.\.\.)?(\w+)(?:=\w+)?\]{1,2}")]
    private static partial Regex Parameter();
}
