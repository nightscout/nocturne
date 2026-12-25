using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>One session with an account, and what each of its windows is read with.</summary>
public sealed class GlookoXtReader : IAsyncDisposable
{
    /// <summary>
    ///     The device catalogue is the same for every patient and changes when Glooko adds a
    ///     product, so one copy per process, refreshed daily, serves every tenant's sync.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyDictionary<long, string> Names)> ProductCatalogue = new();
    private static readonly TimeSpan ProductCatalogueLifetime = TimeSpan.FromHours(24);
    private static readonly string[] ProductTypes = ["pump", "cgm", "bgm"];

    private readonly IGlookoXtSession _session;

    private GlookoXtReader(
        IGlookoXtSession session, IReadOnlyDictionary<long, string> productNames, GlookoXtAccount? account)
    {
        _session = session;
        ProductNames = productNames;
        Account = account;
    }

    /// <summary>How far past its window an export reaches in every zone.</summary>
    public static readonly TimeSpan ExportSlack = TimeSpan.FromHours(10);

    /// <summary>The device catalogue, by the id a record carries.</summary>
    public IReadOnlyDictionary<long, string> ProductNames { get; }

    /// <summary>The account settings, or null when they could not be read.</summary>
    public GlookoXtAccount? Account { get; }

    /// <exception cref="GlookoXtSessionException">No session could be opened.</exception>
    public static async Task<GlookoXtReader> OpenAsync(
        IGlookoXtDataClient client, string token, ILogger logger, TimeProvider time, CancellationToken ct)
    {
        var session = await client.ConnectAsync(GlookoXtConstants.ServerUrl, token, ct);
        try
        {
            return new GlookoXtReader(
                session, await ProductNamesAsync(session, logger, time, ct), await AccountAsync(session, logger, ct));
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    ///     The records from <paramref name="from"/> to before <paramref name="to"/>. The server can hand back one of the
    ///     border to both windows that meet there. One whose time does not read is kept, for the mapper to count.
    /// </summary>
    public async Task<List<GlookoXtRecord>> RecordsAsync(DateTime from, DateTime to, CancellationToken ct) =>
    [
        .. (await _session.GetCollectedDataAsync(from, to, ct))
            .Where(r => !GlookoXtRecordMapper.TryParseTimestamp(r.RecordedAt, out var at) || (at >= from && at < to)),
    ];

    /// <summary>
    ///     The export of the days around the window, which are asked for in the zone of the account. The day more on each
    ///     side covers the offset of that zone, and leaves <see cref="ExportSlack"/> for the modes that reach into the window.
    /// </summary>
    public Task<GlookoXtExport> ExportAsync(DateTime from, DateTime to, CancellationToken ct) =>
        _session.ExportRecordsAsync(
            DateOnly.FromDateTime(from.AddDays(-1)), DateOnly.FromDateTime(to.AddDays(1)), Account?.TimeZoneId, ct);

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private static async Task<IReadOnlyDictionary<long, string>> ProductNamesAsync(
        IGlookoXtSession session, ILogger logger, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (ProductCatalogue.TryGetValue(GlookoXtConstants.ServerUrl, out var cached) && now - cached.FetchedAt < ProductCatalogueLifetime)
            return cached.Names;

        var names = new Dictionary<long, string>();
        try
        {
            foreach (var type in ProductTypes)
                foreach (var product in await session.GetProductsAsync(type, ct))
                {
                    if (product.Id is { } id && !string.IsNullOrWhiteSpace(product.Name))
                        names[id] = product.Name;
                }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            logger.LogWarning(ex, "Could not read the Glooko XT device catalogue; records keep their sync source as device");
            return cached.Names ?? new Dictionary<long, string>();
        }

        ProductCatalogue[GlookoXtConstants.ServerUrl] = (now, names);
        return names;
    }

    private static async Task<GlookoXtAccount?> AccountAsync(IGlookoXtSession session, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await session.GetAccountAsync(ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            logger.LogWarning(ex, "Could not read the Glooko XT account settings");
            return null;
        }
    }
}
