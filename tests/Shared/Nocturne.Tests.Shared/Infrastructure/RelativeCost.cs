using System.Diagnostics;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Proves what work costs by the cost of other work, so a loaded machine slows both and passes no limit. The two run
/// in turns and the fastest run of each counts. Compare work of about the same length where the code is right: a
/// long run is interrupted more often than a short one.
/// </summary>
public static class RelativeCost
{
    /// <summary>Into how many parts <see cref="OfOnePassAsync"/> cuts the text, and so how often work that reads all of it for each character costs that of the parts.</summary>
    private const int Parts = 32;

    private const int PassLimit = 8;

    /// <summary>The runs of each that are compared at least, so one slow run of the other work does not excuse this one.</summary>
    private const int Rounds = 3;

    /// <summary>
    /// Passes when <paramref name="scan"/> of a text of <paramref name="length"/> costs about what it costs in parts,
    /// as one pass over it does.
    /// </summary>
    /// <param name="scan">The work, for the text or one of its parts.</param>
    /// <param name="repeated">What the text repeats.</param>
    /// <param name="length">The length of the text, without <paramref name="start"/>.</param>
    /// <param name="start">What the text and each of its parts begin with.</param>
    public static Task OfOnePassAsync(Action<string> scan, string repeated, int length, string start = "")
    {
        var part = start + string.Concat(Enumerable.Repeat(repeated, length / repeated.Length / Parts));
        var whole = start + string.Concat(Enumerable.Repeat(repeated, length / repeated.Length / Parts * Parts));
        return WithinAsync(
            PassLimit,
            () => scan(whole),
            () =>
            {
                for (var i = 0; i < Parts; i++)
                    scan(part);
            });
    }

    /// <summary>
    /// Passes when <paramref name="work"/> costs at most <paramref name="times"/> what <paramref name="other"/> does. It
    /// measures again for as long as it does not, up to half of <see cref="Eventually.DefaultPatience"/>.
    /// </summary>
    public static async Task WithinAsync(double times, Action work, Action other)
    {
        var (cost, otherCost) = (TimeSpan.MaxValue, TimeSpan.MaxValue);
        using var patience = new CancellationTokenSource(Eventually.DefaultPatience / 2);

        // On a thread of its own: work that is far too slow does not end in time, and cannot be stopped.
        var measuring = Task.Factory.StartNew(
            () =>
            {
                for (var round = 1; round <= Rounds || (cost > otherCost * times && !patience.IsCancellationRequested); round++)
                {
                    otherCost = Faster(otherCost, other);
                    cost = Faster(cost, work);
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        if (await Task.WhenAny(measuring, Task.Delay(Eventually.DefaultPatience)) != measuring)
            throw new TimeoutException($"The work, or what it is compared with, did not end within {Eventually.DefaultPatience.TotalSeconds:0} s.");

        await measuring;
        if (cost > otherCost * times)
            throw new TimeoutException(
                $"The work took {cost.TotalMilliseconds:0.###} ms, more than {times} times the {otherCost.TotalMilliseconds:0.###} ms of what it is compared with.");
    }

    private static TimeSpan Faster(TimeSpan best, Action work)
    {
        var clock = Stopwatch.StartNew();
        work();
        return clock.Elapsed < best ? clock.Elapsed : best;
    }
}
