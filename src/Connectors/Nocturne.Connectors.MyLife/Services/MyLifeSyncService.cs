using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.MyLife.Models;

namespace Nocturne.Connectors.MyLife.Services;

/// <param name="Unreadable">
/// Why the answer for the month could not be read, or null. Its events are then unknown, which is not the same as none.
/// </param>
public record MyLifeMonthBatch(
    string Month, IReadOnlyList<MyLifeEvent> Events, InvalidDataException? Unreadable = null);

public class MyLifeSyncService(MyLifeSoapClient soapClient, ILogger<MyLifeSyncService> logger)
{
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

            MyLifeMonthBatch batch;
            try
            {
                var events = await ReadAsync<MyLifeEvent>(
                    soapClient.SyncEventsAsync(serviceUrl, patientId, authToken, month, cancellationToken),
                    $"month {month}");
                batch = new MyLifeMonthBatch(month, events);
            }
            catch (InvalidDataException ex)
            {
                batch = new MyLifeMonthBatch(month, [], ex);
            }

            yield return batch;
        }
    }

    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public virtual async Task<IReadOnlyList<MyLifePumpSettingsReadout>> FetchPumpSettingsAsync(
        string serviceUrl,
        string authToken,
        string patientId,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("MyLife fetching pump settings for patient {PatientId}", patientId);

        return await ReadAsync<MyLifePumpSettingsReadout>(
            soapClient.SyncPumpSettingsAsync(serviceUrl, patientId, authToken, cancellationToken),
            "the pump settings");
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(Task<string?> answer, string what)
    {
        try
        {
            var encrypted = await answer;
            IReadOnlyList<T> records = string.IsNullOrWhiteSpace(encrypted) ? [] : MyLifeArchiveReader.Read<T>(encrypted);
            logger.LogInformation("MyLife returned {Count} records for {What}", records.Count, what);
            return records;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"The MyLife answer for {what} cannot be read: {ex.Message}", ex);
        }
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
}
