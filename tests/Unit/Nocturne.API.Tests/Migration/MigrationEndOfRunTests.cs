using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A run is stopped from outside while its last collection is being read, and that collection then
/// fails with a fault that is not a cancellation. The run's end must still honour the stop.
/// </summary>
public class MigrationEndOfRunTests
{
    private const string ProfileBody = """[{"_id":"p1","defaultProfile":"Default"}]""";

    private static StartMigrationRequest Request() => new()
    {
        Mode = MigrationMode.Api,
        NightscoutUrl = "https://example-nightscout.invalid",
        NightscoutApiSecret = "synthetic-secret",
        Collections = ["profile"],
    };

    private static async Task<MigrationRunEntity> RunRecordAsync(IServiceProvider provider, Guid? jobId = null)
    {
        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        return jobId is { } id
            ? await db.MigrationRuns.AsNoTracking().SingleAsync(r => r.Id == id)
            : await db.MigrationRuns.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task A_cancel_made_while_the_last_collection_fails_ends_the_run_cancelled()
    {
        MigrationJob? job = null;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));
        var cancelledAt = time.GetUtcNow().UtcDateTime;
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/profile.json", ProfileBody),
            profileOutcome: _ =>
            {
                job!.Cancel();
                time.Advance(TimeSpan.FromMinutes(1));
                throw new InvalidOperationException("The profile could not be stored.");
            });

        var status = await MigrationJobHarness.RunAsync(provider, j => job = j, ["profile"], time: time);

        status.State.Should().Be(MigrationJobState.Cancelled);
        status.CompletedAt.Should().Be(cancelledAt, "the end of the run keeps the time the cancel was made");
        (await RunRecordAsync(provider)).State.Should().Be(nameof(MigrationJobState.Cancelled));
    }

    [Fact]
    public async Task A_host_stop_made_while_the_last_collection_fails_leaves_the_run_live_to_go_on()
    {
        using var stop = new CancellationTokenSource();
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/profile.json", ProfileBody),
            profileOutcome: _ =>
            {
                stop.Cancel();
                throw new InvalidOperationException("The profile could not be stored.");
            });
        var tenant = MigrationJobHarness.NewTenant();
        var service = MigrationJobHarness.CreateService(provider);
        var job = await service.StartMigrationAsync(Request(), tenant, starter: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSliceAsync(tenant, stop.Token));

        var stopped = await RunRecordAsync(provider, job.Id);
        stopped.State.Should().Be(nameof(MigrationJobState.Running));
        stopped.RequestEncrypted.Should().NotBeNull("a live run keeps what it needs to go on");
        stopped.Checkpoint.Should().NotBeNull("a live run stores where to go on from");

        await MigrationJobHarness.RunToEndAsync(MigrationJobHarness.CreateService(provider), tenant);

        (await RunRecordAsync(provider, job.Id)).State.Should().Be(nameof(MigrationJobState.Completed));
    }
}
