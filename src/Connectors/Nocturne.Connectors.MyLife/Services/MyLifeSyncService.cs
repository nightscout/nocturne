using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.MyLife.Models;

namespace Nocturne.Connectors.MyLife.Services;

public record MyLifeMonthBatch(string Month, IReadOnlyList<MyLifeEvent> Events);

public class MyLifeSyncService(MyLifeSoapClient soapClient, ILogger<MyLifeSyncService> logger)
{
    public virtual async Task<IReadOnlyList<MyLifeEvent>> FetchEventsAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        DateTime since,
        DateTime until,
        CancellationToken cancellationToken)
    {
        var results = new List<MyLifeEvent>();
        await foreach (var batch in FetchEventsPerMonthAsync(
            serviceUrl, authToken, patientId, since, until, cancellationToken))
        {
            results.AddRange(batch.Events);
        }

        logger.LogInformation("MyLife total events fetched: {Count}", results.Count);
        return results;
    }

    public virtual async IAsyncEnumerable<MyLifeMonthBatch> FetchEventsPerMonthAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        DateTime since,
        DateTime until,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var months = BuildMonths(since, until);
        logger.LogInformation(
            "MyLife fetching months: [{Months}] (since={Since:yyyy-MM-dd}, until={Until:yyyy-MM-dd})",
            string.Join(", ", months), since, until);

        foreach (var month in months)
        {
            var (events, _) = await ReadMonthAsync(serviceUrl, authToken, patientId, month, cancellationToken);
            if (events is not null)
                yield return new MyLifeMonthBatch(month, events);
        }
    }

    /// <summary>
    ///     The events of the calendar month that holds <paramref name="month"/>: none when mylife has none, null when
    ///     its answer cannot be read.
    /// </summary>
    public virtual async Task<IReadOnlyList<MyLifeEvent>?> FetchMonthAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        DateTime month,
        CancellationToken cancellationToken)
    {
        var (events, unreadable) = await ReadMonthAsync(
            serviceUrl, authToken, patientId, MonthKey(month), cancellationToken);
        return unreadable ? null : events ?? [];
    }

    private async Task<(IReadOnlyList<MyLifeEvent>? Events, bool Unreadable)> ReadMonthAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        string month,
        CancellationToken cancellationToken)
    {
        logger.LogDebug("MyLife fetching month {Month}", month);

        var encrypted = await soapClient.SyncEventsAsync(
            serviceUrl,
            patientId,
            authToken,
            month,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(encrypted))
        {
            logger.LogDebug("MyLife month {Month} returned empty", month);
            return (null, false);
        }

        var decrypted = MyLifeDecryptor.Decrypt(encrypted);
        if (!IsZip(decrypted))
        {
            logger.LogWarning("MyLife month {Month} decrypted data is not a ZIP", month);
            return (null, true);
        }

        var events = MyLifeArchiveReader.ReadEvents(decrypted);
        logger.LogInformation("MyLife month {Month} returned {Count} events", month, events.Count);
        return (events, false);
    }

    public virtual async Task<IReadOnlyList<MyLifePumpSettingsReadout>> FetchPumpSettingsAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("MyLife fetching pump settings for patient {PatientId}", patientId);

        var encrypted = await soapClient.SyncPumpSettingsAsync(
            serviceUrl,
            patientId,
            authToken,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(encrypted))
        {
            logger.LogDebug("MyLife pump settings returned empty");
            return [];
        }

        var decrypted = MyLifeDecryptor.Decrypt(encrypted);
        if (!IsZip(decrypted))
        {
            logger.LogWarning("MyLife pump settings decrypted data is not a ZIP");
            return [];
        }

        var readouts = MyLifeArchiveReader.ReadPumpSettings(decrypted);
        logger.LogInformation("MyLife pump settings returned {Count} readouts", readouts.Count);
        return readouts;
    }

    private static List<string> BuildMonths(DateTime since, DateTime now)
    {
        var months = new List<string>();
        var current = new DateTime(since.Year, since.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        while (current <= end)
        {
            months.Add(MonthKey(current));
            current = current.AddMonths(1);
        }

        return months;
    }

    private static string MonthKey(DateTime month) => month.ToString("yyyyMM", CultureInfo.InvariantCulture);

    private static bool IsZip(byte[] data)
    {
        if (data.Length < 2) return false;

        return data[0] == (byte)'P' && data[1] == (byte)'K';
    }
}