using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A released alert is sent only while nobody answered it since the release was decided
/// (docs/alerts/engine-semantics.md §6.5.6): what lands while its send is prepared wins, and the silence
/// is kept for the next check to end quietly. On PostgreSQL under the runtime role and Row Level
/// Security, since it rests on <c>ExecuteUpdate</c> in a transaction.
/// </summary>
[Trait("Category", "Integration")]
public class AlertSilenceReleasePostgresTests(AlertSilenceReleasePostgresTests.Database database)
    : IClassFixture<AlertSilenceReleasePostgresTests.Database>
{
    private static readonly DateTime Silenced = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Silenced.AddMinutes(10);

    public sealed class Database() : MigratedDatabase("alert_silence_release");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRepository Repository(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private async Task<(Guid Tenant, Guid Excursion, Guid Instance)> SeedSilentAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"release-{tenant:N}", "alert-silence-release-test");
        }

        var rule = Guid.CreateVersion7();
        var excursion = Guid.CreateVersion7();
        var instance = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule,
            TenantId = tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
            Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = Silenced,
            UpdatedAt = Silenced,
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion,
            TenantId = tenant,
            AlertRuleId = rule,
            StartedAt = Silenced,
            SilencedAt = Silenced,
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instance,
            TenantId = tenant,
            AlertExcursionId = excursion,
            Status = "triggered",
            TriggeredAt = Silenced,
        });
        await db.SaveChangesAsync();
        return (tenant, excursion, instance);
    }

    private Task<QuietEnd> ReleaseAsync(Guid tenant, Guid excursion, DateTime? sendAt) =>
        Repository(tenant).EndSilenceAsync(
            excursion, Silenced, Now, hysteresisStartedAt: null, sendAt, level: 0, renotifyFrom: null, mutedBy: null,
            CancellationToken.None);

    private async Task AcknowledgeAsync(Guid tenant, Guid excursion)
    {
        await using var db = Context(tenant);
        await db.AlertExcursions.Where(e => e.Id == excursion)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.AcknowledgedAt, Now));
    }

    private async Task SnoozeAsync(Guid tenant, Guid instance) =>
        (await Repository(tenant).RecordSnoozesAsync(
            [new SnoozeClaim(instance, ReadUntil: null, ReadCount: 0, Now.AddMinutes(30), 1)], AlertActor.System("test"), Now,
            CancellationToken.None)).Should().BeTrue();

    private async Task ShouldBeUnsentAndSilentAsync(Guid tenant, Guid excursion)
    {
        await using var db = Context(tenant);
        var stored = await db.AlertExcursions.AsNoTracking().Include(e => e.Instances).SingleAsync(e => e.Id == excursion);
        stored.SilencedAt.Should().Be(Silenced);
        stored.OpenedOwedAt.Should().BeNull("a sweep sends an opening that is owed");
        stored.Instances.Single().RenotifiedAt.Should().BeNull();
        (await db.AlertExcursionEvents.AnyAsync(e => e.Kind == AlertExcursionEventKind.SupersessionEnded)).Should().BeFalse();
    }

    [Fact]
    public async Task A_release_that_an_acknowledgement_overtook_is_lost_and_the_next_check_ends_the_silence_quietly()
    {
        var (tenant, excursion, _) = await SeedSilentAsync();
        await AcknowledgeAsync(tenant, excursion);

        (await ReleaseAsync(tenant, excursion, sendAt: Now)).Should().Be(QuietEnd.Lost);

        await ShouldBeUnsentAndSilentAsync(tenant, excursion);
        (await ReleaseAsync(tenant, excursion, sendAt: null)).Should().Be(QuietEnd.Ended);
    }

    [Fact]
    public async Task A_release_that_a_snooze_overtook_is_lost_and_the_next_check_ends_the_silence_quietly()
    {
        var (tenant, excursion, instance) = await SeedSilentAsync();
        await SnoozeAsync(tenant, instance);

        (await ReleaseAsync(tenant, excursion, sendAt: Now)).Should().Be(QuietEnd.Lost);

        await ShouldBeUnsentAndSilentAsync(tenant, excursion);
        (await ReleaseAsync(tenant, excursion, sendAt: null)).Should().Be(QuietEnd.Ended);
    }

    /// <summary>The snooze holds the excursion's row and commits once the release waits for it.</summary>
    [Fact]
    public async Task A_release_that_waits_for_a_snooze_being_written_sees_it()
    {
        var (tenant, excursion, instance) = await SeedSilentAsync();
        await using var snoozing = Context(tenant);
        await using var transaction = await snoozing.Database.BeginTransactionAsync();
        await snoozing.AlertExcursions.Where(e => e.Id == excursion)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndedAt, e => e.EndedAt));

        var release = ReleaseAsync(tenant, excursion, sendAt: Now);
        await WaitingForALockAsync();
        await snoozing.AlertInstances.Where(i => i.Id == instance)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, Now.AddMinutes(30)));
        await transaction.CommitAsync();

        (await release).Should().Be(QuietEnd.Lost);
        await ShouldBeUnsentAndSilentAsync(tenant, excursion);
    }

    private async Task WaitingForALockAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var waiting = conn.CreateCommand();
        waiting.CommandText =
            "SELECT count(*) FROM pg_locks l JOIN pg_database d ON d.datname = current_database() "
            + "WHERE NOT l.granted AND (l.database = d.oid OR l.locktype = 'transactionid')";
        for (var tries = 0; tries < 200; tries++)
        {
            if ((long)(await waiting.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("the release never waited for the snooze");
    }

    [Fact]
    public async Task A_release_that_nothing_overtook_is_recorded_as_a_send()
    {
        var (tenant, excursion, _) = await SeedSilentAsync();

        (await ReleaseAsync(tenant, excursion, sendAt: Now)).Should().Be(QuietEnd.EndedHoldingOpening);

        await using var db = Context(tenant);
        var stored = await db.AlertExcursions.AsNoTracking().Include(e => e.Instances).SingleAsync(e => e.Id == excursion);
        stored.SilencedAt.Should().BeNull();
        stored.Instances.Single().RenotifiedAt.Should().Be(Now);
    }
}
