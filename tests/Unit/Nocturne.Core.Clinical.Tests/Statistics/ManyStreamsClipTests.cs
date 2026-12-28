using System.Diagnostics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// <see cref="StatisticsService.ClipOverlappingTempBasals"/> and
/// <see cref="StatisticsService.RecordsDeliveringAt"/> against the rule written out record by record, over random
/// sites of few and of many streams.
/// </summary>
public class ManyStreamsClipTests
{
    private const long Minute = 60 * 1000;
    private const long T0 = 1_750_000_200_000;

    public static TheoryData<int, int, int> Sites()
    {
        var sites = new TheoryData<int, int, int>();
        for (var seed = 0; seed < 60; seed++)
        {
            sites.Add(seed, 1 + seed % 4, 40);
            sites.Add(seed, 17 + seed % 20, 80);
        }

        return sites;
    }

    [Theory]
    [MemberData(nameof(Sites))]
    public void ThePiecesAreThoseOfTheRule(int seed, int streams, int records)
    {
        var (temps, suspensions) = Site(seed, streams, records);

        foreach (var until in new[] { T0 + 300 * Minute, T0 + 3000 * Minute })
        {
            Shape(StatisticsService.ClipOverlappingTempBasals(temps, suspensions, until))
                .Should().Equal(Shape(ByTheRule(temps, suspensions, until)));
        }
    }

    [Theory]
    [MemberData(nameof(Sites))]
    public void TheRecordsToEndAreThoseFoundByEndingOneAfterTheOther_AndOpenCopiesOfThem(int seed, int streams, int records)
    {
        var (temps, suspensions) = Site(seed, streams, records);

        foreach (var minute in new[] { 0, 30, 90, 200, 299 })
        {
            var at = T0 + minute * Minute;
            var ended = StatisticsService.RecordsDeliveringAt(temps, suspensions, at);
            var oneByOne = OneAfterTheOther(temps, suspensions, at);

            ended.Where(oneByOne.Contains).Should().Equal(oneByOne, $"at minute {minute}");
            ended.Except(oneByOne).Should().OnlyContain(t => t.EndMills == null && t.Rate == null, $"at minute {minute}");
            OneAfterTheOther([.. temps.Select(t => ended.Contains(t) ? t.WithSpan(t.StartMills, at) : t)], suspensions, at)
                .Should().BeEmpty($"at minute {minute}");
        }
    }

    [Fact]
    public void AnOpenTempThatRunsOnOnceTheRecordsOfAnotherStreamAtTheInstantAreEnded_IsEndedToo()
    {
        var at = T0 + 30 * Minute;
        var older = Open("pump-1", 20, rate: 1);
        var unknown = Open("pump-0", 30, rate: null);
        var known = Open("pump-0", 30, rate: 1);
        List<TempBasal> temps = [unknown, older, known];
        var suspensions = PumpSuspensions.Of(
        [
            new StateSpan
            {
                Id = Guid.NewGuid().ToString(),
                Category = StateSpanCategory.PumpMode,
                State = nameof(PumpModeState.Suspended),
                StartTimestamp = (T0 + 10 * Minute).ToUtcDateTime(),
            },
        ]);

        var ended = StatisticsService.RecordsDeliveringAt(temps, suspensions, at);

        ended.Should().Equal(known, older);
        OneAfterTheOther([.. temps.Select(t => ended.Contains(t) ? t.WithSpan(t.StartMills, at) : t)], suspensions, at)
            .Should().BeEmpty();

        static TempBasal Open(string device, int minute, double? rate) => new()
        {
            Id = Guid.NewGuid(), Device = device, StartTimestamp = (T0 + minute * Minute).ToUtcDateTime(), Rate = rate,
        };
    }

    [Fact]
    public void ManyOpenRecordsOfManyStreams_AreClippedInTimeThatGrowsWithTheRecords()
    {
        var temps = Enumerable.Range(0, 20_000)
            .Select(i => new TempBasal
            {
                Id = Guid.NewGuid(),
                Device = $"pump-{i}",
                StartTimestamp = (T0 + i * Minute).ToUtcDateTime(),
                Rate = i % 2 == 0 ? 1 : null,
            })
            .ToList();
        var at = T0 + 20_000 * Minute;
        var clock = Stopwatch.StartNew();

        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.None, at);
        StatisticsService.RecordsDeliveringAt(temps, PumpSuspensions.None, at);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    private static (List<TempBasal> Temps, PumpSuspensions Suspensions) Site(int seed, int streams, int records)
    {
        var random = new Random(seed);
        var temps = Enumerable.Range(0, records)
            .Select(_ =>
            {
                var start = random.Next(0, 60) * 5;
                return new TempBasal
                {
                    Id = Guid.NewGuid(),
                    Device = $"pump-{random.Next(streams)}",
                    StartTimestamp = (T0 + start * Minute).ToUtcDateTime(),
                    EndTimestamp = random.Next(3) == 0 ? null : (T0 + (start + random.Next(0, 40)) * Minute).ToUtcDateTime(),
                    Rate = random.Next(4) == 0 ? null : random.Next(0, 5),
                    OriginEvidence = random.Next(12) == 0 ? TempBasalOriginEvidence.OtherDevice : null,
                };
            })
            .ToList();
        var spans = Enumerable.Range(0, random.Next(0, 5))
            .Select(_ =>
            {
                var start = random.Next(0, 300);
                return new StateSpan
                {
                    Id = Guid.NewGuid().ToString(),
                    Category = StateSpanCategory.PumpMode,
                    State = nameof(PumpModeState.Suspended),
                    StartTimestamp = (T0 + start * Minute).ToUtcDateTime(),
                    EndTimestamp = random.Next(3) == 0 ? null : (T0 + (start + random.Next(0, 60)) * Minute).ToUtcDateTime(),
                };
            })
            .ToList();
        return (temps, PumpSuspensions.Of(spans));
    }

    private static IEnumerable<(Guid, long, long?)> Shape(IEnumerable<TempBasal> pieces) =>
        pieces.Select(p => (p.Id, p.StartMills, p.EndMills)).OrderBy(p => p.StartMills).ThenBy(p => p.Id);

    private static List<TempBasal> OneAfterTheOther(List<TempBasal> stored, PumpSuspensions suspensions, long at)
    {
        var temps = stored.ToList();
        var running = new List<TempBasal>();
        while (Next() is { } id && temps.FindIndex(t => t.Id == id && (t.EndMills is null || t.EndMills > at)) is >= 0 and var index)
        {
            running.Add(stored.Find(t => t.Id == id)!);
            temps[index] = temps[index].WithSpan(temps[index].StartMills, at);
        }

        return running;

        Guid? Next() =>
            At(suspensions) is { } piece && stored.Exists(t => t.Id == piece.Id) ? piece.Id
            : At(PumpSuspensions.None) is { } under && stored.Exists(t => t.Id == under.Id && t.EndMills is not null) ? under.Id
            : null;

        TempBasal? At(PumpSuspensions during) =>
            ByTheRule(temps, during, at + 1).Find(p => p.StartMills <= at && p.EndMills > at);
    }

    private static List<TempBasal> ByTheRule(List<TempBasal> tempBasals, PumpSuspensions suspensions, long until)
    {
        var streams = tempBasals
            .GroupBy(StatisticsService.TempBasalStreamKey)
            .Select(g => (g.Key, Temps: g.OrderBy(t => t.StartMills).ThenBy(t => t.EndMills != t.StartMills).ThenBy(t => t.Rate is not null).ToList()))
            .OrderBy(s => s.Temps.Any(t => t.OriginEvidence == TempBasalOriginEvidence.OtherDevice))
            .ThenByDescending(s => s.Temps.Count)
            .ThenBy(s => s.Temps[0].StartMills)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => s.Temps)
            .ToList();
        var result = new List<TempBasal>();
        var covered = IntervalSet.Empty;
        var endedUnknown = new List<List<(TempBasal Temp, long End)>>();
        var last = new List<(TempBasal Temp, long End)>();
        for (var rank = 0; rank < streams.Count; rank++)
        {
            var own = new List<MillsInterval>();
            endedUnknown.Add([]);
            for (var i = 0; i < streams[rank].Count; i++)
            {
                var temp = streams[rank][i];
                var end = temp.EndMills ?? long.MaxValue;
                if (temp.EndMills is null)
                {
                    end = Math.Min(until, temp.StartMills + (long)TempBasal.MaxDuration.TotalMilliseconds);
                    for (var other = 0; other < streams.Count; other++)
                    {
                        if (other != rank)
                            end = Math.Min(end, EndGivenBy(streams[other], other < rank, streams[rank], i));
                    }

                    if (temp.Rate is null)
                        end = Math.Min(end, suspensions.NextRecordedChange(temp.StartMills));
                    end = Math.Max(end, temp.StartMills);
                }

                if (i + 1 < streams[rank].Count)
                    end = Math.Min(end, streams[rank][i + 1].StartMills);
                if (temp.Rate is null)
                {
                    (temp.EndMills is null ? last : endedUnknown[rank]).Add((temp, end));
                    continue;
                }

                covered.ForEachGap(temp.StartMills, end, (from, to) => result.Add(temp.WithSpan(from, to)));
                own.Add(new MillsInterval(temp.StartMills, end));
            }

            covered = covered.Union(IntervalSet.Of(own));
        }

        foreach (var stream in endedUnknown)
        {
            var own = new List<MillsInterval>();
            foreach (var (temp, end) in stream)
            {
                var later = IntervalSet.Of(Stretches(suspensions, until).Where(s => s.Start > temp.StartMills));
                covered.ForEachGap(temp.StartMills, end, (gapStart, gapEnd) => later.ForEachGap(gapStart, gapEnd, (from, to) =>
                {
                    result.Add(temp.WithSpan(from, to));
                    own.Add(new MillsInterval(from, to));
                }));
            }

            covered = covered.Union(IntervalSet.Of(own));
        }

        foreach (var (temp, end) in suspensions.Until(until).Select(s => (s, s.EndMills!.Value)).Concat(last))
        {
            covered.ForEachGap(temp.StartMills, end, (from, to) => result.Add(temp.WithSpan(from, to)));
            covered = covered.Union(IntervalSet.Of(temp.StartMills, end));
        }

        return [.. result.OrderBy(t => t.StartMills)];
    }

    private static long EndGivenBy(List<TempBasal> other, bool wins, List<TempBasal> own, int index)
    {
        const long tolerance = 10 * Minute;
        var start = own[index].StartMills;
        if (!wins && other[0].StartMills <= start)
            return other.Find(t => t.StartMills > start + tolerance)?.StartMills ?? long.MaxValue;

        var next = other.Find(t => t.StartMills > start)?.StartMills ?? long.MaxValue;
        if (other.FindLast(t => t.StartMills <= start) is { } before)
        {
            var skew = start - before.StartMills;
            var previous = own.FindLast(t => t.StartMills < start && t.EndMills != t.StartMills);
            var isCopy = skew <= tolerance
                && (before.EndMills is null || before.EndMills > start)
                && skew < next - start
                && (previous is null || skew < before.StartMills - previous.StartMills);
            if (isCopy)
                return before.Rate is null ? Math.Min(before.EndMills ?? long.MaxValue, next) : next;
        }

        if (next == long.MaxValue || next - start > tolerance || other.FindLast(t => t.StartMills == next) is not { Rate: null } copy)
            return next;
        return Math.Min(copy.EndMills ?? long.MaxValue, other.Find(t => t.StartMills > next)?.StartMills ?? long.MaxValue);
    }

    /// <summary>The time of the suspensions; two that overlap are one, and two that only touch stay two.</summary>
    private static List<MillsInterval> Stretches(PumpSuspensions suspensions, long until)
    {
        var stretches = new List<MillsInterval>();
        foreach (var stop in suspensions.Until(until))
        {
            if (stretches.Count > 0 && stop.StartMills < stretches[^1].End)
                stretches[^1] = stretches[^1] with { End = Math.Max(stretches[^1].End, stop.EndMills!.Value) };
            else
                stretches.Add(new MillsInterval(stop.StartMills, stop.EndMills!.Value));
        }

        return stretches;
    }
}
