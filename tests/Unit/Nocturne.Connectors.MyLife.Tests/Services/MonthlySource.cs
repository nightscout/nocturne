using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>A source that answers in whole months, as mylife does.</summary>
internal sealed class MonthlySource(MyLifeSoapClient soap, List<MyLifeEvent> events)
    : MyLifeSyncService(soap, NullLogger<MyLifeSyncService>.Instance)
{
    /// <summary>The month whose request fails, or null.</summary>
    public string? FailingMonth { get; set; }

    public override async IAsyncEnumerable<MyLifeMonthBatch> FetchEventsPerMonthAsync(
        string serviceUrl, string authToken, string patientId, DateTime since, DateTime until,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        for (var month = new DateTime(since.Year, since.Month, 1); month <= until; month = month.AddMonths(1))
        {
            var name = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
            if (name == FailingMonth)
                throw new HttpRequestException("mylife did not answer");
            List<MyLifeEvent> held = [.. events.Where(ev => DateTimeOffset.FromUnixTimeMilliseconds(ev.EventDateTime / 10_000).ToString("yyyyMM", CultureInfo.InvariantCulture) == name)];
            if (held.Count > 0)
                yield return new MyLifeMonthBatch(name, held);
        }
    }
}
