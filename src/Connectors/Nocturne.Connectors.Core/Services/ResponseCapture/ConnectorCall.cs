using System.Reflection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;

namespace Nocturne.Connectors.Core.Services.ResponseCapture;

/// <summary>
/// The tenant and connector the current async flow syncs for, which <see cref="ResponseCaptureHandler"/>
/// reads to decide whether a response is captured.
/// </summary>
/// <remarks>
/// Ambient because the handler has no other way to learn it: IHttpClientFactory builds a client's
/// handler chain in a scope of its own and shares it between every tenant's requests, so the handler
/// never sees the scope of the sync it serves. It is entered around a sync only, by
/// <c>ConnectorBackgroundService</c> and <see cref="ConnectorSyncExecutor{TService,TConfig}"/>, the two
/// places every sync passes through with its tenant and configuration in hand, and left by disposing
/// what <see cref="Enter"/> returns. Nothing but the capture reads it.
/// </remarks>
public sealed class ConnectorCall
{
    private static readonly AsyncLocal<ConnectorCall?> Ambient = new();

    /// <summary>
    /// The configuration properties whose values name the upstream account, redacted wherever they
    /// appear in a capture.
    /// </summary>
    private static readonly ConnectorPropertyKey[] AccountKeys =
    [
        ConnectorPropertyKey.Username,
        ConnectorPropertyKey.Email,
        ConnectorPropertyKey.PatientUsername,
        ConnectorPropertyKey.PatientId,
    ];

    private ConnectorCall(Guid tenantId, string connectorId, IReadOnlyList<string> accountValues)
    {
        TenantId = tenantId;
        ConnectorId = connectorId;
        AccountValues = accountValues;
    }

    public Guid TenantId { get; }

    public string ConnectorId { get; }

    /// <summary>
    /// The account's user name, email and patient id and every secret the configuration holds, as
    /// the tenant stored them, and the path, query and query values of each address it holds.
    /// </summary>
    /// <remarks>
    /// An address's path and query can be its credential (a Nightscout behind a proxy that admits only a
    /// secret prefix or a key; see <c>NightscoutAddress</c>), and every request repeats them.
    /// </remarks>
    public IReadOnlyList<string> AccountValues { get; }

    /// <summary>The call the current flow is in, or <c>null</c> outside a sync.</summary>
    public static ConnectorCall? Current => Ambient.Value;

    /// <summary>
    /// Marks the current flow as a sync of the connector <paramref name="configuration"/> registers,
    /// for <paramref name="tenantId"/>, until the returned scope is disposed. A configuration with no
    /// registration, or no tenant, marks nothing.
    /// </summary>
    public static IDisposable Enter(Guid tenantId, BaseConnectorConfiguration configuration)
    {
        var registration = ConnectorRegistrationAttribute.Find(configuration.GetType());
        if (registration is null || tenantId == Guid.Empty)
            return new Exit(Ambient.Value);

        var previous = Ambient.Value;
        Ambient.Value = new ConnectorCall(tenantId, registration.ConnectorId, AccountValuesOf(configuration));
        return new Exit(previous);
    }

    private static string[] AccountValuesOf(BaseConnectorConfiguration configuration) =>
    [
        .. configuration.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string))
            .SelectMany(p => p.GetCustomAttribute<ConnectorPropertyAttribute>() is { } property
                && p.GetValue(configuration) is string value
                    ? ValuesOf(property, value)
                    : [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal),
    ];

    /// <summary>
    /// The shortest query value of an address that is taken as an account value: shorter ones are
    /// settings (<c>units=mmol</c>, <c>debug=true</c>) that would be masked across the whole capture.
    /// </summary>
    private const int MinimumQueryValueLength = 6;

    private static IEnumerable<string> ValuesOf(ConnectorPropertyAttribute property, string value)
    {
        if (property.Secret || AccountKeys.Contains(property.Key))
            return [value];

        if (property.Format != "uri" || !Uri.TryCreate(value, UriKind.Absolute, out var address))
            return [];

        var query = address.Query.TrimStart('?');
        return
        [
            address.AbsolutePath.TrimEnd('/'),
            query,
            .. query.Split('&')
                .Select(field => Uri.UnescapeDataString(field[(field.IndexOf('=') + 1)..]))
                .Where(field => field.Length >= MinimumQueryValueLength),
        ];
    }

    private sealed class Exit(ConnectorCall? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
