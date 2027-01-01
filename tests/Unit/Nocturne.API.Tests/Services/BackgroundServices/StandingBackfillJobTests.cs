using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>Where a job reads from, over a backfill of three tables whose first has <see cref="Pages"/> windows.</summary>
[Trait("Category", "Unit")]
public class StandingBackfillJobTests
{
    private const int Tables = 3;
    private const int Pages = 2;

    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TableWalkPosition Beginning = TableWalkPosition.Start;

    private readonly RecordingBackfill _backfill = new();

    [Fact]
    public async Task After_both_walks_each_table_is_read_from_a_day_before_the_last_run_in_one_run()
    {
        var lastRun = Now.AddDays(-9);

        var next = await RunAsync(new JobCursor(At: lastRun, Page: -1), stepsPerRun: 1);

        var from = lastRun.AddDays(-1).UtcDateTime;
        _backfill.Positions.Where(p => p.After == Guid.Empty).Should().Equal(
            Enumerable.Range(0, Tables + 1).Select(table => new TableWalkPosition(table, from, Guid.Empty)),
            "the last is the blocks of erased treatments");
        _backfill.Positions.Should().HaveCount(Tables + 1 + Pages);
        next.Should().Be(JobOutcome.Resume(new JobCursor(At: Now, Page: -1), Now.AddDays(1)));
    }

    [Fact]
    public async Task Two_whole_walks_a_day_apart_come_first()
    {
        var second = (await RunAsync(null, stepsPerRun: 20)).Should().BeOfType<JobOutcome.Resumed>().Subject;
        second.NextDueAt.Should().Be(Now.AddDays(1));
        _backfill.Positions[0].Should().Be(Beginning);
        _backfill.Positions.Clear();

        var after = await RunAsync(second.Cursor, stepsPerRun: 1);

        _backfill.Positions.Where(p => p.After == Guid.Empty).Should().OnlyContain(p => p.At == Beginning.At);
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

        _backfill.Positions[0].Should().Be(Beginning);
        _backfill.Positions.Where(p => p.After == Guid.Empty).Should().HaveCount(Tables + 1).And.OnlyContain(p => p.At == Beginning.At);
    }

    /// <summary>At a start the rows of every tenant come due for each of these jobs at once.</summary>
    [Fact]
    public void One_process_runs_one_of_these_jobs_at_a_time_and_each_is_due_at_its_start()
    {
        IScheduledJob[] jobs =
        [
            new WireHashBackfillJob(NullLogger<WireHashBackfillJob>.Instance),
            new TrioTargetBackfillJob(NullLogger<TrioTargetBackfillJob>.Instance),
            new LegacyIdCaseBackfillJob(NullLogger<LegacyIdCaseBackfillJob>.Instance),
            new LegacyIdCaseProfileBackfillJob(NullLogger<LegacyIdCaseProfileBackfillJob>.Instance),
        ];

        jobs.Should().OnlyContain(j => j.IsDueAtStart && j.MaxConcurrency == 1);
        jobs.Select(j => j.ConcurrencyGroup).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_reports_only_the_windows_that_changed_something()
    {
        await RunAsync(null, stepsPerRun: 20);
        _backfill.Reported.Should().BeNull();

        _backfill.Changes = 3;
        await RunAsync(null, stepsPerRun: 20);

        _backfill.Reported.Should().Be(3);
    }

    private Task<JobOutcome> RunAsync(JobCursor? cursor, int stepsPerRun) =>
        new ProbeJob(_backfill, stepsPerRun).RunAsync(
            new JobRun(
                new TenantContext(Guid.NewGuid(), "t", "T", true, false), cursor, 0,
                new ServiceCollection().BuildServiceProvider(), Now),
            default);

    private sealed class ProbeJob(RecordingBackfill backfill, int stepsPerRun) : StandingBackfillJob<TableWalkStep>(stepsPerRun)
    {
        public override string Name => "probe";

        protected override Task<TableWalkStep> StepAsync(JobRun run, TableWalkPosition position, CancellationToken ct) =>
            Task.FromResult(backfill.Read(position));

        protected override void Report(JobRun run, IReadOnlyList<TableWalkStep> steps) => backfill.Reported = steps.Sum(s => s.Changed);
    }

    private sealed class RecordingBackfill
    {
        public List<TableWalkPosition> Positions { get; } = [];

        /// <summary>The rows the first window changes.</summary>
        public int Changes { get; set; }

        public int? Reported { get; set; }

        public TableWalkStep Read(TableWalkPosition position)
        {
            Positions.Add(position);
            if (position.Table == Tables)
                return new TableWalkStep(null, 0);

            var changed = Changes;
            Changes = 0;
            return new TableWalkStep(
                position.Table == 0 && Positions.Count(p => p.Table == position.Table) <= Pages
                    ? position with { At = position.At.AddMinutes(1), After = Guid.NewGuid() }
                    : TableWalkPosition.Start with { Table = position.Table + 1 },
                changed);
        }
    }
}
