using System.Diagnostics;
using FluentAssertions;
using Nocturne.Core.Models.Analytics;
using Xunit;

namespace Nocturne.Core.Models.Tests.Analytics.SensorIntegrity;

/// <summary>The detector's cost follows the readings, however densely they lie and however many clusters they form.</summary>
[Trait("Category", "Unit")]
public class SensorIntegrityDetectorDenseSeriesTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Readings_a_few_milliseconds_apart_are_read_in_linear_time()
    {
        const int count = 200_000;
        var times = Enumerable.Range(0, count).Select(i => Start.AddMilliseconds(i * 10)).ToList();
        var glucose = Enumerable.Range(0, count).Select(i => i % 2 == 0 ? 100.0 : 180.0).ToList();

        var watch = Stopwatch.StartNew();
        SensorIntegrityDetector.DetectClusters(times, glucose);

        // A window here holds every reading: one pass per window is 40 billion steps.
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    /// <summary>Readings stored in mmol/L give deltas in fractions, whose sum depends on how it is added up.</summary>
    [Fact]
    public void A_ratio_on_its_threshold_is_the_one_the_deltas_of_its_window_give()
    {
        double[] window = [0, 0.1, 0.3, 0.2, 0.4, 0.1, 0.3];
        var glucose = Enumerable.Repeat(1e6, 1).Concat(Enumerable.Range(0, 70).Select(i => 100 + window[i % window.Length])).ToList();
        var times = glucose.Select((_, i) => Start.AddMinutes(5 * i)).ToList();
        var deltas = Enumerable.Range(glucose.Count - 6, 6).Select(i => Math.Abs(glucose[i] - glucose[i - 1])).ToList();
        var path = deltas.Aggregate(0.0, (sum, step) => sum + step);
        var ratio = (path - Math.Abs(glucose[^1] - glucose[^6])) / path;

        var clusters = SensorIntegrityDetector.DetectClusters(times, glucose, new DetectorConfig
        {
            MinReversals = 1, MinAmp = 0.05, IncoherenceRatioThreshold = ratio, MinClusterMinutes = 0,
        });

        clusters.Should().NotBeEmpty();
        clusters[^1].End.Should().Be(times[^1]);
    }

    [Fact]
    public void Clusters_in_reach_of_a_neighbour_form_one_chain_and_a_distant_one_stands_alone()
    {
        var (times, glucose) = (new List<DateTime>(), new List<double>());
        void Yoyo(DateTime from)
        {
            for (var i = 0; i < 24; i++)
            {
                times.Add(from.AddMinutes(5 * i));
                glucose.Add(i % 2 == 0 ? 100 : 180);
            }

            for (var i = 24; i < 36; i++)
            {
                times.Add(from.AddMinutes(5 * i));
                glucose.Add(120);
            }
        }

        Yoyo(Start);
        Yoyo(Start.AddHours(3));
        Yoyo(Start.AddHours(6));
        Yoyo(Start.AddDays(3));

        var clusters = SensorIntegrityDetector.DetectClusters(
            times, glucose, new DetectorConfig { ChainRadiusMinutes = 90 });

        clusters.Select(c => c.Diagnostics.ChainSize).Should().Equal(3, 3, 3, 1);
    }

    [Fact]
    public void The_doses_of_a_cluster_are_those_from_its_first_reading_to_its_last()
    {
        var times = Enumerable.Range(0, 60).Select(i => Start.AddMinutes(5 * i)).ToList();
        var glucose = Enumerable.Range(0, 60).Select(i => i >= 40 ? 60.0 : i % 2 == 0 ? 100.0 : 180.0).ToList();
        var cluster = SensorIntegrityDetector.DetectClusters(times, glucose).Should().ContainSingle().Subject;
        InsulinDose At(DateTime time) => new() { Time = time, Units = 1 };

        var hypo = SensorIntegrityDetector.FindHypoEvents(
            [cluster with { End = times[39], Confidence = ClusterConfidence.High }], times, glucose, insulin:
            [
                At(times[39].AddTicks(1)), At(times[39]), At(cluster.Start), At(cluster.Start.AddTicks(-1)),
            ]).Should().ContainSingle().Subject;

        hypo.InsulinDuringCluster.Select(d => d.Time).Should().Equal(cluster.Start, times[39]);
        hypo.NadirTime.Should().Be(times[40]);
    }
}
