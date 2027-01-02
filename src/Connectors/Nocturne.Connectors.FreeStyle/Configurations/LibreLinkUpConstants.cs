using System.Reflection;
using Nocturne.Connectors.Core.Extensions;

namespace Nocturne.Connectors.FreeStyle.Configurations;

/// <summary>
///     Constants specific to LibreLinkUp/FreeStyle connector
/// </summary>
public static class LibreLinkUpConstants
{
    /// <summary>
    ///     How near a stored reading a past one of the graph is left out. The newest reading and the graph hold the same
    ///     sensor at different times, so most points of the graph lie beside a reading stored when it was the newest.
    /// </summary>
    public static readonly TimeSpan SameReadingWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     The server of each region that <see cref="LibreLinkUpConnectorConfiguration.Region"/> offers, which is
    ///     the one list of regions.
    /// </summary>
    public static Dictionary<string, string> ServerMapping { get; } =
        typeof(LibreLinkUpConnectorConfiguration)
            .GetProperty(nameof(LibreLinkUpConnectorConfiguration.Region))!
            .GetCustomAttribute<ConnectorPropertyAttribute>()!
            .AllowedValues!
            .ToDictionary(region => region, ServerOf);

    /// <summary>
    ///     The host of a region's server
    /// </summary>
    public static string ServerOf(string region) => $"api-{region.ToLowerInvariant()}.libreview.io";

    /// <summary>
    ///     API endpoints for LibreLinkUp
    /// </summary>
    public static class ApiPaths
    {
        public const string Login = "/llu/auth/login";
        public const string Connections = "/llu/connections";
        public const string GraphData = "/llu/connections/{0}/graph";
    }

    /// <summary>
    ///     The <c>status</c> LibreLinkUp's login answers a refused credential with. The refusal
    ///     arrives as HTTP 200 (<c>{"status":2,"error":{"message":"notAuthenticated"}}</c>), so the
    ///     status line alone reads as a malformed success.
    /// </summary>
    public const int RejectedCredentialStatus = 2;

    /// <summary>
    ///     The <c>status</c> LibreLinkUp's login answers with, as HTTP 200, when the account must act
    ///     in the LibreLinkUp app first — accept new terms of use or a privacy policy
    ///     (<c>{"status":4,"data":{"step":{"type":"tou",...}}}</c>). No retry clears it; only the
    ///     account holder can, like <see cref="RejectedCredentialStatus"/>.
    /// </summary>
    public const int AccountActionRequiredStatus = 4;

    /// <summary>
    ///     Configuration specific to LibreLinkUp
    /// </summary>
    public static class Configuration
    {
        public const string DefaultRegion = "EU";
        public const string DeviceIdentifier = "libre-connector";
        public const string EntryType = "sgv";
    }
}