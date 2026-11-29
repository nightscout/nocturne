using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A snooze, an acknowledgement and the timeline event that records it commit together or not at all,
/// and of two acknowledgements that race only the first is recorded. On PostgreSQL under the runtime
/// role and Row Level Security, since both rest on the transaction of one save and a unique index.
/// </summary>
[Trait("Category", "Integration")]
public class AlertTimelineWritesPostgresTests(AlertTimelineWritesPostgresTests.Database database)
    : IClassFixture<AlertTimelineWritesPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private readonly FakeTimeProvider _time = new(Now);

    public sealed class Database() : MigratedDatabase("alert_timeline_writes");

    private static TestAuditActor Member(Guid subject, string name) =>
        new() { SubjectId = subject, SubjectName = name, AuthType = nameof(AuthType.SessionCookie) };

    private static AlertAcknowledgementAuthority Everyone(Guid subject) =>
        new(subject, new HashSet<string>(StringComparer.Ordinal) { Scope.AlertsReadWrite });

    private NocturneDbContext Context(Guid tenant, TestAuditActor? actor = null, IInterceptor? interceptor = null) =>
        TestContexts.Context(database.AppConnectionString, tenant, interceptor is null ? null : [interceptor])
            .ActingAs(actor);

    private AlertAcknowledgementService Acknowledgements(Guid tenant, TestAuditActor actor, IInterceptor? interceptor = null) => new(
        new SuppliedContextFactory(() => Context(tenant, actor, interceptor)),
        Mock.Of<ISignalRBroadcastService>(),
        Mock.Of<ITenantMemberService>(),
        Mock.Of<IEngineAlarmRelay>(),
        Lifecycles.Engine(_time),
        NullLogger<AlertAcknowledgementService>.Instance,
        _time);

    /// <param name="beforeClaim">Runs once, as the snooze is about to claim the row it read.</param>
    private AlertSnoozeService Snoozes(Guid tenant, TestAuditActor actor, Func<Task>? beforeClaim = null) => new(
        new SuppliedContextFactory(() => Context(tenant, actor)),
        SettableTenantAccessor.Resolved(tenant),
        new BeforeSnoozeClaim(new SuppliedContextFactory(() => Context(tenant, actor)), beforeClaim),
        Mock.Of<ISignalRBroadcastService>(),
        Mock.Of<IEngineAlarmRelay>(),
        new AlertRenotifier(
            SettableTenantAccessor.Resolved(tenant),
            Mock.Of<IAlertRepository>(),
            Mock.Of<IAlertRuleRepository>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<ISensorContextEnricher>(),
            Mock.Of<ICanonicalGlucoseService>(),
            _time,
            NullLogger<AlertRenotifier>.Instance),
        Mock.Of<IExcursionResolutionHandler>(),
        Lifecycles.Engine(_time),
        _time,
        NullLogger<AlertSnoozeService>.Instance);

    private async Task<(Guid Tenant, Guid Excursion, Guid Instance)> SeedFiringAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"timeline-{tenant:N}", "alert-timeline-writes-test");
        }

        var rule = Guid.CreateVersion7();
        var excursion = Guid.CreateVersion7();
        var instance = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule, TenantId = tenant, Name = "Low", ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""", Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low, IsEnabled = true, CreatedAt = Now.AddHours(-1), UpdatedAt = Now.AddHours(-1),
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion, TenantId = tenant, AlertRuleId = rule, StartedAt = Now.AddMinutes(-10),
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instance, TenantId = tenant, AlertExcursionId = excursion, Status = "triggered",
            TriggeredAt = Now.AddMinutes(-10),
        });
        await db.SaveChangesAsync();
        return (tenant, excursion, instance);
    }

    /// <summary>Makes every insert of a timeline event for <paramref name="tenant"/> fail in the database.</summary>
    private async Task FailEventInsertsForAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.SuperuserConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE OR REPLACE FUNCTION fail_event_{tenant:N}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.tenant_id = '{tenant}'::uuid THEN
                    RAISE EXCEPTION 'event insert refused for the test';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER fail_event_{tenant:N} BEFORE INSERT ON alert_excursion_events
                FOR EACH ROW EXECUTE FUNCTION fail_event_{tenant:N}();
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<AlertExcursionEventEntity>> EventsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.AlertExcursionEvents.AsNoTracking().ToListAsync();
    }

    private async Task SnoozeAsync(Guid tenant, Guid instance, DateTime? until, int count)
    {
        await using var db = Context(tenant);
        var row = await db.AlertInstances.SingleAsync(i => i.Id == instance);
        (row.SnoozedUntil, row.SnoozeCount) = (until, count);
        await db.SaveChangesAsync();
    }

    private async Task<(DateTime? Until, int Count)> SnoozeOfAsync(Guid tenant, Guid instance)
    {
        await using var db = Context(tenant);
        var row = await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instance);
        return (row.SnoozedUntil, row.SnoozeCount);
    }

    /// <summary>Runs <paramref name="interleave"/>, when given, once, before its first snooze claim.</summary>
    private sealed class BeforeSnoozeClaim(INocturneDbContextFactory contexts, Func<Task>? interleave)
        : AlertRepository(contexts)
    {
        private Func<Task>? _pending = interleave;

        public override async Task<bool> RecordSnoozeAsync(
            Guid instanceId, DateTime? readUntil, int readCount, DateTime snoozedUntil, int snoozeCount, AlertActor actor,
            DateTime snoozedAt, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _pending, null) is { } run)
                await run();
            return await base.RecordSnoozeAsync(
                instanceId, readUntil, readCount, snoozedUntil, snoozeCount, actor, snoozedAt, ct);
        }
    }

    /// <summary>Runs <paramref name="interleave"/> once, as the save it is attached to is about to run.</summary>
    private sealed class BeforeSave(Func<Task> interleave) : SaveChangesInterceptor
    {
        private Func<Task>? _pending = interleave;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _pending, null) is { } run)
                await run();
            return result;
        }
    }

    [Fact]
    public async Task Of_two_racing_acknowledgements_only_the_first_to_commit_is_recorded_and_kept()
    {
        var (tenant, excursion, _) = await SeedFiringAsync();
        var alex = Guid.NewGuid();
        var sam = Guid.NewGuid();
        var samAcks = Acknowledgements(tenant, Member(sam, "Sam"));
        var alexAcks = Acknowledgements(tenant, Member(alex, "Alex"), new BeforeSave(() =>
            samAcks.AcknowledgeExcursionAsync(tenant, excursion, "sam", Everyone(sam), broadcast: false, CancellationToken.None)));

        var outcome = await alexAcks.AcknowledgeExcursionAsync(
            tenant, excursion, "alex", Everyone(alex), broadcast: false, CancellationToken.None);

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        var events = await EventsAsync(tenant);
        events.Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Acknowledged && e.ActorKind == AlertActorKind.Member && e.ActorId == sam);
        await using var db = Context(tenant);
        var stored = await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion);
        stored.AcknowledgedBy.Should().Be("sam");
        stored.AcknowledgedAt.Should().Be(Now);
    }

    [Fact]
    public async Task An_acknowledge_all_that_loses_a_race_starts_again_and_records_nothing_twice()
    {
        var (tenant, excursion, _) = await SeedFiringAsync();
        var alex = Guid.NewGuid();
        var sam = Guid.NewGuid();
        var samAcks = Acknowledgements(tenant, Member(sam, "Sam"));
        var alexAcks = Acknowledgements(tenant, Member(alex, "Alex"), new BeforeSave(() =>
            samAcks.AcknowledgeExcursionAsync(tenant, excursion, "sam", Everyone(sam), broadcast: false, CancellationToken.None)));

        await alexAcks.AcknowledgeAllAsync(tenant, "alex", CancellationToken.None);

        (await EventsAsync(tenant)).Should().ContainSingle().Which.ActorId.Should().Be(sam);
    }

    [Fact]
    public async Task An_acknowledgement_whose_event_cannot_be_written_is_not_made()
    {
        var (tenant, excursion, instance) = await SeedFiringAsync();
        await FailEventInsertsForAsync(tenant);
        var alex = Guid.NewGuid();

        var acknowledge = () => Acknowledgements(tenant, Member(alex, "Alex")).AcknowledgeExcursionAsync(
            tenant, excursion, "alex", Everyone(alex), broadcast: false, CancellationToken.None);

        await acknowledge.Should().ThrowAsync<DbUpdateException>();
        await using var db = Context(tenant);
        (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).AcknowledgedAt.Should().BeNull();
        (await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instance)).Status.Should().Be("triggered");
    }

    [Fact]
    public async Task A_snooze_whose_event_cannot_be_written_is_not_made()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        await FailEventInsertsForAsync(tenant);

        var snooze = () => Snoozes(tenant, Member(Guid.NewGuid(), "Alex"))
            .SnoozeAsync(instance, 15, actingFor: null, at: null, CancellationToken.None);

        await snooze.Should().ThrowAsync<DbUpdateException>();
        await using var db = Context(tenant);
        var stored = await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instance);
        (stored.SnoozedUntil, stored.SnoozeCount).Should().Be(((DateTime?)null, 0));
    }

    [Fact]
    public async Task A_snooze_and_its_event_commit_together()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var alex = Guid.NewGuid();

        await Snoozes(tenant, Member(alex, "Alex")).SnoozeAsync(instance, 15, actingFor: null, at: null, CancellationToken.None);

        await using var db = Context(tenant);
        (await db.AlertInstances.AsNoTracking().SingleAsync(i => i.Id == instance)).SnoozedUntil.Should().Be(Now.AddMinutes(15));
        (await EventsAsync(tenant)).Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Snoozed && e.ActorId == alex && e.SnoozedUntil == Now.AddMinutes(15));
    }

    [Fact]
    public async Task Of_two_snoozes_decided_from_one_read_one_below_the_cap_only_one_is_stored()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var cap = Lifecycles.DefaultPolicy.MaxCount;
        await SnoozeAsync(tenant, instance, until: null, count: cap - 1);
        var repository = new AlertRepository(new SuppliedContextFactory(() => Context(tenant)));
        Task<bool> Snooze(int minutes, Guid member) => repository.RecordSnoozeAsync(
            instance, readUntil: null, readCount: cap - 1, Now.AddMinutes(minutes), cap,
            new AlertActor(AlertActorKind.Member, member), Now, CancellationToken.None);

        var stored = await Task.WhenAll(Snooze(15, Guid.NewGuid()), Snooze(30, Guid.NewGuid()));

        stored.Should().ContainSingle(s => s);
        var (until, count) = await SnoozeOfAsync(tenant, instance);
        count.Should().Be(cap, "the snooze that lost its claim does not pass the cap");
        until.Should().Be(stored[0] ? Now.AddMinutes(15) : Now.AddMinutes(30));
        (await EventsAsync(tenant)).Should().ContainSingle().Which.Should().Match<AlertExcursionEventEntity>(e =>
            e.Kind == AlertExcursionEventKind.Snoozed && e.SnoozedUntil == until);
    }

    [Fact]
    public async Task A_snooze_that_a_sweep_extension_overtook_is_decided_again_from_the_extended_snooze()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var lapsed = Now.AddMinutes(-1);
        await SnoozeAsync(tenant, instance, lapsed, count: 0);
        var alex = Guid.NewGuid();
        var sweep = new AlertRepository(new SuppliedContextFactory(() => Context(tenant)));

        var outcome = await Snoozes(tenant, Member(alex, "Alex"), beforeClaim: async () =>
                (await sweep.ExtendLapsedSnoozeAsync(instance, lapsed, Now.AddMinutes(10), 1, Now, CancellationToken.None))
                    .Should().BeTrue())
            .SnoozeAsync(instance, 15, actingFor: null, at: null, CancellationToken.None);

        outcome.Should().Be(new SnoozeOutcome(SnoozeResult.Snoozed, Now.AddMinutes(15)));
        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)Now.AddMinutes(15), 2),
            "the snooze counts on top of the extension it lost to");
        (await EventsAsync(tenant)).Select(e => (e.Kind, e.ActorId)).Should().BeEquivalentTo(new[]
        {
            (AlertExcursionEventKind.SnoozeExtended, (Guid?)null),
            (AlertExcursionEventKind.Snoozed, (Guid?)alex),
        });
    }

    [Fact]
    public async Task A_snooze_that_another_snooze_overtook_at_one_below_the_cap_is_refused_on_its_retry()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var cap = Lifecycles.DefaultPolicy.MaxCount;
        await SnoozeAsync(tenant, instance, until: null, count: cap - 1);
        var sam = Guid.NewGuid();

        var outcome = await Snoozes(tenant, Member(Guid.NewGuid(), "Alex"), beforeClaim: async () =>
                (await Snoozes(tenant, Member(sam, "Sam")).SnoozeAsync(instance, 30, actingFor: null, at: null, CancellationToken.None))
                    .Result.Should().Be(SnoozeResult.Snoozed))
            .SnoozeAsync(instance, 15, actingFor: null, at: null, CancellationToken.None);

        outcome.Result.Should().Be(SnoozeResult.LimitReached);
        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)Now.AddMinutes(30), cap));
        (await EventsAsync(tenant)).Should().ContainSingle().Which.ActorId.Should().Be(sam);
    }

    [Fact]
    public async Task Of_two_snoozes_decided_from_one_read_that_write_the_same_end_only_one_is_counted()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var until = Now.AddMinutes(15);
        await SnoozeAsync(tenant, instance, until, count: 1);
        var repository = new AlertRepository(new SuppliedContextFactory(() => Context(tenant)));
        Task<bool> Snooze() => repository.RecordSnoozeAsync(
            instance, readUntil: until, readCount: 1, until, snoozeCount: 2,
            new AlertActor(AlertActorKind.Member, Guid.NewGuid()), Now, CancellationToken.None);

        (await Snooze()).Should().BeTrue();
        (await Snooze()).Should().BeFalse("the count it read is no longer the stored one");

        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)until, 2));
        (await EventsAsync(tenant)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_snooze_whose_alarm_closed_since_its_read_is_not_stored_and_answers_not_active(bool endsExcursion)
    {
        var (tenant, excursion, instance) = await SeedFiringAsync();

        var outcome = await Snoozes(tenant, Member(Guid.NewGuid(), "Alex"), beforeClaim: async () =>
            {
                if (endsExcursion)
                {
                    await using var db = Context(tenant);
                    var row = await db.AlertExcursions.SingleAsync(e => e.Id == excursion);
                    row.EndedAt = Now;
                    await db.SaveChangesAsync();
                }
                else
                {
                    await new AlertRepository(new SuppliedContextFactory(() => Context(tenant)))
                        .ResolveInstancesForExcursionAsync(excursion, Now, "recovered", CancellationToken.None);
                }
            })
            .SnoozeAsync(instance, 15, actingFor: null, at: null, CancellationToken.None);

        outcome.Result.Should().Be(SnoozeResult.NotActive);
        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)null, 0));
        (await EventsAsync(tenant)).Should().BeEmpty();
    }

    /// <summary>A repository whose first commit lands but reports failure, retried as a dropped connection is.</summary>
    private (AlertRepository Repository, FirstTransactionFault Fault) LosingItsFirstCommitAcknowledgement(Guid tenant)
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var repository = new AlertRepository(new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))));
        return (repository, fault);
    }

    [Fact]
    public async Task A_snooze_whose_commit_reports_failure_but_landed_is_stored_once()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var (repository, fault) = LosingItsFirstCommitAcknowledgement(tenant);

        var stored = await repository.RecordSnoozeAsync(
            instance, readUntil: null, readCount: 0, Now.AddMinutes(15), snoozeCount: 1,
            new AlertActor(AlertActorKind.Member, Guid.NewGuid()), Now, CancellationToken.None);

        fault.Fired.Should().BeTrue();
        stored.Should().BeTrue();
        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)Now.AddMinutes(15), 1));
        (await EventsAsync(tenant)).Should().ContainSingle(e => e.Kind == AlertExcursionEventKind.Snoozed);
    }

    [Fact]
    public async Task A_sweep_extension_whose_commit_reports_failure_but_landed_is_stored_once()
    {
        var (tenant, _, instance) = await SeedFiringAsync();
        var lapsed = Now.AddMinutes(-1);
        await SnoozeAsync(tenant, instance, lapsed, count: 0);
        var (repository, fault) = LosingItsFirstCommitAcknowledgement(tenant);

        var stored = await repository.ExtendLapsedSnoozeAsync(
            instance, lapsed, Now.AddMinutes(10), 1, Now, CancellationToken.None);

        fault.Fired.Should().BeTrue();
        stored.Should().BeTrue();
        (await SnoozeOfAsync(tenant, instance)).Should().Be(((DateTime?)Now.AddMinutes(10), 1));
        (await EventsAsync(tenant)).Should().ContainSingle(e => e.Kind == AlertExcursionEventKind.SnoozeExtended);
    }
}
