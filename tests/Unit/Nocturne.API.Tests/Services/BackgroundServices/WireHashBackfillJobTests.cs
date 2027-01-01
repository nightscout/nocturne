using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>Where the job reads from, over a backfill of three tables whose first has <see cref="Pages"/> windows.</summary>
[Trait("Category", "Unit")]
public class WireHashBackfillJobTests
{
    private const int Tables = 3;
    private const int Pages = 2;

    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly WireHashBackfillPosition Beginning = WireHashBackfillPosition.Start;

    private readonly RecordingBackfill _backfill = new();

    [Fact]
    public async Task After_both_walks_each_table_is_read_from_a_day_before_the_last_run_in_one_run()
    {
        var lastRun = Now.AddDays(-9);

        var next = await RunAsync(new JobCursor(At: lastRun, Page: -1), stepsPerRun: 1);

        var from = lastRun.AddDays(-1).UtcDateTime;
        _backfill.Read.Where(p => p.After == Guid.Empty).Should().Equal(
            Enumerable.Range(0, Tables + 1).Select(table => new WireHashBackfillPosition(table, from, Guid.Empty)),
            "the last is the blocks of erased treatments");
        _backfill.Read.Should().HaveCount(Tables + 1 + Pages);
        next.Should().Be(JobOutcome.Resume(new JobCursor(At: Now, Page: -1), Now.AddDays(1)));
    }

    [Fact]
    public async Task Two_whole_walks_a_day_apart_come_first()
    {
        var second = (await RunAsync(null, stepsPerRun: 20)).Should().BeOfType<JobOutcome.Resumed>().Subject;
        second.NextDueAt.Should().Be(Now.AddDays(1));
        _backfill.Read[0].Should().Be(Beginning);
        _backfill.Read.Clear();

        var after = await RunAsync(second.Cursor, stepsPerRun: 1);

        _backfill.Read.Where(p => p.After == Guid.Empty).Should().OnlyContain(p => p.At == Beginning.At);
        after.Should().Be(JobOutcome.Resume(new JobCursor(At: Now, Page: -1), Now.AddDays(1)));
    }

    /// <summary>
    /// A rollback that stopped an earlier version in its second walk: what was written meanwhile can be in a table that walk
    /// had passed.
    /// </summary>
    [Fact]
    public async Task A_second_walk_stopped_part_way_starts_again_at_the_first_table()
    {
        await RunAsync(new JobCursor(At: Now.AddDays(-20), Id: Guid.NewGuid(), Page: ~2), stepsPerRun: 1);

        _backfill.Read[0].Should().Be(Beginning);
        _backfill.Read.Where(p => p.After == Guid.Empty).Should().HaveCount(Tables + 1).And.OnlyContain(p => p.At == Beginning.At);
    }

    private Task<JobOutcome> RunAsync(JobCursor? cursor, int stepsPerRun) =>
        new WireHashBackfillJob(NullLogger<WireHashBackfillJob>.Instance, stepsPerRun).RunAsync(
            new JobRun(
                new TenantContext(Guid.NewGuid(), "t", "T", true, false), cursor, 0,
                new ServiceCollection().AddSingleton<IWireHashBackfill>(_backfill).BuildServiceProvider(), Now),
            default);

    private sealed class RecordingBackfill : IWireHashBackfill
    {
        public List<WireHashBackfillPosition> Read { get; } = [];

        public Task<WireHashBackfillStep> RunAsync(WireHashBackfillPosition position, CancellationToken ct = default)
        {
            Read.Add(position);
            if (position.Table == Tables)
                return Task.FromResult(new WireHashBackfillStep(null, 0));

            var inTable = Read.Count(p => p.Table == position.Table);
            return Task.FromResult(new WireHashBackfillStep(
                position.Table == 0 && inTable <= Pages
                    ? position with { At = position.At.AddMinutes(1), After = Guid.NewGuid() }
                    : WireHashBackfillPosition.Start with { Table = position.Table + 1 },
                0));
        }
    }
}
