using FluentAssertions;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="ConnectorResetJobRepository"/> over SQLite: a job's record is stored once per id and
/// read back from any tenant's scope, since the table is operator metadata.
/// </summary>
public class ConnectorResetJobRepositoryTests : IDisposable
{
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public ConnectorResetJobRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "home");
    }

    public void Dispose() => _db.Dispose();

    private ConnectorResetJobRepository Jobs(Guid tenant) =>
        new(new TestNocturneDbContextFactory(_db.CreateContext(tenant)));

    private static readonly DateTime Created = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);

    private ConnectorResetJobRecord Pending(DateTime? created = null) => new(
        Guid.CreateVersion7(), _tenant, "home", "Pending", created ?? Created, null, null, null, 2, 0, "[]", "{}");

    private async Task<ConnectorResetJobRecord> StartedAsync(ConnectorResetJobRecord job)
    {
        await Jobs(_tenant).StartAsync(job, "a-job", CancellationToken.None);
        return job;
    }

    [Fact]
    public async Task AJobIsStoredOnce_AndAdvancedInPlace()
    {
        (await Jobs(_tenant).FindAsync(Guid.CreateVersion7(), CancellationToken.None)).Should().BeNull();
        var pending = await StartedAsync(Pending());
        var failed = pending with
        {
            State = "Failed",
            StartedAt = Created.AddMinutes(1),
            CompletedAt = Created.AddMinutes(2),
            ErrorMessage = "boom",
            CompletedConnectors = 2,
            ConnectorsJson = """[{"ConnectorName":"dexcom"}]""",
            Interruptions = 1,
        };

        (await Jobs(Guid.Empty).AdvanceAsync(failed, CancellationToken.None)).Should().BeTrue();

        (await Jobs(Guid.Empty).FindAsync(pending.Id, CancellationToken.None)).Should().Be(failed with { Revision = 1 });
        using var db = _db.CreateContext();
        db.ConnectorResetJobs.Should().ContainSingle();
    }

    [Fact]
    public async Task AHolderBehindTheRecord_WritesNothing()
    {
        var job = await StartedAsync(Pending());
        await Jobs(_tenant).AdvanceAsync(job with { State = "Running" }, CancellationToken.None);

        (await Jobs(_tenant).AdvanceAsync(job with { State = "Completed" }, CancellationToken.None)).Should().BeFalse();

        (await Jobs(_tenant).FindAsync(job.Id, CancellationToken.None))!.State.Should().Be("Running");
    }

    [Fact]
    public async Task AnEndedJob_IsNeitherAdvancedNorEndedAgain()
    {
        var job = await StartedAsync(Pending());
        var ended = Created.AddMinutes(1);

        (await Jobs(_tenant).EndAsync(job.Id, ConnectorResetJobState.Cancelled, null, ended, CancellationToken.None)).Should().BeTrue();
        (await Jobs(_tenant).EndAsync(job.Id, ConnectorResetJobState.Failed, "late", ended, CancellationToken.None)).Should().BeFalse();
        (await Jobs(_tenant).AdvanceAsync(job with { State = "Running", Revision = 1 }, CancellationToken.None)).Should().BeFalse();

        (await Jobs(_tenant).FindAsync(job.Id, CancellationToken.None)).Should().Be(
            job with { State = "Cancelled", CompletedAt = ended, Revision = 1 });
    }

    [Fact]
    public async Task TheOldestLiveJob_IsTheTenantsOwn_WithARequest()
    {
        await StartedAsync(Pending(Created.AddMinutes(-3)) with { State = "Completed" });
        await StartedAsync(Pending(Created.AddMinutes(-2)) with { RequestJson = null });
        await StartedAsync(Pending(Created.AddMinutes(1)));
        var oldest = await StartedAsync(Pending());

        (await Jobs(_tenant).OldestLiveAsync(_tenant, CancellationToken.None)).Should().Be(oldest);
        (await Jobs(_tenant).OldestLiveAsync(Guid.CreateVersion7(), CancellationToken.None)).Should().BeNull();
    }

    private ConnectorResetJobRecord Reimport(DateTime created) =>
        Pending(created) with { RequestJson = null, RecorrectionJson = """{"glooko":"2026-01-01T00:00:00Z"}""" };

    private Task<ConnectorResetJobRecord> StartReimportAsync(ConnectorResetJobRecord job) =>
        Jobs(_tenant).StartRecorrectionAsync(job, "a-job", CancellationToken.None);

    [Fact]
    public async Task AReimport_IsStoredOnlyWhileNoneIsLive()
    {
        var first = Reimport(Created);

        (await StartReimportAsync(first)).Should().Be(first);
        (await StartReimportAsync(Reimport(Created.AddMinutes(1)))).Should().Be(first);

        await Jobs(_tenant).EndAsync(first.Id, ConnectorResetJobState.Failed, null, Created, CancellationToken.None);
        var second = Reimport(Created.AddMinutes(2));
        (await StartReimportAsync(second)).Should().Be(second);
        using var db = _db.CreateContext();
        db.ConnectorResetJobs.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheLatestReimport_IsTheLiveOne_ElseTheLastStarted_AndNoReset()
    {
        (await Jobs(_tenant).LatestRecorrectionAsync(_tenant, CancellationToken.None)).Should().BeNull();
        await StartedAsync(Pending(Created.AddHours(1)));
        var older = Reimport(Created.AddMinutes(1)) with { State = "Completed" };
        var last = Reimport(Created.AddMinutes(2)) with { State = "Failed" };
        await StartReimportAsync(last);
        await StartReimportAsync(older);

        (await Jobs(_tenant).LatestRecorrectionAsync(_tenant, CancellationToken.None)).Should().Be(last);

        // Started by a process whose clock is behind.
        var live = await StartReimportAsync(Reimport(Created));
        (await Jobs(_tenant).LatestRecorrectionAsync(_tenant, CancellationToken.None)).Should().Be(live);
        (await Jobs(_tenant).LatestRecorrectionAsync(Guid.CreateVersion7(), CancellationToken.None)).Should().BeNull();
    }
}
