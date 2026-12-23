using Nocturne.Core.Constants;

namespace Nocturne.Core.Models;

/// <summary>
/// How an <c>OpenAPS Offline</c> treatment reads: a loop suspension with a length, or, from AAPS since it uploads its
/// running mode, any change of that mode. It is stored as a <see cref="StateSpanCategory.LoopSuspension"/> span.
/// </summary>
/// <remarks>
/// AAPS sends a loop disabled with no end as <see cref="OpenEnded"/> long, and a running loop as zero long, whatever
/// its real length (<c>RunningModeExtension.kt</c>). So the disable says nothing of when it stopped: the next running
/// mode does, as in Nightscout's <c>normalizeAapsRunningModes</c>.
/// </remarks>
public static class OfflineMarkers
{
    /// <summary>The length AAPS sends for a loop disabled with no end; a longer one is no end either.</summary>
    public static readonly TimeSpan OpenEnded = TimeSpan.FromDays(3650);

    /// <summary>The key AAPS names its running mode under.</summary>
    public const string ModeKey = "mode";

    /// <summary>The AAPS running-mode fields <see cref="Treatment"/> has no property for, served as they were uploaded.</summary>
    public static readonly IReadOnlyList<string> UploadedFields = [ModeKey, "autoForced", "reasons"];

    private const string DisabledMode = "DISABLED_LOOP";

    private static readonly HashSet<string> RunningModes =
        new(StringComparer.Ordinal) { "CLOSED_LOOP", "OPEN_LOOP", "CLOSED_LOOP_LGS" };

    /// <summary>The length from which Nightscout reads a disabled loop as endless, as sent or as its <c>originalDuration</c>.</summary>
    private static readonly double EndlessMinutes = int.MaxValue;

    /// <summary>Whether <paramref name="treatment"/> is an <c>OpenAPS Offline</c>, its event type read in any case.</summary>
    public static bool Is(Treatment treatment) =>
        string.Equals(treatment.EventType?.Trim(), TreatmentTypes.OpenApsOffline, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the loop runs from <paramref name="treatment"/> on, or stops for its length.</summary>
    public static LoopSuspensionState StateOf(Treatment treatment) =>
        ModeOf(treatment) is { } mode && RunningModes.Contains(mode) ? LoopSuspensionState.Running : LoopSuspensionState.Suspended;

    /// <summary>
    /// When what <paramref name="treatment"/> reports ends; null when it has no end. One with no length ends where it
    /// starts, as Nightscout reads it, and so does a running mode, whose length is not one.
    /// </summary>
    public static DateTime? EndOf(Treatment treatment)
    {
        var start = treatment.Mills.ToUtcDateTime();
        if (StateOf(treatment) == LoopSuspensionState.Running)
            return start;
        var minutes = MinutesOf(treatment);
        return minutes >= OpenEnded.TotalMinutes ? null : start.AddMilliseconds((long)(Math.Max(minutes, 0) * 60_000));
    }

    /// <summary>
    /// <paramref name="treatments"/> with each loop its uploader disabled with no end cut at the first running mode the
    /// same uploader sent after it. A cut treatment is a copy from <paramref name="copy"/>; the others are as given.
    /// </summary>
    public static List<Treatment> CutAtRunningModes(IReadOnlyList<Treatment> treatments, Func<Treatment, Treatment> copy)
    {
        var cut = treatments.ToList();
        var pending = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var markers = Enumerable.Range(0, cut.Count)
            .Where(i => cut[i].EventType == TreatmentTypes.OpenApsOffline && cut[i].IsValid != false)
            .OrderBy(i => cut[i].Mills);
        foreach (var index in markers)
        {
            var marker = cut[index];
            var uploader = UploaderOf(marker);
            if (IsDisabledWithNoEnd(marker))
            {
                if (!pending.TryGetValue(uploader, out var disabled))
                    pending[uploader] = disabled = [];
                disabled.Add(index);
            }
            else if (StateOf(marker) == LoopSuspensionState.Running && pending.TryGetValue(uploader, out var disabled))
            {
                foreach (var ended in disabled.Where(i => cut[i].Mills < marker.Mills))
                {
                    var length = marker.Mills - cut[ended].Mills;
                    var copied = copy(cut[ended]);
                    copied.Duration = length / 60_000.0;
                    copied.DurationInMilliseconds = length;
                    copied.EndMills = marker.Mills;
                    cut[ended] = copied;
                }

                disabled.RemoveAll(i => cut[i].Mills < marker.Mills);
            }
        }

        return cut;
    }

    private static bool IsDisabledWithNoEnd(Treatment treatment) =>
        ModeOf(treatment) == DisabledMode
        && MinutesOf(treatment) is var minutes
        && (minutes >= EndlessMinutes || treatment.OriginalDuration >= EndlessMinutes * 60_000
            || (treatment.OriginalDuration is null or 0 && minutes >= OpenEnded.TotalMinutes));

    private static double MinutesOf(Treatment treatment) =>
        treatment.Duration is > 0 and var minutes ? minutes : (treatment.DurationInMilliseconds ?? 0) / 60_000.0;

    private static string? ModeOf(Treatment treatment) =>
        KeptField.String(KeptField.Nullable(treatment.AdditionalProperties), ModeKey);

    private static string UploaderOf(Treatment treatment) =>
        treatment.PumpSerial is not null ? $"pump:{treatment.PumpType}:{treatment.PumpSerial}"
        : !string.IsNullOrEmpty(treatment.EnteredBy) ? $"enteredBy:{treatment.EnteredBy}"
        : "default";
}
