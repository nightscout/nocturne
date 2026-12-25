using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;
using CalculationType = Nocturne.Core.Models.V4.CalculationType;

namespace Nocturne.Connectors.GlookoXt.Mappers;

/// <summary>
///     Fans Glooko XT records out into Nocturne records. One XT record can hold a glucose, an
///     insulin dose, carbs, a basal change and a note at once, so each populated facet becomes its
///     own record, keyed <c>glookoxt_{id}_{facet}</c> so a re-read of the same window upserts
///     rather than duplicates.
/// </summary>
/// <remarks>
///     Two populations share the schema and read differently. A patient typing in the app leaves
///     free text in <c>memo</c> and gives a basal a duration. A vendor sync (CamAPS on a YpsoPump
///     is the one seen live) stamps every record with a JSON provenance blob in <c>memo</c>, reports
///     basal as a stream of rate changes with no duration - each in force until the next, zero
///     included - and files bolus-wizard calculations and pump alarms inside that blob. See
///     <see cref="GlookoXtProvenance"/>.
/// </remarks>
public class GlookoXtRecordMapper(ILogger logger, TimeProvider timeProvider)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoXtConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    ///     The note the reference uploader attaches to a super micro bolus. A bolus so marked is
    ///     algorithm-delivered, which the dashboard draws differently from a meal bolus.
    /// </summary>
    private const string SmbMarker = "SMB";

    /// <param name="records">The records of one window.</param>
    /// <param name="unit">The unit of every glucose number, or null when it is not known, which leaves them out.</param>
    /// <param name="productNames">The device catalogue, by the id a record carries.</param>
    /// <param name="nextBasalAt">The first basal change after the window, when what follows it was read.</param>
    public GlookoXtMappedBatch Map(
        IEnumerable<GlookoXtRecord> records,
        GlucoseUnit? unit,
        IReadOnlyDictionary<long, string>? productNames = null,
        DateTime? nextBasalAt = null)
    {
        var batch = new GlookoXtMappedBatch();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var streamBasals = new List<(long Id, DateTime At, GlookoXtRecord Record, GlookoXtProvenance? Provenance, string Device)>();

        foreach (var record in records)
        {
            if (!TryParseTimestamp(record.RecordedAt, out var timestamp))
            {
                _logger.LogDebug("Skipping Glooko XT record {Id} with unreadable recorded_at {RecordedAt}", record.Id, record.RecordedAt);
                batch.Unreadable++;
                continue;
            }

            if (record.Id is null)
            {
                _logger.LogDebug("Skipping Glooko XT record at {Timestamp:O} that carries no id", timestamp);
                batch.Unreadable++;
                continue;
            }

            var provenance = GlookoXtProvenance.TryParse(record.Memo);
            var ctx = new Context(record.Id.Value, timestamp, unit, now, NameOf(record.ProductPumpId, record.ProductGlycemiaId),
                NameOf(record.ProductGlycemiaId, record.ProductPumpId), provenance);

            string NameOf(long? product, long? other) =>
                (product is { } id ? productNames?.GetValueOrDefault(id) : null)
                ?? (other is { } second ? productNames?.GetValueOrDefault(second) : null)
                ?? provenance?.Source
                ?? DataSources.GlookoXtConnector;

            if (IsStreamBasal(record))
                streamBasals.Add((ctx.Id, timestamp, record, provenance, ctx.Device));

            MapOne(record, ctx, batch);
        }

        ChainStreamBasals(streamBasals, batch, now, nextBasalAt);

        return batch;
    }

    private sealed record Context(long Id, DateTime Timestamp, GlucoseUnit? Unit, DateTime Now, string Device, string Meter, GlookoXtProvenance? Provenance);

    /// <summary>A basal change reported without a duration: in force until the next one.</summary>
    private static bool IsStreamBasal(GlookoXtRecord r) => r.BasalRate is >= 0 && r.Duration is null or <= 0;

    private void MapOne(GlookoXtRecord r, Context c, GlookoXtMappedBatch batch)
    {
        var placed = false;

        // A CGM product routes the value into glycemia_cgm and echoes it back in glycemia as well,
        // so a record with both is one sensor reading, not a sensor reading plus a fingerstick.
        if (r.GlycemiaCgm is > 0 && c.Unit is { } sensorUnit)
        {
            batch.SensorGlucose.Add(new SensorGlucose
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "cgm"),
                SyncIdentifier = Key(c.Id, "cgm"),
                Device = c.Meter,
                DataSource = DataSources.GlookoXtConnector,
                Mgdl = GlookoXtGlucoseUnits.ToMgdl(r.GlycemiaCgm.Value, sensorUnit),
                Direction = GlucoseDirection.None,
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }
        else if (r.GlycemiaCgm is not > 0 && r.Glycemia is > 0 && c.Unit is { } meterUnit)
        {
            batch.BGChecks.Add(new BGCheck
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "bg"),
                SyncIdentifier = Key(c.Id, "bg"),
                Device = c.Meter,
                DataSource = DataSources.GlookoXtConnector,
                Glucose = GlookoXtGlucoseUnits.ToMgdl(r.Glycemia.Value, meterUnit),
                Units = GlucoseUnit.MgDl,
                GlucoseType = GlucoseType.Finger,
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }

        if (r.FastInsulin is > 0)
        {
            batch.Boluses.Add(NewBolus(c, "fast", r.FastInsulin.Value, r));
            placed = true;
        }

        if (r.CorrectionInsulin is > 0)
        {
            batch.Boluses.Add(NewBolus(c, "corr", r.CorrectionInsulin.Value, r));
            placed = true;
        }

        if (r.SlowInsulin is > 0)
        {
            batch.BasalInjections.Add(new BasalInjection
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "slow"),
                SyncIdentifier = Key(c.Id, "slow"),
                Device = c.Device,
                DataSource = DataSources.GlookoXtConnector,
                Units = r.SlowInsulin.Value,
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }

        if (r.Carbs is > 0)
        {
            batch.CarbIntakes.Add(new CarbIntake
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "carbs"),
                SyncIdentifier = Key(c.Id, "carbs"),
                Device = c.Device,
                DataSource = DataSources.GlookoXtConnector,
                Carbs = r.Carbs.Value,
                CorrelationId = MealOf(c.Id, r),
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }

        if (r.BasalRate is >= 0 && r.Duration is > 0)
        {
            batch.TempBasals.Add(NewTempBasal(c, r, c.Timestamp.AddMinutes(r.Duration.Value)));
            placed = true;
        }
        else if (IsStreamBasal(r))
        {
            // Chained once the whole batch is known; see ChainStreamBasals.
            placed = true;
        }
        else if (r.RatePercentage is not null)
        {
            // A percentage alone cannot become units per hour without the schedule it modifies,
            // which Glooko XT does not expose. Dropped rather than guessed.
            _logger.LogDebug("Glooko XT record {Id} carries a basal percentage without a rate; skipped", c.Id);
            placed = true;
        }

        if (r.PumpStop == true)
        {
            batch.DeviceEvents.Add(NewDeviceEvent(c, "suspend", DeviceEventType.PumpSuspend));
            placed = true;
        }

        if (r.PumpResume == true)
        {
            batch.DeviceEvents.Add(NewDeviceEvent(c, "resume", DeviceEventType.PumpResume));
            placed = true;
        }

        if (r.IsPrime == true)
        {
            batch.DeviceEvents.Add(NewDeviceEvent(c, "prime", DeviceEventType.Priming));
            placed = true;
        }

        if (c.Provenance?.RawAlarm is { Length: > 0 } alarm)
        {
            batch.SystemEvents.Add(new SystemEvent
            {
                OriginalId = Key(c.Id, "alarm"),
                EventType = SystemEventType.Alarm,
                Category = SystemEventCategory.Pump,
                Code = alarm,
                Description = AlarmDescription(alarm),
                Mills = new DateTimeOffset(c.Timestamp).ToUnixTimeMilliseconds(),
                Source = DataSources.GlookoXtConnector,
                Metadata = new Dictionary<string, object> { ["device"] = c.Device },
                CreatedAt = c.Now,
            });
            placed = true;
        }

        if (c.Provenance?.Wizard is { } wizard)
        {
            // recommended.net is what the calculator proposed; detail.total_value is what the
            // patient confirmed and the pump delivered. When they differ the patient overrode the
            // suggestion, whatever suggestion_overridden says - the flag has been seen at "no" on
            // an override. The bolus itself is a separate record at the same second and is not
            // pointed at this calculation: a re-read upserts the calculation under its legacy id
            // and keeps the stored row's Id, so a fresh Id on the bolus would break the foreign key.
            batch.BolusCalculations.Add(new BolusCalculation
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "wizard"),
                Device = c.Device,
                DataSource = DataSources.GlookoXtConnector,
                BloodGlucoseInput = wizard.BgInput is { } bg && c.Unit is { } bgUnit ? GlookoXtGlucoseUnits.ToMgdl(bg, bgUnit) : null,
                CarbInput = wizard.CarbInput,
                InsulinRecommendation = wizard.RecommendedNet ?? wizard.Total,
                InsulinRecommendationForCarbs = wizard.RecommendedCarb,
                InsulinRecommendationForCorrection = wizard.RecommendedCorrection,
                InsulinProgrammed = wizard.Total,
                EnteredInsulin = wizard.Total,
                CalculationType = CalculationType.Suggested,
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }

        var noteText = NoteText(r, c.Provenance, placed);
        if (noteText is not null)
        {
            batch.Notes.Add(new Note
            {
                Timestamp = c.Timestamp,
                LegacyId = Key(c.Id, "note"),
                SyncIdentifier = Key(c.Id, "note"),
                Device = c.Device,
                DataSource = DataSources.GlookoXtConnector,
                Text = noteText,
                CreatedAt = c.Now,
                ModifiedAt = c.Now,
            });
            placed = true;
        }

        if (!placed)
            _logger.LogDebug("Glooko XT record {Id} carried nothing the connector imports", c.Id);
    }

    /// <summary>
    ///     Turns the stream of undated basal changes into spans: each rate runs until the next
    ///     change. One with no change within <see cref="TempBasal.MaxDuration"/> is left open, because the phone or
    ///     the pump did not report, and readers end an open rate themselves. Two changes at the same instant are one change - a
    ///     double upload - and the later id wins, so a zero-length span never reaches the tenant.
    ///     A zero rate is a real span (the loop withholding basal, or a suspension), not a gap.
    /// </summary>
    private static void ChainStreamBasals(
        List<(long Id, DateTime At, GlookoXtRecord Record, GlookoXtProvenance? Provenance, string Device)> stream,
        GlookoXtMappedBatch batch,
        DateTime now,
        DateTime? nextAt)
    {
        if (stream.Count == 0) return;

        var ordered = stream
            .OrderBy(s => s.At).ThenBy(s => s.Id)
            .GroupBy(s => s.At)
            .Select(g => g.Last())
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var (id, at, record, provenance, device) = ordered[i];
            var next = i + 1 < ordered.Count ? ordered[i + 1].At : nextAt;
            var end = next - at <= TempBasal.MaxDuration ? next : null;
            var ctx = new Context(id, at, null, now, device, device, provenance);
            batch.TempBasals.Add(NewTempBasal(ctx, record, end));
        }
    }

    private static TempBasal NewTempBasal(Context c, GlookoXtRecord r, DateTime? end) => new()
    {
        StartTimestamp = c.Timestamp,
        EndTimestamp = end,
        LegacyId = Key(c.Id, "basal"),
        SyncIdentifier = Key(c.Id, "basal"),
        Device = c.Device,
        DataSource = DataSources.GlookoXtConnector,
        Rate = r.BasalRate!.Value,
        Origin = BasalOrigin(r, c.Provenance),
        CreatedAt = c.Now,
        ModifiedAt = c.Now,
    };

    /// <summary>
    ///     Who set this rate. A suspended pump is its own origin. A percentage beside the rate is
    ///     the app's marker for an automated change, and a closed-loop source drives every rate it
    ///     reports; another synced pump's stream is its schedule; a rate typed into the app is
    ///     manual.
    /// </summary>
    private static TempBasalOrigin BasalOrigin(GlookoXtRecord r, GlookoXtProvenance? provenance)
    {
        if (r.PumpStop == true) return TempBasalOrigin.Suspended;
        if (r.RatePercentage is not null) return TempBasalOrigin.Algorithm;
        if (provenance is null) return TempBasalOrigin.Manual;
        return provenance.IsClosedLoop ? TempBasalOrigin.Algorithm : TempBasalOrigin.Scheduled;
    }

    /// <summary>
    ///     The text worth keeping as a standalone note. A note on a record that already yielded a
    ///     bolus or carbs is that record's label - "Meal Bolus", the marker for a micro bolus - and
    ///     would only clutter the timeline as a second entry. A record that carries nothing but text,
    ///     or a medication line, is the patient's own logbook entry and is kept. A provenance blob
    ///     in the memo is never text.
    /// </summary>
    private static string? NoteText(GlookoXtRecord r, GlookoXtProvenance? provenance, bool alreadyPlaced)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(r.MedicationName))
        {
            parts.Add(r.MedicationValue is { } value
                ? $"{r.MedicationName.Trim()} {value.ToString("0.##", CultureInfo.InvariantCulture)}"
                : r.MedicationName.Trim());
        }

        if (!alreadyPlaced)
        {
            var memo = provenance is null ? r.Memo : null;
            if (!string.IsNullOrWhiteSpace(r.Note)) parts.Add(r.Note.Trim());
            if (!string.IsNullOrWhiteSpace(memo) && !string.Equals(memo.Trim(), r.Note?.Trim(), StringComparison.Ordinal))
                parts.Add(memo.Trim());
            if (!string.IsNullOrWhiteSpace(r.MealDescription)) parts.Add(r.MealDescription.Trim());
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static Bolus NewBolus(Context c, string facet, double units, GlookoXtRecord r)
    {
        var isSmb = string.Equals(r.Note?.Trim(), SmbMarker, StringComparison.OrdinalIgnoreCase);
        var extended = r.Duration is > 0 && r.BolusRate is not null;

        return new Bolus
        {
            Timestamp = c.Timestamp,
            LegacyId = Key(c.Id, facet),
            SyncIdentifier = Key(c.Id, facet),
            Device = c.Device,
            DataSource = DataSources.GlookoXtConnector,
            Insulin = units,
            Programmed = units,
            Delivered = units,
            BolusType = extended ? BolusType.Square : BolusType.Normal,
            Duration = extended ? r.Duration : null,
            CorrelationId = MealOf(c.Id, r),
            Kind = isSmb ? BolusKind.Algorithm : BolusKind.Manual,
            Automatic = isSmb,
            CreatedAt = c.Now,
            ModifiedAt = c.Now,
        };
    }

    /// <summary>What links the dose and the carbs of one record, or null when it holds only one of them.</summary>
    private static Guid? MealOf(long id, GlookoXtRecord r) =>
        r.Carbs is > 0 && (r.FastInsulin is > 0 || r.CorrectionInsulin is > 0)
            ? LegacyIds.GroupOf(id.ToString(CultureInfo.InvariantCulture))
            : null;

    private static DeviceEvent NewDeviceEvent(Context c, string facet, DeviceEventType type) =>
        new()
        {
            Timestamp = c.Timestamp,
            LegacyId = Key(c.Id, facet),
            SyncIdentifier = Key(c.Id, facet),
            Device = c.Device,
            DataSource = DataSources.GlookoXtConnector,
            EventType = type,
            Notes = c.Provenance?.RawAlarm,
            CreatedAt = c.Now,
            ModifiedAt = c.Now,
        };

    /// <summary><c>alarm_occlusion</c> reads as "Occlusion": the vendor's code, less its prefix, as words.</summary>
    public static string AlarmDescription(string code)
    {
        var body = code.StartsWith("alarm_", StringComparison.OrdinalIgnoreCase) ? code[6..] : code;
        body = body.Replace('_', ' ').Trim();
        return body.Length == 0 ? code : char.ToUpperInvariant(body[0]) + body[1..];
    }

    public static string Key(long id, string facet) =>
        LegacyIds.Of(id.ToString(CultureInfo.InvariantCulture), facet);

    /// <summary>
    ///     <c>recorded_at</c> as UTC. The app writes ISO-8601 with a <c>Z</c>; a value with another
    ///     offset is honoured, and one with none is taken as UTC because that is the only zone the
    ///     server ever writes.
    /// </summary>
    public static bool TryParseTimestamp(string? text, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;

        utc = parsed.UtcDateTime;
        return true;
    }
}
