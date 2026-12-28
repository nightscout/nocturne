using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The sweep's snooze writes in <see cref="AlertRepository"/> put the extension and the end of a
/// snooze on the alarm's timeline in the transaction that makes the change, and only when the change
/// is made. On PostgreSQL under the runtime role and Row Level Security, since they rest on
/// <c>ExecuteUpdate</c> in a transaction.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRepositorySnoozeEventsPostgresTests(AlertRepositorySnoozeEventsPostgresTests.Database database)
    : IClassFixture<AlertRepositorySnoozeEventsPostgresTests.Database>
{
    private static readonly DateTime Lapsed = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private static TestAuditActor Sweep() => new() { IsSystem = true, Endpoint = "AlertSweepJob" };

    public sealed class Database() : MigratedDatabase("alert_snooze_events");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRepository Repository(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant).ActingAs(Sweep())));

    private async Task<(Guid Tenant, Guid Excursion, Guid Instance)> SeedSnoozedAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"snooze-{tenant:N}", "alert-snooze-events-test");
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
            CreatedAt = Lapsed.AddHours(-1),
            UpdatedAt = Lapsed.AddHours(-1),
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion,
            TenantId = tenant,
            AlertRuleId = rule,
            StartedAt = Lapsed.AddMinutes(-30),
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instance,
            TenantId = tenant,
            AlertExcursionId = excursion,
            Status = "triggered",
            TriggeredAt = Lapsed.AddMinutes(-30),
            SnoozedUntil = Lapsed,
            SnoozeCount = 1,
        });
        await db.SaveChangesAsync();
        return (tenant, excursion, instance);
    }

    private static readonly DateTime Ended = Lapsed.AddMinutes(1);

    private async Task<List<AlertExcursionEventEntity>> EventsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.AlertExcursionEvents.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task An_extension_is_on_the_timeline_as_the_sweep_with_its_new_end()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var extendedAt = Lapsed.AddMinutes(1);

        (await Repository(tenant).ExtendLapsedSnoozeAsync(
            instance, Lapsed, Lapsed.AddMinutes(16), 2, extendedAt, CancellationToken.None)).Should().BeTrue();

        var recorded = (await EventsAsync(tenant)).Should().ContainSingle().Subject;
        (recorded.TenantId, recorded.AlertExcursionId, recorded.AlertInstanceId, recorded.Kind)
            .Should().Be((tenant, excursion, (Guid?)instance, AlertExcursionEventKind.SnoozeExtended));
        (recorded.OccurredAt, recorded.SnoozedUntil).Should().Be((extendedAt, (DateTime?)Lapsed.AddMinutes(16)));
        (recorded.ActorKind, recorded.ActorId, recorded.ActorLabel)
            .Should().Be((AlertActorKind.System, (Guid?)null, "AlertSweepJob"));
    }

    private async Task<Guid> HigherRuleAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        var higher = Guid.CreateVersion7();
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = higher,
            TenantId = tenant,
            Name = "Urgent low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
            Severity = AlertRuleSeverity.Critical,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = Lapsed.AddHours(-1),
            UpdatedAt = Lapsed.AddHours(-1),
        });
        await db.SaveChangesAsync();
        return higher;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_silence_and_its_end_are_on_the_timeline_once_each_as_the_system_naming_the_rule(bool resend)
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var silence = new ExcursionSilence(Lapsed, await HigherRuleAsync(tenant));

        (await Repository(tenant).SilenceExcursionAsync(excursion, silence, CancellationToken.None)).Should().BeTrue();
        (await Repository(tenant).SilenceExcursionAsync(excursion, silence, CancellationToken.None)).Should().BeFalse();
        Task<QuietEnd> EndAsync() => Repository(tenant).EndSilenceAsync(
            excursion, Lapsed, Ended, hysteresisStartedAt: null, renotifyAt: resend ? Ended : null, level: 0,
            renotifyFrom: null, mutedBy: null, CancellationToken.None);
        (await EndAsync()).Should().NotBe(QuietEnd.Lost);
        (await EndAsync()).Should().Be(QuietEnd.Lost);

        (await EventsAsync(tenant)).OrderBy(e => e.OccurredAt)
            .Select(e => (e.TenantId, e.AlertExcursionId, e.Kind, e.OccurredAt, e.ActorKind, e.SupersededBy)).Should().Equal(
                (tenant, excursion, AlertExcursionEventKind.Superseded, Lapsed, AlertActorKind.System, "Urgent low"),
                (tenant, excursion, AlertExcursionEventKind.SupersessionEnded, Ended, AlertActorKind.System, null));
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_silence_and_its_end_whose_commits_report_failure_are_on_the_timeline_once(TransactionFault at)
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();

        var (silencing, first) = LosingItsCommit(tenant, at);
        (await silencing.SilenceExcursionAsync(excursion, new ExcursionSilence(Lapsed, null), CancellationToken.None))
            .Should().BeTrue();
        var (ending, second) = LosingItsCommit(tenant, at);
        (await ending.EndSilenceAsync(
                excursion, Lapsed, Ended, hysteresisStartedAt: null, renotifyAt: null, level: 0, renotifyFrom: null, mutedBy: null,
                CancellationToken.None))
            .Should().Be(QuietEnd.Ended);

        (first.Fired, second.Fired).Should().Be((true, true));
        (await EventsAsync(tenant)).Select(e => e.Kind).Should()
            .BeEquivalentTo([AlertExcursionEventKind.Superseded, AlertExcursionEventKind.SupersessionEnded]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lapse_that_re_notifies_a_silent_alert_puts_the_end_of_the_silence_on_the_timeline(bool silent)
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        if (silent)
            await Repository(tenant).SilenceExcursionAsync(
                excursion, new ExcursionSilence(Lapsed, null), CancellationToken.None);

        (await Repository(tenant).EndLapsedSnoozeAsync(
                instance, Lapsed, silencedAt: silent ? Lapsed : null, renotifyAt: Ended, level: 0, renotifyFrom: null, mutedBy: null,
                CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        (await EventsAsync(tenant)).Where(e => e.OccurredAt == Ended).Select(e => e.Kind).Should().BeEquivalentTo(
            silent
                ? [AlertExcursionEventKind.SnoozeEnded, AlertExcursionEventKind.SupersessionEnded]
                : new[] { AlertExcursionEventKind.SnoozeEnded });
    }

    [Fact]
    public async Task An_extension_that_lost_to_another_writer_is_not_on_the_timeline()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();

        (await Repository(tenant).ExtendLapsedSnoozeAsync(
            instance, Lapsed.AddMinutes(-5), Lapsed.AddMinutes(16), 2, Lapsed, CancellationToken.None)).Should().BeFalse();

        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_snooze_that_ended_and_notified_again_is_on_the_timeline()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var renotifyAt = Lapsed.AddMinutes(1);

        (await Repository(tenant).EndLapsedSnoozeAsync(instance, Lapsed, silencedAt: null, renotifyAt: renotifyAt, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        var recorded = (await EventsAsync(tenant)).Should().ContainSingle().Subject;
        (recorded.AlertExcursionId, recorded.AlertInstanceId, recorded.Kind, recorded.OccurredAt, recorded.SnoozedUntil)
            .Should().Be((excursion, (Guid?)instance, AlertExcursionEventKind.SnoozeEnded, renotifyAt, (DateTime?)null));
        recorded.ActorKind.Should().Be(AlertActorKind.System);
    }

    [Fact]
    public async Task A_snooze_that_ended_without_notifying_again_is_not_on_the_timeline()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();

        (await Repository(tenant).EndLapsedSnoozeAsync(instance, Lapsed, silencedAt: null, renotifyAt: null, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.Ended);

        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_end_that_lost_to_another_writer_is_not_on_the_timeline()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();

        (await Repository(tenant).EndLapsedSnoozeAsync(instance, Lapsed.AddMinutes(-5), silencedAt: null, renotifyAt: Lapsed, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.Lost);

        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_end_whose_commit_reports_failure_but_landed_is_judged_by_its_event_not_the_row()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        var renotifyAt = Lapsed.AddMinutes(1);
        var resnoozedUntil = Lapsed.AddMinutes(30);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            await using var writer = Context(tenant);
            await writer.AlertInstances.Where(i => i.Id == instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, resnoozedUntil));
        });
        var repository = new AlertRepository(new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ActingAs(Sweep())));

        (await repository.EndLapsedSnoozeAsync(instance, Lapsed, silencedAt: null, renotifyAt: renotifyAt, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        fault.Fired.Should().BeTrue();
        (await EventsAsync(tenant)).Should().ContainSingle(e => e.Kind == AlertExcursionEventKind.SnoozeEnded);
    }

    private (AlertRepository Repository, FirstTransactionFault Fault) LosingItsCommit(
        Guid tenant, TransactionFault at, Func<Task>? beforeFault = null)
    {
        var fault = new FirstTransactionFault(at, beforeFault);
        var repository = new AlertRepository(new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ActingAs(Sweep())));
        return (repository, fault);
    }

    private async Task<AlertInstanceEntity> InstanceAsync(Guid tenant, Guid instance)
    {
        await using var db = Context(tenant);
        return await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instance);
    }

    public enum Renotification { SnoozeLapse, Release, Repeat }

    private async Task<QuietEnd> RenotifyAsync(
        Renotification kind, Guid tenant, Guid excursion, Guid instance, DateTime? renotifyAt, string? mutedBy = null, int level = 0)
    {
        var repository = Repository(tenant);
        switch (kind)
        {
            case Renotification.SnoozeLapse:
                return await repository.EndLapsedSnoozeAsync(
                    instance, Lapsed, silencedAt: null, renotifyAt, level, renotifyFrom: null, mutedBy, CancellationToken.None);
            case Renotification.Release:
                (await repository.SilenceExcursionAsync(excursion, new ExcursionSilence(Lapsed, null), CancellationToken.None)).Should().BeTrue();
                return await repository.EndSilenceAsync(
                    excursion, Lapsed, Ended, hysteresisStartedAt: null, renotifyAt, level, renotifyFrom: null, mutedBy, CancellationToken.None);
            default:
                var read = new RepeatCandidate(excursion, Guid.NewGuid(), instance, "5m", null, null, 0, null, Lapsed, 1);
                return await repository.RecordRepeatAsync(
                    read, count: 1, level: 0, renotifyAt!.Value, renotifyFrom: renotifyAt.Value, CancellationToken.None);
        }
    }

    private async Task SuppressAsync(Guid tenant, Guid instance) =>
        await Repository(tenant).MarkInstanceSuppressedAsync(instance, "dnd:all", CancellationToken.None);

    [Theory]
    [InlineData(Renotification.SnoozeLapse, AlertRenotifyCauses.SnoozeLapse)]
    [InlineData(Renotification.Release, AlertRenotifyCauses.Release)]
    [InlineData(Renotification.Repeat, AlertRenotifyCauses.Interval)]
    public async Task A_recorded_re_notification_says_why_it_is_sent_and_clears_the_mark_of_a_silenced_opening(
        Renotification kind, string cause)
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        await SuppressAsync(tenant, instance);

        (await RenotifyAsync(kind, tenant, excursion, instance, Lapsed.AddMinutes(1)))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        var sent = await InstanceAsync(tenant, instance);
        (sent.SuppressionReason, sent.RenotifyCause).Should().Be(((string?)null, cause));
    }

    [Theory]
    [InlineData(Renotification.SnoozeLapse, null)]
    [InlineData(Renotification.SnoozeLapse, "dnd:lows")]
    [InlineData(Renotification.Release, null)]
    [InlineData(Renotification.Release, "dnd:lows")]
    public async Task A_quiet_that_ends_without_a_send_keeps_the_mark_of_a_silenced_opening(Renotification kind, string? mutedBy)
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        await SuppressAsync(tenant, instance);

        (await RenotifyAsync(kind, tenant, excursion, instance, renotifyAt: null, mutedBy)).Should().Be(QuietEnd.Ended);

        (await InstanceAsync(tenant, instance)).SuppressionReason.Should().Be("dnd:all");
    }

    [Theory]
    [InlineData(Renotification.SnoozeLapse, AlertRenotifyCauses.SnoozeLapse)]
    [InlineData(Renotification.Release, AlertRenotifyCauses.Release)]
    public async Task A_quiet_that_ends_under_Do_Not_Disturb_marks_the_alert_with_the_send_it_holds_back(
        Renotification kind, string cause)
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();

        (await RenotifyAsync(kind, tenant, excursion, instance, renotifyAt: null, mutedBy: "dnd:all", level: 2))
            .Should().Be(QuietEnd.Ended);

        var held = await InstanceAsync(tenant, instance);
        (held.SuppressionReason, held.RenotifyLevel, held.RenotifyCause, held.RenotifiedAt)
            .Should().Be(("dnd:all", 2, cause, null));
    }

    [Fact]
    public async Task An_opening_keeps_the_first_reason_it_was_silenced_for()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        await SuppressAsync(tenant, instance);

        await Repository(tenant).MarkInstanceSuppressedAsync(instance, "dnd:lows", CancellationToken.None);

        (await InstanceAsync(tenant, instance)).SuppressionReason.Should().Be("dnd:all");
    }

    /// <summary>A send is recorded on the instance returned here, so it is one that is stored.</summary>
    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_new_instance_whose_commit_reports_failure_is_stored_once_beside_another_alerts(TransactionFault at)
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var opening = Guid.CreateVersion7();
        var rule = await RuleAsync(tenant, excursion);
        await using (var seed = Context(tenant))
        {
            seed.AlertExcursions.Add(new() { Id = opening, TenantId = tenant, AlertRuleId = rule.Id, StartedAt = Lapsed });
            await seed.SaveChangesAsync();
        }
        var (repository, fault) = LosingItsCommit(tenant, at);

        var opened = await repository.EnsureInstanceAsync(opening, Lapsed, whileOpen: true, [], CancellationToken.None);

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertInstances.SingleAsync(i => i.AlertExcursionId == opening)).Id.Should().Be(opened!.Id);
    }

    [Fact]
    public async Task A_release_whose_commit_reports_failure_but_landed_is_landed_though_a_silence_followed()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var silencedSince = Lapsed.AddMinutes(-2);
        var renotifyAt = Lapsed.AddMinutes(1);
        var silencedAgain = Lapsed.AddMinutes(2);
        await using (var seed = Context(tenant))
            await seed.AlertExcursions.Where(e => e.Id == excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, silencedSince));
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.AfterCommit, () =>
            Repository(tenant).SilenceExcursionAsync(excursion, new ExcursionSilence(silencedAgain, null), CancellationToken.None));

        (await repository.EndSilenceAsync(excursion, silencedSince, Ended, hysteresisStartedAt: null, renotifyAt, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        fault.Fired.Should().BeTrue();
        (await InstanceAsync(tenant, instance)).RenotifiedAt.Should().Be(renotifyAt);
        await using var db = Context(tenant);
        var stored = await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion);
        (stored.OpenedOwedAt, stored.SilencedAt).Should().Be(((DateTime?)renotifyAt, (DateTime?)silencedAgain));
    }

    [Fact]
    public async Task A_repeat_whose_commit_reports_failure_but_landed_is_landed_though_another_write_followed()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var at = Lapsed.AddMinutes(1);
        var read = new RepeatCandidate(excursion, Guid.NewGuid(), instance, "5m", null, null, 0, null, Lapsed, 1);
        var overtaken = Lapsed.AddMinutes(3);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.AfterCommit, async () =>
        {
            await using var writer = Context(tenant);
            await writer.AlertInstances.Where(i => i.Id == instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.RenotifiedAt, overtaken).SetProperty(i => i.RenotifyCount, 2));
        });

        (await repository.RecordRepeatAsync(read, count: 1, level: 0, at, renotifyFrom: at, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).OpenedOwedAt.Should().Be(at);
    }

    [Fact]
    public async Task A_repeat_clock_start_whose_commit_reports_failure_but_landed_is_started_though_the_clock_moved()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        await using (var seed = Context(tenant))
            await seed.AlertInstances.Where(i => i.Id == instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, (DateTime?)null));
        var from = Lapsed.AddMinutes(1);
        var moved = Lapsed.AddMinutes(6);
        var read = new RepeatCandidate(excursion, Guid.NewGuid(), instance, "5m", null, null, 0, null, null, 0);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.AfterCommit, async () =>
        {
            await using var writer = Context(tenant);
            await writer.AlertExcursions.Where(e => e.Id == excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, moved));
        });

        (await repository.StartRepeatClockAsync(read, from, CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).RenotifyFrom.Should().Be(moved);
    }

    [Fact]
    public async Task A_silence_whose_commit_reports_failure_but_landed_is_made_though_it_was_released()
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.AfterCommit, async () =>
        {
            await using var writer = Context(tenant);
            await writer.AlertExcursions.Where(e => e.Id == excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, (DateTime?)null));
        });

        (await repository.SilenceExcursionAsync(excursion, new ExcursionSilence(Lapsed, null), CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).SilencedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_notice_whose_commit_reports_failure_but_landed_is_recorded_once_though_it_was_resolved()
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var rule = await RuleAsync(tenant, excursion);
        var snapshot = new AlertRuleSnapshot(
            rule.Id, tenant, rule.Name, rule.ConditionType, rule.ConditionParams, rule.Severity, rule.ClientConfiguration,
            0, rule.AutoResolveEnabled, rule.AutoResolveParams);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.AfterCommit, async () =>
        {
            await using var reader = Context(tenant);
            var notice = await reader.AlertExcursions.AsNoTracking()
                .Where(e => e.UnevaluableConditionVersion != null).Select(e => e.Id).SingleAsync();
            await Repository(tenant).ResolveInstancesForExcursionAsync(notice, Lapsed, "rule disabled", CancellationToken.None);
        });

        (await repository.RecordUnevaluableNoticeAsync(snapshot, "v1", Lapsed, CancellationToken.None)).Should().NotBeNull();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().CountAsync(e => e.UnevaluableConditionVersion != null)).Should().Be(1);
    }

    private async Task<AlertRuleEntity> RuleAsync(Guid tenant, Guid excursion)
    {
        await using var db = Context(tenant);
        return await db.AlertRules.AsNoTracking().SingleAsync(r => db.AlertExcursions.Any(e => e.Id == excursion && e.AlertRuleId == r.Id));
    }

    [Fact]
    public async Task A_repeat_clock_start_whose_commit_was_rolled_back_is_started_by_its_replay()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        await using (var seed = Context(tenant))
            await seed.AlertInstances.Where(i => i.Id == instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, (DateTime?)null));
        var from = Lapsed.AddMinutes(1);
        var read = new RepeatCandidate(excursion, Guid.NewGuid(), instance, "5m", null, null, 0, null, null, 0);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.BeforeCommit);

        (await repository.StartRepeatClockAsync(read, from, CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).RenotifyFrom.Should().Be(from);
    }

    [Fact]
    public async Task A_silence_whose_commit_was_rolled_back_is_made_by_its_replay()
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.BeforeCommit);

        (await repository.SilenceExcursionAsync(excursion, new ExcursionSilence(Lapsed, null), CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).SilencedAt.Should().Be(Lapsed);
    }

    [Fact]
    public async Task A_notice_whose_commit_was_rolled_back_is_recorded_by_its_replay()
    {
        var (tenant, excursion, _) = await SeedSnoozedAsync();
        var rule = await RuleAsync(tenant, excursion);
        var snapshot = new AlertRuleSnapshot(
            rule.Id, tenant, rule.Name, rule.ConditionType, rule.ConditionParams, rule.Severity, rule.ClientConfiguration,
            0, rule.AutoResolveEnabled, rule.AutoResolveParams);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.BeforeCommit);

        (await repository.RecordUnevaluableNoticeAsync(snapshot, "v1", Lapsed, CancellationToken.None)).Should().NotBeNull();

        fault.Fired.Should().BeTrue();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().CountAsync(e => e.UnevaluableConditionVersion != null)).Should().Be(1);
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task An_extension_whose_commit_reports_failure_is_made_once(TransactionFault at)
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        var (repository, fault) = LosingItsCommit(tenant, at);

        (await repository.ExtendLapsedSnoozeAsync(
            instance, Lapsed, Lapsed.AddMinutes(16), 2, Lapsed.AddMinutes(1), CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        (await EventsAsync(tenant)).Should().ContainSingle(e => e.Kind == AlertExcursionEventKind.SnoozeExtended);
        (await InstanceAsync(tenant, instance)).SnoozedUntil.Should().Be(Lapsed.AddMinutes(16));
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task Snoozes_whose_commit_reports_failure_are_made_once(TransactionFault at)
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        var (repository, fault) = LosingItsCommit(tenant, at);
        var claim = new SnoozeClaim(instance, Lapsed, 1, Lapsed.AddMinutes(15), 2);

        (await repository.RecordSnoozesAsync(
            [claim], new AlertActor(AlertActorKind.Member, Guid.NewGuid()), Lapsed, CancellationToken.None)).Should().BeTrue();

        fault.Fired.Should().BeTrue();
        (await EventsAsync(tenant)).Should().ContainSingle(e => e.Kind == AlertExcursionEventKind.Snoozed);
        (await InstanceAsync(tenant, instance)).SnoozeCount.Should().Be(2);
    }

    [Fact]
    public async Task A_release_whose_commit_was_rolled_back_is_written_by_its_replay()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var silencedSince = Lapsed.AddMinutes(-2);
        var renotifyAt = Lapsed.AddMinutes(1);
        await using (var seed = Context(tenant))
            await seed.AlertExcursions.Where(e => e.Id == excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, silencedSince));
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.BeforeCommit);

        (await repository.EndSilenceAsync(excursion, silencedSince, Ended, hysteresisStartedAt: null, renotifyAt, level: 0, renotifyFrom: null, mutedBy: null, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        fault.Fired.Should().BeTrue();
        (await InstanceAsync(tenant, instance)).RenotifiedAt.Should().Be(renotifyAt);
        await using var db = Context(tenant);
        var stored = await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion);
        (stored.OpenedOwedAt, stored.SilencedAt).Should().Be(((DateTime?)renotifyAt, (DateTime?)null));
    }

    [Fact]
    public async Task A_repeat_whose_commit_was_rolled_back_is_written_by_its_replay()
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var at = Lapsed.AddMinutes(1);
        var read = new RepeatCandidate(excursion, Guid.NewGuid(), instance, "5m", null, null, 0, null, Lapsed, 1);
        var (repository, fault) = LosingItsCommit(tenant, TransactionFault.BeforeCommit);

        (await repository.RecordRepeatAsync(read, count: 1, level: 0, at, renotifyFrom: at, CancellationToken.None))
            .Should().Be(QuietEnd.EndedHoldingOpening);

        fault.Fired.Should().BeTrue();
        var stored = await InstanceAsync(tenant, instance);
        (stored.RenotifiedAt, stored.RenotifyCount).Should().Be(((DateTime?)at, 1));
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).OpenedOwedAt.Should().Be(at);
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit, 1)]
    [InlineData(TransactionFault.BeforeCommit, 2)]
    public async Task A_commit_that_reports_failure_is_judged_by_its_transaction(TransactionFault at, int attempts)
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        var fault = new FirstTransactionFault(at);
        await using var db = TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));
        var ran = 0;

        var wrote = await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                ran++;
                return await db.AlertInstances.Where(i => i.Id == instance)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozeCount, i => i.SnoozeCount + 1), token) == 1;
            },
            standsWithoutCheck: wrote => !wrote);

        wrote.Should().BeTrue();
        fault.Fired.Should().BeTrue();
        ran.Should().Be(attempts);
        (await InstanceAsync(tenant, instance)).SnoozeCount.Should().Be(2, "the increment is written once");
    }

    [Fact]
    public async Task Another_tenant_reads_none_of_the_timeline()
    {
        var (tenant, _, instance) = await SeedSnoozedAsync();
        var (other, _, _) = await SeedSnoozedAsync();

        await Repository(tenant).ExtendLapsedSnoozeAsync(
            instance, Lapsed, Lapsed.AddMinutes(16), 2, Lapsed, CancellationToken.None);

        (await EventsAsync(tenant)).Should().ContainSingle();
        (await EventsAsync(other)).Should().BeEmpty();
    }

    /// <summary>
    /// The next repeat is one interval after the send that ended the quiet, so the alert is not sent
    /// twice in a row, and no other open alert's repeat moves with it.
    /// </summary>
    [Theory]
    [InlineData(Renotification.SnoozeLapse)]
    [InlineData(Renotification.Release)]
    public async Task A_send_that_ends_a_quiet_restarts_only_its_own_repeat_clock(Renotification kind)
    {
        var (tenant, excursion, instance) = await SeedSnoozedAsync();
        var opened = Lapsed.AddMinutes(-30);
        var other = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            var seeded = await db.AlertExcursions.SingleAsync();
            seeded.RenotifyFrom = opened;
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = other,
                TenantId = tenant,
                AlertRuleId = seeded.AlertRuleId,
                StartedAt = opened,
                RenotifyFrom = opened,
            });
            await db.SaveChangesAsync();
        }
        var sentAt = Lapsed.AddMinutes(1);
        var repository = Repository(tenant);

        if (kind == Renotification.Release)
        {
            (await repository.SilenceExcursionAsync(excursion, new(Lapsed, null), CancellationToken.None)).Should().BeTrue();
            await repository.EndSilenceAsync(
                excursion, Lapsed, sentAt, hysteresisStartedAt: null, renotifyAt: sentAt, level: 0, renotifyFrom: sentAt, mutedBy: null,
                CancellationToken.None);
        }
        else
            await repository.EndLapsedSnoozeAsync(
                instance, Lapsed, silencedAt: null, renotifyAt: sentAt, level: 0, renotifyFrom: sentAt, mutedBy: null, CancellationToken.None);

        await using var read = Context(tenant);
        var clocks = await read.AlertExcursions.AsNoTracking().ToDictionaryAsync(e => e.Id, e => e.RenotifyFrom);
        clocks[excursion].Should().Be(sentAt);
        clocks[other].Should().Be(opened);
    }
}
