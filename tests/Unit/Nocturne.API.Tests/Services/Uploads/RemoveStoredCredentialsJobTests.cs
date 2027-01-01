using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Uploads;

namespace Nocturne.API.Tests.Services.Uploads;

/// <summary>The walk of the job over two tables of one row each: what a cursor holds, and when a pass is the last.</summary>
[Trait("Category", "Unit")]
public class RemoveStoredCredentialsJobTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Sweep(int holdingTable) : IStoredCredentialSweep
    {
        public List<(int Table, bool First)> Reads { get; } = [];

        public bool Holds { get; set; } = holdingTable >= 0;

        public int TableCount => 2;

        public Task<StoredCredentialPage> ReadAsync(int table, StoredCredentialPosition? after, int pageSize, CancellationToken ct = default)
        {
            Reads.Add((table, after is null));
            return Task.FromResult(after is null
                ? new StoredCredentialPage(new(At, Row), Holds && table == holdingTable ? [Row] : [], [])
                : new StoredCredentialPage(null, [], []));
        }

        public Task<int> RemoveAsync(int table, StoredCredentialPage page, CancellationToken ct = default)
        {
            Holds = false;
            return Task.FromResult(page.Holding.Count);
        }
    }

    private static readonly Guid Row = Guid.CreateVersion7();

    private static async Task<int> RunAsync(Sweep sweep, int pagesPerRun)
    {
        using var services = new ServiceCollection().AddSingleton<IStoredCredentialSweep>(sweep).BuildServiceProvider();
        var job = new RemoveStoredCredentialsJob(null!, NullLogger<RemoveStoredCredentialsJob>.Instance, pagesPerRun);
        JobCursor? cursor = null;
        for (var runs = 1; runs < 50; runs++)
        {
            var outcome = await job.RunAsync(
                new JobRun(new TenantContext(Guid.CreateVersion7(), "site", "Site", true, false), cursor, 0, services, At), default);
            if (outcome == JobOutcome.Done)
                return runs;
            cursor = ((JobOutcome.Resumed)outcome).Cursor;
        }

        throw new InvalidOperationException("The job did not finish.");
    }

    /// <summary>A row an older replica writes behind the walk during a deploy is found by the second pass.</summary>
    [Theory]
    [InlineData(20, 0)]
    [InlineData(20, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 0)]
    public async Task APassThatRemovedSomething_IsFollowedByOneThatRemovesNothing(int pagesPerRun, int holdingTable)
    {
        var sweep = new Sweep(holdingTable);

        await RunAsync(sweep, pagesPerRun);

        (int, bool)[] pass = [(0, true), (0, false), (1, true), (1, false)];
        sweep.Reads.Should().Equal([.. pass, .. pass]);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(1)]
    public async Task APassThatRemovedNothing_IsTheLast(int pagesPerRun)
    {
        var sweep = new Sweep(holdingTable: -1);

        await RunAsync(sweep, pagesPerRun);

        sweep.Reads.Should().HaveCount(4);
    }
}
