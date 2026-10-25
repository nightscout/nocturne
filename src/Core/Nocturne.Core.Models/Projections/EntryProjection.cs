using System.Globalization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Projections;

/// <summary>
/// Projects V4 glucose models back into the legacy <see cref="Entry"/> shape for V1/V3 API
/// compatibility. Lives in Core so both the API read path (<c>EntryReadService</c>) and the
/// Infrastructure repository chokepoint (which broadcasts the legacy <c>entries</c> collection) share
/// a single source of truth — the projected id is <c>legacyId ?? Guid</c>, so broadcasts merge against
/// reads on the same id.
/// </summary>
public static class EntryProjection
{
    /// <summary>
    /// Projects a <see cref="SensorGlucose"/> to an <see cref="Entry"/> with Type="sgv".
    /// </summary>
    public static Entry FromSensorGlucose(SensorGlucose sg)
    {
        var entry = CreateBase(sg.Id, sg.LegacyId, sg.Timestamp, sg.CreatedAt, sg.ModifiedAt, sg.Device, sg.App, sg.DataSource, sg.UtcOffset, sg.AdditionalProperties);
        entry.Type = "sgv";
        entry.Mgdl = sg.Mgdl;
        entry.Sgv = sg.Mgdl;
        entry.Mmol = sg.Mmol;
        entry.Direction = sg.Direction?.ToWireString();
        entry.Trend = sg.Trend.HasValue ? (int)sg.Trend.Value : null;
        entry.TrendRate = sg.TrendRate;
        entry.Noise = sg.Noise;
        entry.Filtered = sg.Filtered;
        entry.Unfiltered = sg.Unfiltered;
        entry.Delta = sg.Delta;
        entry.Rssi = sg.Rssi;
        if (sg.Quality is not null || sg.SensorStatus is not null)
        {
            // Extra keys, as the v1/v3 write path reads them (EntryDecomposer).
            entry.AdditionalProperties ??= [];
            if (sg.Quality is { } quality)
                entry.AdditionalProperties["quality"] = quality.ToString();
            if (sg.SensorStatus is { } status)
                entry.AdditionalProperties["sensorStatus"] = status;
        }
        return entry;
    }

    /// <summary>
    /// Projects a <see cref="MeterGlucose"/> to an <see cref="Entry"/> with Type="mbg".
    /// </summary>
    public static Entry FromMeterGlucose(MeterGlucose mg)
    {
        var entry = CreateBase(mg.Id, mg.LegacyId, mg.Timestamp, mg.CreatedAt, mg.ModifiedAt, mg.Device, mg.App, mg.DataSource, mg.UtcOffset, mg.AdditionalProperties);
        entry.Type = "mbg";
        entry.Mgdl = mg.Mgdl;
        entry.Mbg = mg.Mgdl;
        return entry;
    }

    /// <summary>
    /// Projects a <see cref="Calibration"/> to an <see cref="Entry"/> with Type="cal".
    /// </summary>
    public static Entry FromCalibration(Calibration cal)
    {
        var entry = CreateBase(cal.Id, cal.LegacyId, cal.Timestamp, cal.CreatedAt, cal.ModifiedAt, cal.Device, cal.App, cal.DataSource, cal.UtcOffset, cal.AdditionalProperties);
        entry.Type = "cal";
        entry.IsCalibration = true;
        entry.Slope = cal.Slope;
        entry.Intercept = cal.Intercept;
        entry.Scale = cal.Scale;
        return entry;
    }

    /// <summary>
    /// The id a V4 record is served under on the legacy surfaces, before <see cref="MongoObjectId.Coerce"/>
    /// puts it on the wire.
    /// </summary>
    public static string ServedId(Guid id, string? legacyId) => legacyId ?? id.ToString();

    private static Entry CreateBase(
        Guid id,
        string? legacyId,
        DateTime timestamp,
        DateTime createdAt,
        DateTime modifiedAt,
        string? device,
        string? app,
        string? dataSource,
        int? utcOffset,
        IReadOnlyDictionary<string, object?>? uploaded)
    {
        var mills = timestamp.ToMills();
        var entry = new Entry
        {
            Id = ServedId(id, legacyId),
            Mills = mills,
            DateString = timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            Device = device,
            App = app,
            DataSource = dataSource,
            UtcOffset = utcOffset,
            IsValid = true,
            SrvModified = modifiedAt.ToMills(),
            SrvCreated = createdAt.ToMills(),
        };
        EntryUploadedFields.Restore(entry, uploaded);
        return entry;
    }
}
