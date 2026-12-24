using Nocturne.API.Authorization;
using Nocturne.API.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Connectors;

public interface ILatestRecordsService
{
    /// <summary>
    /// What the source <paramref name="sourceKey"/> names sent last, or null when it names no connection.
    /// </summary>
    /// <param name="sourceKey">A <see cref="RecordOwner.Key"/>, which is the id of a listed connection.</param>
    /// <param name="grantedScopes">The caller's scopes, which decide the record types and the rejected uploads.</param>
    /// <param name="historyClamped">Whether the caller reads only the last 24 hours.</param>
    /// <param name="ct">Stops the read.</param>
    Task<LatestRecords?> GetAsync(
        string sourceKey, IReadOnlySet<string> grantedScopes, bool historyClamped, CancellationToken ct = default);
}

/// <inheritdoc cref="ILatestRecordsService"/>
/// <remarks>A record belongs to the source that the connections list counts it under (<see cref="ConnectionKeys"/>).</remarks>
public sealed class LatestRecordsService(
    ISourceOwnedDataReader sourceData,
    IOAuthGrantRepository grants,
    IRejectedUploadStore rejectedUploads,
    TimeProvider time) : ILatestRecordsService
{
    internal const int LimitPerType = 20;

    /// <summary>The source of an upload that names none, so it matches every app (<see cref="RejectedUpload.Origin"/>).</summary>
    private const string AnyUpload = "api";

    /// <inheritdoc/>
    public async Task<LatestRecords?> GetAsync(
        string sourceKey, IReadOnlySet<string> grantedScopes, bool historyClamped, CancellationToken ct = default)
    {
        if (await FindAsync(sourceKey, ct) is not { } source)
            return null;

        var readable = RecordReadScopes.ReadableBy(grantedScopes);
        var arrivals = await sourceData.LatestArrivalsAsync(
            source.Origin, readable, time.GetUtcNow().UtcDateTime.AddDays(-DataSourceService.DiscoveryWindowDays),
            LimitPerType, ct);

        return new LatestRecords
        {
            Name = source.Name,
            Kind = source.Kind,
            Types =
            [
                .. arrivals.Select(a => new LatestRecordsOfType
                {
                    Type = RecordReadScopes.Types[a.Model],
                    Records = [.. a.Records.Select(ToLatest)],
                }),
            ],
            LimitPerType = LimitPerType,
            WindowDays = DataSourceService.DiscoveryWindowDays,
            TypesWithheld = !RecordReadScopes.IsEverything(readable),
            LimitedTo24Hours = historyClamped,
            // The rejected uploads answer the same two tests; see RejectedUploadsController.
            RejectedUploads = !historyClamped && Scope.Satisfies(grantedScopes, Scope.TenantSettings)
                ? await rejectedUploads.CountNamingAsync(NamesOf(source, arrivals), ct)
                : null,
        };
    }

    private sealed record Source(RecordOrigin Origin, string? Name, DataSourceKind? Kind, bool IsConnector);

    private async Task<Source?> FindAsync(string sourceKey, CancellationToken ct)
    {
        var separator = sourceKey.IndexOf(':');
        if (separator < 0 || separator == sourceKey.Length - 1)
            return null;

        var id = sourceKey[(separator + 1)..];
        switch (sourceKey[..separator])
        {
            case "app" or "token":
                var credentials = await CredentialsAsync(sourceKey, id, ct);
                return credentials.Count == 0
                    ? null
                    : new Source(
                        new RecordOrigin.Credentials([.. credentials.Select(g => g.Id)]),
                        ConnectionKeys.NameOf(credentials[0]), null, IsConnector: false);
            case "connector":
                return ConnectorMetadataService.GetByConnectorId(id) is { DataSourceId.Length: > 0 } connector
                    ? new Source(new RecordOrigin.Handle(connector.DataSourceId), connector.DisplayName, null, IsConnector: true)
                    : null;
            case "source":
                var described = DataSourceService.DescribeStream(id, null, new HashSet<string>());
                return new Source(new RecordOrigin.Handle(id), described.Name, described.Kind, IsConnector: false);
            default:
                return null;
        }
    }

    /// <summary>Every credential of the connection, newest first, revoked ones too: their records stay.</summary>
    private async Task<IReadOnlyList<OAuthGrantRecord>> CredentialsAsync(string key, string id, CancellationToken ct)
    {
        var found = new List<OAuthGrantRecord>();
        if (Guid.TryParse(id, out var guid) && await grants.GetAsync(guid, ct) is { } grant)
            found.Add(grant);
        if (found.Count == 0)
            found.AddRange(await grants.ListAppGrantsOfClientsAsync(guid == Guid.Empty ? [] : [guid], [id], ct));

        return [.. found.Where(g => ConnectionKeys.NamesConnection(g) && ConnectionKeys.Of(g) == key)];
    }

    /// <summary>
    /// The names a rejected upload of the source can carry. A connector's carries its data source. An app's upload
    /// carries what the app calls itself and its device, which its stored records show.
    /// </summary>
    private static HashSet<string> NamesOf(Source source, IReadOnlyList<ArrivedRecords> arrivals)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (source.Origin is RecordOrigin.Handle handle)
            names.Add(handle.Key);
        if (source.IsConnector)
            return names;

        if (source.Name is { } name)
            names.Add(name);
        foreach (var record in arrivals.SelectMany(a => a.Records).Select(r => r.Record).OfType<IV4Record>())
            names.UnionWith(new[] { record.DataSource, record.App, record.Device }.OfType<string>());

        names.RemoveWhere(n => n.Length == 0
            || string.Equals(n, AnyUpload, StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "unknown", StringComparison.OrdinalIgnoreCase));
        return names;
    }

    private static LatestRecord ToLatest(ArrivedRecord record) => new()
    {
        Id = record.Id,
        Mills = record.EventTime.ToMills(),
        ReceivedMills = record.ArrivedAt.ToMills(),
        HiddenBy = record.HiddenBy,
        Record = record.Record,
    };
}
