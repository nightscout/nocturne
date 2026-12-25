using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Analytics;

/// <summary>
/// Where an <see cref="ErroneousReadingEpisode"/> comes from.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ErroneousEpisodeKind>))]
public enum ErroneousEpisodeKind
{
    /// <summary>Readings the uploader stored with <see cref="SensorGlucoseQuality.Invalid"/>.</summary>
    Readings,

    /// <summary>
    /// A <see cref="StateSpanCategory.DataExclusion"/> span with state <see cref="DataExclusionState.SensorError"/>, from a
    /// reader that drops flagged readings. There are no readings in it.
    /// </summary>
    Span,

    /// <summary>
    /// A Trio <c>CGM: …</c> note, which marks the start of a bad sensor state; the uploader's next
    /// reading ends it. There are no readings in it.
    /// </summary>
    Note,

    /// <summary>
    /// A <see cref="StateSpanCategory.DataExclusion"/> span with state <see cref="DataExclusionState.UserMarked"/>: time a
    /// person marked as inaccurate. Statistics leave its readings out.
    /// </summary>
    Marked,
}

/// <summary>
/// The categories an Erroneous readings report is built from: <see cref="Glucose"/> for the
/// readings, the sensor-error spans and the finger sticks, <see cref="Notes"/> for Trio's
/// sensor-state notes. A caller sees only those it may read.
/// </summary>
public readonly record struct ErroneousReadingsCategories(bool Glucose, bool Notes);

/// <summary>A sensor-error episode for the Data Quality page.</summary>
public class ErroneousReadingEpisode
{
    public ErroneousEpisodeKind Kind { get; set; }

    /// <summary>The span's id for a <see cref="ErroneousEpisodeKind.Marked"/> episode, which an edit or a delete names.</summary>
    public string? Id { get; set; }

    public long StartMills { get; set; }

    /// <summary>Null while the episode is still open.</summary>
    public long? EndMills { get; set; }

    public string? Source { get; set; }
    public int InvalidCount { get; set; }
    public int UncertainCount { get; set; }

    /// <summary>
    /// The time statistics leave out for the episode: its invalid readings' time, or a marked period's length.
    /// </summary>
    public double ExcludedMinutes { get; set; }

    public double? MinMgdl { get; set; }
    public double? MaxMgdl { get; set; }

    /// <summary>The distinct vendor states seen, e.g. <c>G7:Errors/info2</c>, or the note's state.</summary>
    public List<string> SensorStatuses { get; set; } = [];

    /// <summary>Finger sticks near the episode: the best evidence of what its values were worth.</summary>
    public List<ErroneousEpisodeMeterReading> MeterReadings { get; set; } = [];
}

public class ErroneousEpisodeMeterReading
{
    public long Mills { get; set; }
    public double Mgdl { get; set; }
}

public class ErroneousReadingsSummary
{
    /// <summary>The sensor's episodes; a person's marks are counted in <see cref="Marks"/>.</summary>
    public int Episodes { get; set; }
    public int InvalidReadings { get; set; }

    /// <summary>Invalid readings with too few others near them to form an episode.</summary>
    public int IsolatedReadings { get; set; }

    public int UncertainReadings { get; set; }
    public double ExcludedMinutes { get; set; }

    /// <summary>The marks that start in the window.</summary>
    public int Marks { get; set; }

    /// <summary>The time those marks cover, which statistics leave out.</summary>
    public double MarkedMinutes { get; set; }
}

/// <summary>
/// A local day with something the sensor flagged, on the patient's calendar (UTC when no zone is
/// set). Each episode and lone reading belongs to the day it starts on.
/// </summary>
public class ErroneousReadingsDay
{
    /// <summary>The local date, <c>yyyy-MM-dd</c>.</summary>
    public string Date { get; set; } = "";

    /// <summary>Start of the day's chart: local midnight.</summary>
    public long FromMills { get; set; }

    /// <summary>
    /// Exclusive end of the day's chart: the next local midnight, or the end of an episode that runs
    /// past it.
    /// </summary>
    public long ToMills { get; set; }

    /// <summary>Oldest first, to read along the chart.</summary>
    public List<ErroneousReadingEpisode> Episodes { get; set; } = [];

    /// <summary>Times of the day's invalid readings that are in no episode, oldest first.</summary>
    public List<long> IsolatedReadingMills { get; set; } = [];

    /// <summary>The invalid readings of the day's episodes and the ones on their own.</summary>
    public int InvalidReadings { get; set; }
}

/// <summary>Response of <c>GET /api/v4/erroneous-readings</c>.</summary>
public class ErroneousReadingsReport
{
    /// <summary>Newest first.</summary>
    public List<ErroneousReadingsDay> Days { get; set; } = [];

    public ErroneousReadingsSummary Summary { get; set; } = new();

    /// <summary>
    /// Every data exclusion with no end, whatever the report's window, oldest first.
    /// </summary>
    public List<OpenDataExclusion> OpenExclusions { get; set; } = [];

    /// <summary>
    /// Whether the report read the glucose category: the readings, the sensor-error spans and the
    /// finger sticks. Without it, a note episode has no end and an empty report says nothing about
    /// the readings.
    /// </summary>
    public bool ReadingsIncluded { get; set; } = true;

    /// <summary>Whether the report read the treatments category: Trio's sensor-state notes.</summary>
    public bool NotesIncluded { get; set; } = true;
}

/// <summary>
/// A <see cref="StateSpanCategory.DataExclusion"/> span with no end
/// (<see cref="StateSpan.LeavesOutEveryLaterReading"/>).
/// </summary>
public class OpenDataExclusion
{
    public string Id { get; set; } = "";
    public long StartMills { get; set; }

    /// <summary>Null when the span was stored with a state that is not one of <see cref="DataExclusionState"/>.</summary>
    public DataExclusionState? State { get; set; }

    /// <summary>
    /// Whether a Nocturne Remote sync copied the span from another instance, which a change made here does not reach.
    /// </summary>
    public bool CopiedFromRemote { get; set; }
}

/// <summary>The end to give a data exclusion that has none.</summary>
public class EndDataExclusionRequest
{
    /// <summary>The instant the period ends, after its last reading, in Unix milliseconds.</summary>
    public long EndMills { get; set; }
}

/// <summary>A period to mark as inaccurate: <c>[StartMills, EndMills)</c>, Unix milliseconds.</summary>
public class DataExclusionMarkRequest
{
    /// <summary>The first instant in the period.</summary>
    public long StartMills { get; set; }

    /// <summary>The instant the period ends, after its last reading.</summary>
    public long EndMills { get; set; }
}
