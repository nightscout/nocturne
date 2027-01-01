using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>The <c>wire-hash-backfill-v3</c> job, over rows whose hash columns are emptied as an older version left them.</summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class WireHashBackfillJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Hashed = "pump-history-42";
    private const string ObjectId = "65a1b2c3d4e5f60718293a4b";
    private static readonly DateTime At = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Elsewhere = At.AddYears(1);

    [Fact]
    public async Task Each_row_of_the_tenant_is_found_by_its_hash_at_any_time_once_the_job_has_run()
    {
        var (main, other) = (await TenantAsync(), await TenantAsync());
        foreach (var tenant in new[] { main, other })
        {
            await SeedAsync(tenant);
            await EmptyAsync(tenant);
            (await ResolvedAsync(tenant, Elsewhere)).Should().BeEmpty("no row near that time has the key");
            (await ResolvedAsync(tenant, At)).Should().BeEquivalentTo(Expected, "a row with no hash yet is still found near its own time");
        }

        var stamps = await StampsAsync(main);

        await RunToDoneAsync(main);

        (await ResolvedAsync(main, Elsewhere)).Should().BeEquivalentTo(Expected);
        (await StampsAsync(main)).Should().Equal(stamps, "what a row serves does not change, so history is not sent it again");
        (await ResolvedAsync(other, Elsewhere)).Should().BeEmpty("a run changes its own tenant's rows only");
    }

    /// <summary>An older version that still served wrote the row behind the first walk.</summary>
    [Fact]
    public async Task A_row_written_without_a_hash_after_the_first_walk_gets_one_in_the_second()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant);
        var emptied = false;

        await RunToDoneAsync(tenant, async resumed =>
        {
            if (emptied || resumed.NextDueAt < DateTimeOffset.UtcNow.AddHours(1))
                return;
            emptied = true;
            await EmptyAsync(tenant);
        });

        emptied.Should().BeTrue();
        (await ResolvedAsync(tenant, Elsewhere)).Should().BeEquivalentTo(Expected);
    }

    /// <summary>
    /// An older version that ran for a while after both walks, as after a rollback, stored a treatment with no hash and saved
    /// another one under a new id beside the hash of its old one.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(24 * 10)]
    public async Task What_an_older_version_wrote_after_both_walks_is_found_once_this_one_starts_again(int hours)
    {
        const string late = "pump-history-77";
        const string renamed = "pump-history-78";
        var tenant = await TenantAsync();
        await SeedAsync(tenant);
        _clock.SetUtcNow(DateTimeOffset.UtcNow);
        await ServeUntilAsync(() => HasWalkedAsync(tenant, twice: false));
        _clock.Advance(TimeSpan.FromDays(1));
        await ServeUntilAsync(() => HasWalkedAsync(tenant, twice: true));

        var written = _clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        _clock.Advance(TimeSpan.FromHours(hours));
        await using (var scope = Scope(tenant))
        {
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>()
                .CreateAsync(new Bolus { Timestamp = At.AddHours(1), Insulin = 2, LegacyId = late }, WriteOrigin.Live);
            await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            await db.Boluses.Where(b => b.LegacyId == late).ExecuteUpdateAsync(
                s => s.SetProperty(b => b.LegacyIdHash, (string?)null).SetProperty(b => b.SysUpdatedAt, written));
            await db.Boluses.Where(b => b.LegacyId == Hashed).ExecuteUpdateAsync(
                s => s.SetProperty(b => b.LegacyId, renamed).SetProperty(b => b.SysUpdatedAt, written));
        }

        (await LookedUpAsync(tenant, late)).Should().BeNull("no walk has reached it");

        await ServeUntilAsync(
            async () => await LookedUpAsync(tenant, late) is not null && await LookedUpAsync(tenant, renamed) is not null);

        (await LookedUpAsync(tenant, Hashed)).Should().BeNull("no treatment has that id any more");
    }

    private readonly FakeTimeProvider _clock = new();

    /// <summary>Starts a server's scheduler with this job alone, and stops it once <paramref name="reached"/> holds.</summary>
    private async Task ServeUntilAsync(Func<Task<bool>> reached)
    {
        using var scheduler = new JobScheduler(
            [new WireHashBackfillJob(NullLogger<WireHashBackfillJob>.Instance)],
            new JobLedgerRepository(Fixture.Services.GetRequiredService<INocturneDbContextFactory>(), _clock), Fixture.Services, _clock,
            Fixture.Services.GetRequiredService<JobMetrics>(), Options.Create(new JobSchedulerOptions()), NullLogger<JobScheduler>.Instance);
        await scheduler.StartAsync(default);
        try
        {
            for (var polls = 0; polls < 100; polls++)
            {
                if (await reached())
                    return;
                await Task.Delay(100);
                _clock.Advance(JobScheduler.PollInterval);
            }

            Assert.Fail("The scheduler did not get there.");
        }
        finally
        {
            await scheduler.StopAsync(default);
        }
    }

    private async Task<bool> HasWalkedAsync(TenantContext tenant, bool twice)
    {
        await using var db = await Fixture.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        var row = await db.JobLedger.AsNoTracking().FirstOrDefaultAsync(j => j.Job == WireHashBackfillJob.JobName && j.TenantId == tenant.TenantId);
        return row is not null
            && (row.NextDueAt is null || (row.Cursor?.Contains("-1") == true && (!twice || row.Cursor.Contains("\"at\""))));
    }

    private async Task<Bolus?> LookedUpAsync(TenantContext tenant, string legacyId)
    {
        await using var scope = Scope(tenant);
        return await scope.ServiceProvider.GetRequiredService<IBolusRepository>().GetByLegacyIdHashAsync(MongoObjectId.Coerce(legacyId)!);
    }

    /// <summary>A treatment erased by an older version left a block of its own id alone, and no row to find that id by.</summary>
    [Fact]
    public async Task The_blocks_of_erased_treatments_get_each_id_Nightscout_may_hold_them_under()
    {
        const string uuid = "0d4e7c1a-93b2-4f6e-8a57-1c2d3e4f5a6b";
        var tenant = await TenantAsync();
        var row = Guid.CreateVersion7();
        RecreationBlockEntity Block(string table, string kind, string key) => new()
        {
            TenantId = tenant.TenantId,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DataSource = "pump",
            DeletedAt = At,
        };
        await using (var scope = Scope(tenant))
        await using (var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
        {
            db.RecreationBlocks.AddRange(
                Block("boluses", RecreationBlockKind.LegacyId, Hashed), Block("boluses", RecreationBlockKind.LegacyId, ObjectId),
                Block("boluses", RecreationBlockKind.Id, row.ToString()), Block("carb_intakes", RecreationBlockKind.LegacyId, uuid),
                Block("sensor_glucose", RecreationBlockKind.LegacyId, Hashed));
            await db.SaveChangesAsync();
        }

        await RunToDoneAsync(tenant);

        await using (var scope = Scope(tenant))
        await using (var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
        {
            var blocks = await db.RecreationBlocks.AsNoTracking().Where(b => b.KeyKind == RecreationBlockKind.LegacyId).ToListAsync();
            blocks.Select(b => $"{b.RecordTable} {b.Key}").Should().BeEquivalentTo(
                $"boluses {Hashed}", $"boluses {MongoObjectId.HashOf(Hashed)}", $"boluses {ObjectId}",
                $"boluses {row}", $"boluses {MongoObjectId.FromGuid(row)}",
                $"carb_intakes {uuid}", $"carb_intakes {MongoObjectId.Coerce(uuid)}", $"carb_intakes {PreBolusSplit.WriteBackCarbsHash(uuid)}",
                $"sensor_glucose {Hashed}");
            blocks.Should().OnlyContain(b => b.DataSource == "pump" && b.DeletedAt == At, "a release for a re-import finds them by the source");
        }
    }

    private static readonly string[] Expected =
    [
        $"bolus {MongoObjectId.Coerce(Hashed)} {Hashed}",
        $"deleted bolus {MongoObjectId.Coerce("deleted-1")} deleted-1",
        $"span {MongoObjectId.Coerce(Hashed)} {Hashed}",
        $"carbs {PreBolusSplit.WriteBackCarbsHash(Hashed)} {Hashed}",
        $"carbs {PreBolusSplit.WriteBackCarbsHash(ObjectId)} {ObjectId}",
    ];

    private async Task SeedAsync(TenantContext tenant)
    {
        await using var scope = Scope(tenant);
        var boluses = scope.ServiceProvider.GetRequiredService<IBolusRepository>();
        var carbs = scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>();
        await boluses.CreateAsync(new Bolus { Timestamp = At, Insulin = 1, LegacyId = Hashed }, WriteOrigin.Live);
        await boluses.CreateAsync(new Bolus { Timestamp = At.AddMinutes(10), Insulin = 1, LegacyId = ObjectId }, WriteOrigin.Live);
        var deleted = await boluses.CreateAsync(new Bolus { Timestamp = At.AddMinutes(20), Insulin = 1, LegacyId = "deleted-1" }, WriteOrigin.Live);
        await boluses.DeleteAsync(deleted.Id, WriteOrigin.Live);
        await carbs.CreateAsync(new CarbIntake { Timestamp = At, Carbs = 10, LegacyId = Hashed }, WriteOrigin.Live);
        await carbs.CreateAsync(new CarbIntake { Timestamp = At.AddMinutes(10), Carbs = 10, LegacyId = ObjectId }, WriteOrigin.Live);
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        db.StateSpans.Add(new Nocturne.Infrastructure.Data.Entities.StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = At,
            LegacyId = Hashed,
        });
        await db.SaveChangesAsync();
    }

    private async Task EmptyAsync(TenantContext tenant)
    {
        await using var scope = Scope(tenant);
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        (await db.Boluses.IncludingDeleted().Where(b => b.LegacyIdHash != null).ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyIdHash, (string?)null)))
            .Should().Be(2, "a save stores the hash of an id that does not turn back");
        await db.CarbIntakes.ExecuteUpdateAsync(
            s => s.SetProperty(c => c.LegacyIdHash, (string?)null).SetProperty(c => c.SplitCarbsHash, (string?)null));
        await db.StateSpans.ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyIdHash, (string?)null));
    }

    private async Task<List<string>> ResolvedAsync(TenantContext tenant, DateTime at)
    {
        await using var scope = Scope(tenant);
        string[] ids =
        [
            .. new[] { Hashed, ObjectId, "deleted-1" }
                .SelectMany(id => new[] { MongoObjectId.Coerce(id)!, PreBolusSplit.WriteBackCarbsHash(id)! }),
        ];
        var (from, to) = (at.AddDays(-1), at.AddDays(1));
        var boluses = await scope.ServiceProvider.GetRequiredService<IBolusRepository>().ResolveHashedLegacyIdsAsync(ids, from, to);
        var carbs = await scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>().ResolvePreBolusCarbsLegacyIdsAsync(ids, from, to);
        var spans = await new StateSpanLegacyKeys(
                scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), DecomposedTreatmentKeys.TreatmentSpanCategories)
            .ResolveHashedLegacyIdsAsync(ids, from, to, default);
        return
        [
            .. boluses.Select(b => $"{(b.LegacyId == "deleted-1" ? "deleted " : "")}bolus {b.WireId} {b.LegacyId}"),
            .. carbs.Select(c => $"carbs {c.WireId} {c.LegacyId}"),
            .. spans.Select(s => $"span {s.WireId} {s.LegacyId}"),
        ];
    }

    private async Task<List<DateTime>> StampsAsync(TenantContext tenant)
    {
        await using var scope = Scope(tenant);
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        return await db.Boluses.IncludingDeleted().OrderBy(b => b.Id).Select(b => b.SysUpdatedAt).ToListAsync();
    }

    /// <summary>Runs the job two rows and one window at a time, so it resumes within a table and at the next one.</summary>
    private async Task RunToDoneAsync(TenantContext tenant, Func<JobOutcome.Resumed, Task>? between = null)
    {
        var job = new WireHashBackfillJob(NullLogger<WireHashBackfillJob>.Instance, stepsPerRun: 1);
        JobCursor? cursor = null;
        for (var runs = 0; runs < 100; runs++)
        {
            await using var scope = Scope(tenant);
            var backfill = new WireHashBackfill(scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), rowsPerStep: 2);
            var outcome = await job.RunAsync(
                new JobRun(tenant, cursor, 0, new WithBackfill(scope.ServiceProvider, backfill), DateTimeOffset.UtcNow), default);
            var resumed = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject;
            if (resumed.Cursor is { Page: < 0, At: not null })
                return;

            if (between is not null)
                await between(resumed);
            cursor = resumed.Cursor;
        }

        Assert.Fail("The job did not end.");
    }

    private AsyncServiceScope Scope(TenantContext tenant) =>
        TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(WireHashBackfillJob.JobName));

    private async Task<TenantContext> TenantAsync()
    {
        var slug = "wire-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Wire hashes");
        return new TenantContext(id, slug, "Wire hashes", true, false);
    }

    private sealed class WithBackfill(IServiceProvider inner, IWireHashBackfill backfill) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IWireHashBackfill) ? backfill : inner.GetService(serviceType);
    }
}
