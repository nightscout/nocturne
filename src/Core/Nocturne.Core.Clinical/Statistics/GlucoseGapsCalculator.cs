using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Tells the glucose that was there at the time from the glucose that came later.
/// </summary>
/// <remarks>
/// A shown reading was there at the time when it, or a copy of it from another source, arrived no more than
/// <see cref="GlucoseConstants.StaleAfterMinutes"/> after its own time. Only the time that some connection was sending
/// can be judged so: from its first arrival to its last reading that was not imported. Readings stored for other time
/// are history from before Nocturne got readings as they came, so that time counts neither way.
/// </remarks>
public static class GlucoseGapsCalculator
{
    /// <summary>How far apart readings of two sources may be and still stand for the same moment.</summary>
    private static readonly TimeSpan CopyDistance = CanonicalGlucoseStream.BucketSize / 2;

    /// <param name="arrivals">Every stored copy of the period, with its connection.</param>
    /// <param name="from">Inclusive UTC start of the period.</param>
    /// <param name="to">Exclusive UTC end of the period.</param>
    /// <param name="now">Ends a period that has not finished.</param>
    public static GlucoseGapsReport Build(
        IReadOnlyCollection<(GlucoseArrival Arrival, GlucoseConnection Connection)> arrivals,
        DateTime from, DateTime to, DateTime now)
    {
        var report = new GlucoseGapsReport { LateAfterMinutes = GlucoseConstants.StaleAfterMinutes };
        var end = TimeBounds.Earlier(to, now);
        var rows = arrivals
            .Where(a => a.Arrival.Reading.Timestamp >= from && a.Arrival.Reading.Timestamp < end)
            .OrderBy(a => a.Arrival.Reading.Timestamp)
            .ToList();
        var shown = Shown(rows.ConvertAll(r => r.Arrival));
        if (shown.Count == 0)
            return report;

        var known = Known(rows, shown, from, end);
        if (known.Count > 0 && known[0].Start > from)
            report.KnownFromMills = known[0].Start.ToMills();
        for (var i = 0; i < known.Count; i++)
        {
            var until = i + 1 < known.Count ? known[i + 1].Start : end;
            if (known[i].End < until)
                report.NotKnown.Add(new GlucoseTimeSpan { StartMills = known[i].End.ToMills(), EndMills = until.ToMills() });
        }

        var credit = GlucoseCoverage.Credit([.. shown.Select(s => s.Reading)], new Dictionary<Guid, double>());
        var atTheTime = shown.Where(s => s.AtTheTime).Select(s => s.Reading).ToHashSet(ReferenceEqualityComparer.Instance);
        report.CoverageNowPercent = GlucoseCoverage.Percent(credit.Select(c => (c.Start, c.End)), [(from, end)]);
        report.CoverageAtTheTimePercent = GlucoseCoverage.Percent(
            credit.Where(c => atTheTime.Contains(c.Reading)).Select(c => (c.Start, c.End)), known);

        report.Gaps = [.. Gaps(shown, known, from, end, end == now).OrderByDescending(g => g.StartMills)];
        return report;
    }

    /// <summary>A shown reading; <paramref name="ArrivedAt"/> is the first arrival of any copy.</summary>
    private sealed record ShownReading(SensorGlucose Reading, bool AtTheTime, DateTime ArrivedAt)
    {
        public DateTime At => Reading.Timestamp;
    }

    private static List<ShownReading> Shown(List<GlucoseArrival> rows)
    {
        var shown = new List<ShownReading>();
        var first = 0;
        foreach (var row in rows)
        {
            if (!row.IsCanonical)
                continue;

            var at = row.Reading.Timestamp;
            while (at - rows[first].Reading.Timestamp >= CopyDistance)
                first++;

            var atTheTime = false;
            var arrivedAt = row.ArrivedAt;
            for (var i = first; i < rows.Count && rows[i].Reading.Timestamp - at < CopyDistance; i++)
            {
                if (!ReferenceEquals(rows[i], row) && SameSource(rows[i], row))
                    continue;
                atTheTime |= !IsLate(rows[i]);
                arrivedAt = TimeBounds.Earlier(arrivedAt, rows[i].ArrivedAt);
            }

            shown.Add(new ShownReading(
                new SensorGlucose
                {
                    Timestamp = at,
                    PatientDeviceId = row.PatientDeviceId,
                    DataSource = row.Reading.DataSource,
                    Device = row.Reading.Device,
                },
                atTheTime,
                arrivedAt));
        }

        return shown;
    }

    private static bool IsLate(GlucoseArrival arrival) =>
        arrival.ArrivedAt - arrival.Reading.Timestamp > TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes);

    /// <summary>A one-minute sensor's next reading is near this one too, and is no copy of it.</summary>
    private static bool SameSource(GlucoseArrival a, GlucoseArrival b) =>
        a.Reading.WriterGrantId == b.Reading.WriterGrantId
        && a.Reading.DataSource == b.Reading.DataSource
        && a.Reading.Device == b.Reading.Device;

    /// <summary>
    /// The parts of the period that can be judged. Between the times that connections were sending, a stretch with no
    /// reading at all is still known: nothing was there.
    /// </summary>
    private static List<(DateTime Start, DateTime End)> Known(
        List<(GlucoseArrival Arrival, GlucoseConnection Connection)> rows, List<ShownReading> shown, DateTime from, DateTime end)
    {
        var sending = IntervalUnion.Merge(rows
            .Where(r => !r.Connection.Imported(r.Arrival.Reading.Timestamp))
            .GroupBy(r => r.Connection.Key, StringComparer.Ordinal)
            .Select(c => (
                TimeBounds.Later(from, c.First().Connection.FirstArrival ?? from),
                c.Last().Arrival.Reading.Timestamp.AddTicks(1))));

        var known = new List<(DateTime Start, DateTime End)>();
        foreach (var span in sending)
        {
            if (known.Count > 0 && !AnyShown(known[^1].End, span.Start))
                known[^1] = (known[^1].Start, span.End);
            else
                known.Add(span);
        }

        if (known.Count > 0 && !AnyShown(known[^1].End, end))
            known[^1] = (known[^1].Start, end);
        return known;

        bool AnyShown(DateTime start, DateTime until) => shown.Exists(s => s.At >= start && s.At < until);
    }

    private static List<GlucoseGap> Gaps(
        List<ShownReading> shown, List<(DateTime Start, DateTime End)> known, DateTime from, DateTime end, bool endsNow)
    {
        var intervals = GlucoseCadence.ReadingIntervals([.. shown.Select(s => s.Reading)]);
        var limits = new TimeSpan[shown.Count];
        for (var i = 0; i < limits.Length; i++)
            limits[i] = TimeSpan.FromMinutes(GlucoseGaps.LimitMinutes(intervals, i));

        var gaps = new List<GlucoseGap>();
        void Add(DateTime start, DateTime until, DateTime? filledAt = null, bool ongoing = false) => gaps.Add(new GlucoseGap
        {
            StartMills = start.ToMills(),
            EndMills = until.ToMills(),
            DurationMinutes = (until - start).TotalMinutes,
            FilledAtMills = filledAt?.ToMills(),
            Ongoing = ongoing,
        });

        if (known.Count > 0 && known[0].Start < shown[0].At && shown[0].At - known[0].Start > limits[0])
            Add(known[0].Start, shown[0].At);
        for (var i = 0; i + 1 < shown.Count; i++)
        {
            if (shown[i + 1].At - shown[i].At > limits[i])
                Add(shown[i].At, shown[i + 1].At);
        }
        if (known.Count > 0 && known[^1].End == end && end - shown[^1].At > limits[^1])
            Add(shown[^1].At, end, ongoing: endsNow);

        foreach (var span in known)
        {
            var first = shown.FindIndex(s => s.At >= span.Start);
            var last = shown.FindLastIndex(s => s.At < span.End);
            for (var i = first; i >= 0 && i <= last; i++)
            {
                if (shown[i].AtTheTime)
                    continue;

                var late = i;
                while (i < last && !shown[i + 1].AtTheTime && shown[i + 1].At - shown[i].At <= limits[i])
                    i++;

                var start = late > first && shown[late].At - shown[late - 1].At <= limits[late - 1] ? shown[late - 1].At
                    : late == first && shown[late].At - span.Start <= limits[late] ? span.Start
                    : shown[late].At;
                var until = i < last && shown[i + 1].At - shown[i].At <= limits[i] ? shown[i + 1].At
                    : i == last && span.End - shown[i].At <= limits[i] ? span.End
                    : shown[i].At;
                if (until - start > limits[late])
                    Add(start, until, FilledAt(shown.GetRange(late, i - late + 1), limits[late], start, until));
            }
        }

        return gaps;
    }

    /// <summary>
    /// The first time at which the readings of a filled stretch that had arrived left no gap in it, so one straggler
    /// does not move it. Each reading takes the earliest time that a chain of arrived readings reaches it.
    /// </summary>
    private static DateTime FilledAt(List<ShownReading> late, TimeSpan limit, DateTime start, DateTime until)
    {
        var reached = new DateTime[late.Count];
        for (var i = 0; i < late.Count; i++)
        {
            var before = i == 0 || late[i].At - start <= limit ? DateTime.MinValue : reached[i - 1];
            for (var j = i - 2; j >= 0 && late[i].At - late[j].At <= limit; j--)
                before = TimeBounds.Earlier(before, reached[j]);
            reached[i] = TimeBounds.Later(before, late[i].ArrivedAt);
        }

        var filled = reached[^1];
        for (var j = late.Count - 2; j >= 0 && until - late[j].At <= limit; j--)
            filled = TimeBounds.Earlier(filled, reached[j]);
        return filled;
    }
}
