using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>Everything one run read.</summary>
/// <param name="Records">The records of the window, each once.</param>
/// <param name="ProductNames">The device catalogue, by the id a record carries.</param>
/// <param name="Exports">The CSV exports, or none for a run whose types do not need them.</param>
/// <param name="Account">The account settings, or null when they could not be read.</param>
public sealed record GlookoXtRead(
    List<GlookoXtRecord> Records,
    IReadOnlyDictionary<long, string> ProductNames,
    List<GlookoXtExport> Exports,
    GlookoXtAccount? Account);

/// <summary>
///     Reads one window of an account over one session: the record stream a week at a time and the CSV export a
///     fortnight at a time.
/// </summary>
public class GlookoXtReader(IGlookoXtDataClient dataClient, ILogger logger, TimeProvider timeProvider)
{
    /// <summary>
    ///     The device catalogue is the same for every patient and changes when Glooko adds a
    ///     product, so one copy per process, refreshed daily, serves every tenant's sync.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyDictionary<long, string> Names)> ProductCatalogue = new();
    private static readonly TimeSpan ProductCatalogueLifetime = TimeSpan.FromHours(24);
    private static readonly string[] ProductTypes = ["pump", "cgm", "bgm"];

    /// <summary>The export types: what only the CSV carries. A run that asks for none of them skips the export.</summary>
    private static readonly SyncDataType[] ExportTypes = [SyncDataType.StateSpans, SyncDataType.Profiles, SyncDataType.DeviceEvents];

    /// <exception cref="GlookoXtSessionException">No session could be opened.</exception>
    public async Task<GlookoXtRead> ReadAsync(
        string token,
        DateTime fromUtc,
        DateTime toUtc,
        HashSet<SyncDataType> types,
        Func<DateTime, DateTime, Task> reportWindow,
        CancellationToken ct)
    {
        var all = new List<GlookoXtRecord>();

        await using var session = await dataClient.ConnectAsync(GlookoXtConstants.ServerUrl, token, ct);

        var productNames = await ProductNamesAsync(session, ct);
        var account = await AccountAsync(session, ct);

        foreach (var (chunkFrom, chunkTo) in DateChunker.Chunk(fromUtc, toUtc, GlookoXtConstants.FetchChunk))
        {
            ct.ThrowIfCancellationRequested();
            await reportWindow(chunkFrom, chunkTo);
            all.AddRange(await session.GetCollectedDataAsync(chunkFrom, chunkTo, ct));
        }

        // A window boundary can hand the same record back twice; the server id is its identity.
        var records = all
            .GroupBy(r => r.Id ?? long.MinValue)
            .SelectMany(g => g.Key == long.MinValue ? g : g.Take(1))
            .ToList();

        var exports = new List<GlookoXtExport>();
        if (ExportTypes.Any(types.Contains))
        {
            // The export is asked for by calendar day in the account's zone; a day of slack on each
            // side covers the zone offset the window's UTC bounds do not know about.
            var firstDay = DateOnly.FromDateTime(fromUtc.AddDays(-1));
            var lastDay = DateOnly.FromDateTime(toUtc.AddDays(1));
            for (var day = firstDay; day <= lastDay; day = day.AddDays(GlookoXtConstants.ExportChunk.Days))
            {
                ct.ThrowIfCancellationRequested();
                var chunkEnd = day.AddDays(GlookoXtConstants.ExportChunk.Days - 1);
                if (chunkEnd > lastDay) chunkEnd = lastDay;
                exports.Add(await session.ExportRecordsAsync(day, chunkEnd, account?.TimeZoneId, ct));
            }
        }

        return new GlookoXtRead(records, productNames, exports, account);
    }

    private async Task<IReadOnlyDictionary<long, string>> ProductNamesAsync(IGlookoXtSession session, CancellationToken ct)
    {
        if (ProductCatalogue.TryGetValue(GlookoXtConstants.ServerUrl, out var cached) && timeProvider.GetUtcNow().UtcDateTime - cached.FetchedAt < ProductCatalogueLifetime)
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

        ProductCatalogue[GlookoXtConstants.ServerUrl] = (timeProvider.GetUtcNow().UtcDateTime, names);
        return names;
    }

    private async Task<GlookoXtAccount?> AccountAsync(IGlookoXtSession session, CancellationToken ct)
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
