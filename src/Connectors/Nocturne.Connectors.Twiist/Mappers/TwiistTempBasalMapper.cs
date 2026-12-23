using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Twiist.Mappers;

/// <summary>
/// Maps Twiist basal data to V4 TempBasal records from two sources: the insulin-delivery blob
/// (the loop-enacted rate each interval) and the Suspend/Resume events in the insulin history
/// (actual pump suspensions). A zero blob rate is a loop low-temp, not a suspension — only Suspend
/// events map to <see cref="TempBasalOrigin.Suspended"/>.
/// </summary>
public class TwiistTempBasalMapper(ILogger logger)
{
    private const string SuspensionKind = "suspend";

    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TwiistConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Maps insulin-delivery records to TempBasal records using the scheduled basal rate to convert
    /// each interval's delta into an absolute rate. All are <see cref="TempBasalOrigin.Algorithm"/>
    /// — a zero rate here is an algorithm low-temp, not a pump suspension. With no scheduled rate the
    /// absolute rate is unknown.
    /// </summary>
    /// <remarks>
    /// The package has only the scheduled rate of now, so a rate here is right only if the schedule was the same when
    /// its interval ran. The publish decides that (<c>scheduleAsRead</c> on
    /// <see cref="Nocturne.Connectors.Core.Interfaces.ITreatmentPublisher.PublishTempBasalsAsync"/>).
    /// </remarks>
    public IEnumerable<TempBasal> MapTempBasals(string? insulinDeliveryBlob, double? scheduledRate)
    {
        var records = TwiistBlobDecoder.ParseInsulinDeliveryRecords(insulinDeliveryBlob);
        if (records.Count == 0)
            return [];

        return records
            .Where(r => r.End > r.Start)
            .Select(r => new TempBasal
            {
                StartTimestamp = r.Start,
                EndTimestamp = r.End,
                Rate = scheduledRate is { } scheduled ? Math.Max(0, scheduled + r.DeltaUhr) : null,
                ScheduledRate = scheduledRate,
                Origin = TempBasalOrigin.Algorithm,
                Device = DataSources.TwiistConnector,
                LegacyId = LegacyIds.Of("tempbasal", r.Start.Ticks),
            })
            .OrderBy(t => t.StartTimestamp)
            .ToList();
    }

    /// <summary>
    /// Maps Suspend/Resume dose events to zero-rate <see cref="TempBasalOrigin.Suspended"/> spans:
    /// each Suspend opens a span that the next Resume closes. A Suspend with no following Resume is
    /// still active, so its span is left open (null end).
    /// </summary>
    public IEnumerable<TempBasal> MapSuspensions(List<TwiistInsulinDose>? doses)
    {
        var spans = new List<TempBasal>();
        DateTime? suspendStart = null;

        foreach (var dose in SuspendsAndResumes(doses))
        {
            if (IsType(dose, "Suspend"))
                suspendStart ??= dose.StartDate!.Value.ToUniversalTime();
            else if (suspendStart != null)
            {
                spans.Add(BuildSuspension(suspendStart.Value, dose.StartDate!.Value.ToUniversalTime()));
                suspendStart = null;
            }
        }

        if (suspendStart != null)
            spans.Add(BuildSuspension(suspendStart.Value, null));

        return spans;
    }

    /// <summary>
    /// The first Resume of the history when no Suspend comes before it, or null. Its Suspend is older than the
    /// history, so <see cref="MapSuspensions"/> has no span for it.
    /// </summary>
    public DateTime? LoneResume(List<TwiistInsulinDose>? doses) =>
        SuspendsAndResumes(doses).FirstOrDefault() is { } first && IsType(first, "Resume")
            ? first.StartDate!.Value.ToUniversalTime()
            : null;

    /// <summary>
    /// Reads the position of a stored suspension that started before <paramref name="doses"/> begin, and null for any
    /// other temp basal. The delivery blob can reach further back than the insulin history, so a suspension in the
    /// blob's time whose Suspend has left the history is unread, not removed by twiist.
    /// </summary>
    /// <remarks>
    /// The history begins at its oldest dose, or at <see cref="LoneResume"/>, which shows that a Suspend before it is
    /// missing. An empty history says nothing of any suspension.
    /// </remarks>
    public Func<string, SourcePosition?> UnreadSuspensions(List<TwiistInsulinDose>? doses)
    {
        var begins = LoneResume(doses) ?? doses?.Min(d => d.StartDate?.ToUniversalTime());
        return legacyId =>
            LegacyIds.KeyAfter(SuspensionKind, legacyId) is { } key
            && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            && (begins is null || start < begins.Value.Ticks)
                ? new SourcePosition(SuspensionKind, start)
                : null;
    }

    private static IEnumerable<TwiistInsulinDose> SuspendsAndResumes(List<TwiistInsulinDose>? doses) =>
        (doses ?? [])
            .Where(d => d.StartDate != null && (IsType(d, "Suspend") || IsType(d, "Resume")))
            .OrderBy(d => d.StartDate!.Value);

    private static bool IsType(TwiistInsulinDose dose, string type) =>
        string.Equals(dose.DoseType, type, StringComparison.OrdinalIgnoreCase);

    private static TempBasal BuildSuspension(DateTime start, DateTime? end) => new()
    {
        StartTimestamp = start,
        EndTimestamp = end,
        Rate = 0,
        Origin = TempBasalOrigin.Suspended,
        Device = DataSources.TwiistConnector,
        LegacyId = LegacyIds.Of(SuspensionKind, start.Ticks),
    };

    /// <summary>
    /// Parses the scheduled basal rate from the package details. The follower API returns it as a
    /// stringified number; returns null when absent or unparseable.
    /// </summary>
    public double? ParseScheduledRate(string? basalRateUnitsPerHour)
    {
        if (string.IsNullOrWhiteSpace(basalRateUnitsPerHour))
            return null;

        if (double.TryParse(basalRateUnitsPerHour, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && ReportedBasalRate.Known(parsed) is { } rate)
            return rate;

        _logger.LogWarning("[twiist] Could not parse scheduled basal rate '{Value}'", basalRateUnitsPerHour);
        return null;
    }
}
