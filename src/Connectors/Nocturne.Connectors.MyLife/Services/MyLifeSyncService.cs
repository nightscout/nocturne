using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.MyLife.Models;

namespace Nocturne.Connectors.MyLife.Services;

/// <param name="Unreadable">
/// Why the answer for the month could not be read, or null. Its events are then unknown, which is not the same as none.
/// </param>
public record MyLifeMonthBatch(string Month, IReadOnlyList<MyLifeEvent> Events, InvalidDataException? Unreadable = null);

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
            logger.LogDebug("MyLife fetching month {Month}", month);

            string? encrypted = null;
            InvalidDataException? unreadable = null;
            try
            {
                encrypted = await soapClient.SyncEventsAsync(serviceUrl, patientId, authToken, month, cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning("The MyLife answer for month {Month} cannot be read: {Reason}", month, ex.Message);
                unreadable = ex;
            }

            if (unreadable is not null)
            {
                yield return new MyLifeMonthBatch(month, [], unreadable);
                continue;
            }

            if (string.IsNullOrWhiteSpace(encrypted))
            {
                logger.LogDebug("MyLife month {Month} returned empty", month);
                continue;
            }

            var decrypted = MyLifeDecryptor.Decrypt(encrypted);
            if (!IsZip(decrypted))
            {
                logger.LogWarning("MyLife month {Month} decrypted data is not a ZIP", month);
                yield return new MyLifeMonthBatch(month, [], new InvalidDataException("The decrypted data is not a ZIP file"));
                continue;
            }

            var events = MyLifeArchiveReader.ReadEvents(decrypted);
            logger.LogInformation("MyLife month {Month} returned {Count} events", month, events.Count);
            yield return new MyLifeMonthBatch(month, events);
        }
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
            months.Add(current.ToString("yyyyMM", CultureInfo.InvariantCulture));
            current = current.AddMonths(1);
        }

        return months;
    }

    private static bool IsZip(byte[] data)
    {
        if (data.Length < 2) return false;

        return data[0] == (byte)'P' && data[1] == (byte)'K';
    }
}