using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     A crawl reads newest first and the next run resumes from the newest record stored, so whatever a run leaves
///     unread is lost unless the crawl state says so. Each test stops a run somewhere and lets the later ones finish.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorCrawlRecoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    public class TestConfig : BaseConnectorConfiguration;

    /// <summary>Hourly records, newest first, the newest <paramref name="hoursAgo"/> hours before now.</summary>
    private static DateTime[] Hourly(int count, int hoursAgo = 1) =>
        [.. Enumerable.Range(hoursAgo, count).Select(hour => Now.UtcDateTime.AddHours(-hour))];

    [Fact]
    public async Task AFirstSyncWhoseFirstPageIsStoredInPart_IsFinishedByTheNextRun()
    {
        var probe = new Probe { Source = Hourly(25), RefusesPublish = 1, StoresOfARefusedPage = 1 };
        await probe.RunAsync();

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ASecondRefusalOfANewerFirstPage_LeavesTheRecordsBetweenTheTwoToALaterRun()
    {
        var probe = new Probe { Source = Hourly(5, hoursAgo: 40), RefusesPublish = 1 };
        await probe.RunAsync();
        probe.Source = Hourly(44);
        probe.StoresOfARefusedPage = 1;
        await probe.RunAsync();

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACatchUpWhoseFirstPageIsStoredInPart_IsFinishedByTheNextRun(bool publishThrows)
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 30));
        probe.Source = Hourly(34);
        (probe.RefusesPublish, probe.StoresOfARefusedPage, probe.PublishThrows) = (1, 1, publishThrows);
        await probe.RunAsync();

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ARefusedPageInTheMiddleOfACrawl_EndsItThere_AndIsReadAgain()
    {
        var probe = new Probe { Source = Hourly(35), RefusesPublish = 2 };
        await probe.RunAsync();
        probe.Stored.Should().HaveCount(Probe.PageSize);

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ASecondCatchUpThatIsRefused_KeepsWhatTheFirstOneOwed()
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 60));
        foreach (var hoursAgo in new[] { 40, 1 })
        {
            probe.Source = Hourly(65 - hoursAgo, hoursAgo);
            (probe.RefusesPublish, probe.StoresOfARefusedPage) = (1, 1);
            (await probe.RunAsync()).Success.Should().BeFalse("the store refused the newest page");
        }

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ACatchUpThatFinishes_KeepsTheOlderOwedRangeUntilThatIsRead()
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 60));
        probe.Source = Hourly(25, hoursAgo: 40);
        (probe.RefusesPublish, probe.StoresOfARefusedPage) = (1, 1);
        await probe.RunAsync();

        probe.Source = Hourly(64);
        (probe.RefusesPublish, probe.StoresOfARefusedPage) = (5, 0);
        await probe.RunAsync();
        probe.Stored.Should().Contain(Hourly(39)).And.NotContain(Hourly(1, hoursAgo: 50), "the owed range is refused");

        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    /// <summary>A stopped process runs no clean-up, so the range has to be recorded before the crawl goes on.</summary>
    [Theory]
    [InlineData(Probe.PageSize, true)]
    [InlineData(Probe.PageSize - 1, false)]
    public async Task AProcessStoppedInACatchUp_LeavesTheUnreadRangeRecorded(int firstPage, bool beforeTheSecondPageArrives)
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 30));
        probe.Source = Hourly(34);
        probe.FirstPageSize = firstPage;
        await probe.RunUntilKilledAsync(beforeTheSecondPageArrives);
        probe.Stored.Should().HaveCount(5 + firstPage);

        probe.FirstPageSize = Probe.PageSize;
        await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ACatchUpIsReadToItsEndWhateverTheBackfillBudget()
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 40));
        probe.Source = Hourly(44);
        probe.BackfillBudget = TimeSpan.Zero;

        await probe.RunAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryStoppedByTheBackfillBudget_IsReadToItsEndByLaterRuns(bool owedByACatchUp)
    {
        var probe = owedByACatchUp ? await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 40)) : new Probe();
        probe.Source = Hourly(44);
        if (owedByACatchUp)
        {
            (probe.RefusesPublish, probe.StoresOfARefusedPage) = (1, 1);
            await probe.RunAsync();
        }

        probe.BackfillBudget = TimeSpan.Zero;
        for (var run = 0; run < 6; run++)
            await probe.RunCleanAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task ASourceThatFailsAfterOnePageEachTime_IsStillReadToTheEndOfTheOwedRange()
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 40));
        probe.Source = Hourly(44);
        (probe.RefusesPublish, probe.StoresOfARefusedPage) = (1, 1);
        await probe.RunAsync();

        (probe.RefusesPublish, probe.FailsAtPage) = (0, 2);
        for (var run = 0; run < 6; run++)
            await probe.RunAsync();

        probe.Stored.Should().BeEquivalentTo(probe.Source);
    }

    [Fact]
    public async Task AFinishedFirstSyncLeavesOnlyHowFarItReached()
    {
        var probe = new Probe { Source = Hourly(25) };

        await probe.RunAsync();

        probe.State.Resume.Should().Equal(new Dictionary<string, DateTime> { ["Records.Through"] = probe.Source[0] });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-48)]
    public async Task ACatchUpFromAtOrBelowWhatWasReached_MovesTheReachMarkToTheNewestRecord(int? fromHours)
    {
        var probe = await Probe.WithHistoryAsync(Hourly(5, hoursAgo: 20));
        probe.Source = Hourly(24);

        await probe.RunAsync(new SyncRequest { From = fromHours is { } hours ? Now.UtcDateTime.AddHours(hours) : null });

        probe.State.Resume["Records.Through"].Should().Be(probe.Source[0]);
    }

    [Fact]
    public async Task ResumedHistoryDoesNotMoveTheReachMarkBack()
    {
        var probe = new Probe { Source = Hourly(35), BackfillBudget = TimeSpan.Zero };
        await probe.RunAsync();
        probe.State.Resume["Records"].Should().Be(probe.Source[9], "the rest is owed");

        await probe.RunAsync();

        probe.State.Resume["Records"].Should().BeBefore(probe.Source[9], "the run read more of it");
        probe.State.Resume["Records.Through"].Should().Be(probe.Source[0]);
    }

    [Fact]
    public async Task ARangeThatEndsInThePast_DoesNotMoveTheReachMarkBack()
    {
        var probe = await Probe.WithHistoryAsync(Hourly(35));

        await probe.RunAsync(new SyncRequest { To = probe.Source[20] });

        probe.State.Resume["Records.Through"].Should().Be(probe.Source[0]);
    }

    [Fact]
    public async Task ARunThatAlsoReadsOwedHistory_ReportsTheOldestRecordOfBoth()
    {
        var probe = new Probe { Source = Hourly(35), BackfillBudget = TimeSpan.Zero };
        await probe.RunAsync();

        probe.BackfillBudget = TimeSpan.FromMinutes(1);
        await probe.RunAsync();

        probe.Oldest.Should().Be(probe.Source[^1]);
    }

    [Fact]
    public void BackfillLeavesHalfOfARunToTheTypesAfterIt() =>
        ConnectorRunLimits.BackfillBudgetFor(TimeSpan.FromMinutes(3)).Should().Be(TimeSpan.FromSeconds(90));

    /// <summary>One collection of records that are their own time, stored once each, whose watermark is the newest stored.</summary>
    private sealed class Probe() : BaseConnectorService<TestConfig>(
        new HttpClient(),
        new ConnectorServerResolver<TestConfig>(null, null, null),
        NullLogger<Probe>.Instance,
        new RecordingRetryDelayStrategy(),
        new FakeTimeProvider(Now),
        new StoringConnectorPublisher(new InMemoryConnectorStateStore()))
    {
        public const int PageSize = 10;

        private int _published;
        private bool _killed;
        private (bool BeforeTheSecondPage, Dictionary<string, DateTime>? State)? _kill;

        public DateTime[] Source { get; set; } = [];
        public HashSet<DateTime> Stored { get; } = [];
        public DateTime? Oldest { get; private set; }

        /// <summary>The publish of a run that the store refuses, counted from 1.</summary>
        public int RefusesPublish { get; set; }
        public int StoresOfARefusedPage { get; set; }
        public bool PublishThrows { get; set; }

        /// <summary>The page of each crawl that the source fails to serve, counted from 1.</summary>
        public int FailsAtPage { get; set; }
        public int FirstPageSize { get; set; } = PageSize;

        public InMemoryConnectorStateStore State => (InMemoryConnectorStateStore)Publisher!.State;

        protected override string ConnectorSource => "probe-connector";
        public override string ServiceName => "Probe";
        public override List<SyncDataType> SupportedDataTypes => [SyncDataType.Glucose];

        public static async Task<Probe> WithHistoryAsync(DateTime[] source)
        {
            var probe = new Probe { Source = source };
            (await probe.RunAsync()).Success.Should().BeTrue();
            return probe;
        }

        public Task<SyncResult> RunAsync(SyncRequest? request = null)
        {
            _published = 0;
            return request is null
                ? SyncDataAsync(new TestConfig(), CancellationToken.None)
                : SyncDataAsync(request, new TestConfig(), CancellationToken.None);
        }

        public async Task RunCleanAsync()
        {
            (RefusesPublish, StoresOfARefusedPage, PublishThrows, FailsAtPage) = (0, 0, false, 0);
            (await RunAsync()).Success.Should().BeTrue();
        }

        public async Task RunUntilKilledAsync(bool beforeTheSecondPage)
        {
            _kill = (beforeTheSecondPage, null);
            await RunAsync();
            _killed.Should().BeTrue();
            State.Resume.Clear();
            foreach (var (key, at) in _kill.Value.State!)
                State.Resume[key] = at;
            _kill = null;
        }

        private void Kill()
        {
            _kill = _kill!.Value with { State = new Dictionary<string, DateTime>(State.Resume) };
            _killed = true;
            throw new InvalidOperationException("The process stopped.");
        }

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            DateTime? watermark = Stored.Count == 0 ? null : Stored.Max() - CatchUpOverlap;
            var from = await ResumeFromAsync(request, () => ResumePointAsync("Records", watermark, cancellationToken));
            var outcome = await CrawlAndPublishAsync<DateTime>(
                "Records", from, request.To,
                (pageFrom, pageTo) => PagesAsync(pageFrom, pageTo, cancellationToken),
                timeOf: at => at,
                PublishAsync,
                PageSize,
                cancellationToken);
            Oldest = outcome.Oldest;
            return new SyncResult { Success = outcome.Success };
        }

        private Task<bool> PublishAsync(DateTime[] page)
        {
            _published++;
            if (_kill is { BeforeTheSecondPage: false } && _published == 2)
                Kill();

            if (_published != RefusesPublish)
            {
                Stored.UnionWith(page);
                return Task.FromResult(true);
            }

            Stored.UnionWith(page.Take(StoresOfARefusedPage));
            return PublishThrows ? throw new InvalidOperationException("The store is down.") : Task.FromResult(false);
        }

        private async IAsyncEnumerable<DateTime[]> PagesAsync(
            DateTime? from, DateTime? to, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            DateTime[] left =
                [.. Source.Where(at => (from is null || at >= from) && (to is null || at <= to)).OrderByDescending(at => at)];
            for (var number = 1; left.Length > 0; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_kill is { BeforeTheSecondPage: true } && number == 2)
                    Kill();
                if (number == FailsAtPage)
                    throw new InvalidOperationException("The source failed.");

                var size = number == 1 ? FirstPageSize : PageSize;
                yield return [.. left.Take(size)];
                left = [.. left.Skip(size)];
            }
        }
    }
}
