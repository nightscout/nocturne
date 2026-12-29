using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A tenant has more than one alert: what the engine and the sweep write for one never moves another,
/// and what they read of one is its own. The alert under test stands beside a twin in the same state,
/// one that ended, and one that opened and has no instance yet.
/// </summary>
[Trait("Category", "Integration")]
public class AlertWritesOnOneAlertPostgresTests(AlertWritesOnOneAlertPostgresTests.Database database)
    : IClassFixture<AlertWritesOnOneAlertPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Quieted = Now.AddMinutes(-20);

    public sealed class Database() : MigratedDatabase("alert_writes_one_alert");

    private sealed record Alert(Guid Rule, Guid Excursion, Guid Instance);

    private sealed record Seeded(Guid Tenant, Alert Subject, Alert Twin, Alert Past, Alert Opening);

    /// <summary>What an open alert looks like before the write.</summary>
    public enum Before { Sounding, Snoozed, Silenced, Acknowledged, Muted, InHysteresis, Owed }

    public enum Write
    {
        EndSnoozeAndSend, EndSnoozeQuietly, ExtendSnooze, Snooze, Silence, Release, Repeat, StartClock,
        EndAcknowledgement, EndMutes, Watch, Close, Resolve, ExpireDeliveries, DropMutes, ClearHysteresis,
        TakeUpOpening, TakeUpClose, SettleOpening, SettleClose, OweMutedOpening,
    }

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant).ActingAs(
        new TestAuditActor { IsSystem = true, Endpoint = "AlertSweepJob" }));

    private AlertRepository Repository(Guid tenant) => new(Contexts(tenant));

    private async Task<Seeded> SeedAsync(Before before)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"one-alert-{tenant:N}", "alert-writes-test");
        }

        await using var db = Context(tenant);
        var member = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member" });

        Alert Add(string name, int startedMinutesAgo, bool ended = false, bool instance = true)
        {
            var alert = new Alert(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            var started = Now.AddMinutes(-startedMinutesAgo);
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = alert.Rule,
                TenantId = tenant,
                Name = name,
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                Severity = AlertRuleSeverity.Warning,
                ScopeClass = RuleScopeClass.Low,
                IsEnabled = true,
                Renotify = $$"""{"interval_minutes":{{startedMinutesAgo}},"steps":[]}""",
                CreatedAt = started,
                UpdatedAt = started,
            });
            var quiet = instance ? before : Before.Sounding;
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = alert.Excursion,
                TenantId = tenant,
                AlertRuleId = alert.Rule,
                StartedAt = started,
                EndedAt = ended ? Now.AddMinutes(-5) : null,
                SilencedAt = quiet == Before.Silenced ? Quieted : null,
                AcknowledgedAt = quiet == Before.Acknowledged ? Quieted : null,
                HysteresisStartedAt = quiet == Before.InHysteresis ? Quieted : null,
                OpenedOwedAt = quiet == Before.Owed ? Quieted : null,
                ClosedOwedAt = quiet == Before.Owed ? Quieted : null,
            });
            if (instance)
                db.AlertInstances.Add(new AlertInstanceEntity
                {
                    Id = alert.Instance,
                    TenantId = tenant,
                    AlertExcursionId = alert.Excursion,
                    TriggeredAt = started,
                    Status = ended ? "resolved" : quiet == Before.Acknowledged ? "acknowledged" : "triggered",
                    ResolvedAt = ended ? Now.AddMinutes(-5) : null,
                    SnoozedUntil = quiet == Before.Snoozed ? Quieted : null,
                    SnoozeCount = quiet == Before.Snoozed ? 1 : 0,
                    SuppressionReason = "dnd:all",
                    RenotifyCount = quiet is Before.Acknowledged or Before.Muted ? 3 : 0,
                    RenotifyLevel = quiet is Before.Acknowledged or Before.Muted ? 2 : 0,
                });
            if (instance)
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    AlertInstanceId = alert.Instance,
                    ChannelType = ChannelType.DiscordChannel,
                    Destination = "1",
                    CreatedAt = started,
                });
            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                SubjectId = member,
                AlertExcursionId = alert.Excursion,
            });
            foreach (var kind in new[] { AlertExcursionEventKind.Acknowledged, AlertExcursionEventKind.Muted, AlertExcursionEventKind.Snoozed })
                db.AlertExcursionEvents.Add(new AlertExcursionEventEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    AlertExcursionId = alert.Excursion,
                    Kind = kind,
                    OccurredAt = Quieted,
                    ActorKind = AlertActorKind.System,
                });
            return alert;
        }

        // The subject opened last, so a read that forgets which alert it is about finds another first.
        var past = Add("Past", startedMinutesAgo: 90, ended: true);
        var twin = Add("Twin", startedMinutesAgo: 60);
        var opening = Add("Opening", startedMinutesAgo: 45, instance: false);
        var subject = Add("Subject", startedMinutesAgo: 30);
        await db.SaveChangesAsync();
        // The save dates a mute by its own clock.
        await db.AlertExcursionMutes.ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, Quieted));
        // The save inserts in the order of the ids, which one millisecond leaves to chance; the rewrite puts the
        // subject's row last.
        await db.AlertExcursions.Where(e => e.Id == subject.Excursion)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.StartedAt, e => e.StartedAt));
        return new(tenant, subject, twin, past, opening);
    }

    /// <summary>Every row of every alert but the subject's, as stored.</summary>
    private async Task<string> OthersAsync(Seeded seeded)
    {
        await using var db = Context(seeded.Tenant);
        var (excursion, instance) = (seeded.Subject.Excursion, seeded.Subject.Instance);
        return JsonSerializer.Serialize(new
        {
            Excursions = await db.AlertExcursions.AsNoTracking().Where(e => e.Id != excursion).OrderBy(e => e.Id).ToListAsync(),
            Instances = await db.AlertInstances.AsNoTracking().Where(i => i.AlertExcursionId != excursion).OrderBy(i => i.Id).ToListAsync(),
            Deliveries = await db.AlertDeliveries.AsNoTracking().Where(d => d.AlertInstanceId != instance).OrderBy(d => d.Id).ToListAsync(),
            Mutes = await db.AlertExcursionMutes.AsNoTracking().Where(m => m.AlertExcursionId != excursion).OrderBy(m => m.Id).ToListAsync(),
            Events = await db.AlertExcursionEvents.AsNoTracking().Where(e => e.AlertExcursionId != excursion).OrderBy(e => e.Id).ToListAsync(),
        });
    }

    /// <summary>Makes <paramref name="write"/> for the subject; whether it reports that it was made for it.</summary>
    private async Task<bool> MakeAsync(Write write, Seeded seeded)
    {
        var ((rule, excursion, instance), alerts, ct) = (seeded.Subject, Repository(seeded.Tenant), CancellationToken.None);
        var trackers = new AlertTrackerRepository(Contexts(seeded.Tenant));
        Task<Guid?> EndAnswerAsync(bool forEveryone) => trackers.ExecuteInTransactionAsync((t, token) => t.EndAcknowledgementAsync(
            excursion, new ExcursionAnswer(Quieted, forEveryone, null, null, null), Now, mutedBy: Quieted, renotify: true, Now, token), ct);
        switch (write)
        {
            case Write.EndSnoozeAndSend:
                return await alerts.EndLapsedSnoozeAsync(instance, Quieted, null, Now, level: 1, Now, null, ct) == QuietEnd.EndedHoldingOpening;
            case Write.EndSnoozeQuietly:
                return await alerts.EndLapsedSnoozeAsync(instance, Quieted, null, null, level: 0, null, null, ct) == QuietEnd.Ended;
            case Write.ExtendSnooze:
                return await alerts.ExtendLapsedSnoozeAsync(instance, Quieted, Now.AddMinutes(10), 2, Now, ct);
            case Write.Snooze:
                return await alerts.RecordSnoozesAsync(
                    [new SnoozeClaim(instance, null, 0, Now.AddMinutes(30), 1)], AlertActor.System("test"), Now, ct);
            case Write.Silence:
                return await alerts.SilenceExcursionAsync(excursion, new(Now, null), ct);
            case Write.Release:
                return await alerts.EndSilenceAsync(excursion, Quieted, Now, null, Now, level: 1, Now, null, ct) == QuietEnd.EndedHoldingOpening;
            case Write.Repeat:
                return await alerts.RecordRepeatAsync(
                    new(excursion, rule, instance, "", null, null, 0, null, null, 0), count: 1, level: 1, Now, Now, ct) == QuietEnd.EndedHoldingOpening;
            case Write.StartClock:
                return await alerts.StartRepeatClockAsync(new(excursion, rule, instance, "", null, null, 0, null, null, 0), Now, ct);
            case Write.EndAcknowledgement:
                return await EndAnswerAsync(forEveryone: true) == instance;
            case Write.EndMutes:
                return await EndAnswerAsync(forEveryone: false) == instance;
            case Write.Watch:
                await trackers.WatchExcursionAsync(excursion, new(Quieted, true, null, null, null), Now, ct);
                break;
            case Write.Close:
                await trackers.CloseExcursionAsync(excursion, Now, ct);
                break;
            case Write.Resolve:
                await alerts.ResolveInstancesForExcursionAsync(excursion, Now, "auto", ct);
                break;
            case Write.ExpireDeliveries:
                await alerts.ExpirePendingDeliveriesAsync([instance], ct);
                break;
            case Write.DropMutes:
                await alerts.DeleteExcursionMutesAsync(excursion, ct);
                break;
            case Write.ClearHysteresis:
                await trackers.ClearHysteresisAsync(excursion, Now, ct);
                break;
            case Write.OweMutedOpening:
                return await alerts.OweMutedOpeningAsync(new(excursion, rule, instance), Now, ct);
            case Write.TakeUpOpening:
                return await alerts.TakeUpOwedTransitionAsync(excursion, ExcursionTransitionType.ExcursionOpened, Quieted, Now, ct);
            case Write.TakeUpClose:
                return await alerts.TakeUpOwedTransitionAsync(excursion, ExcursionTransitionType.ExcursionClosed, Quieted, Now, ct);
            case Write.SettleOpening:
                await alerts.SettleTransitionAsync(excursion, ExcursionTransitionType.ExcursionOpened, Quieted, ct);
                break;
            case Write.SettleClose:
                await alerts.SettleTransitionAsync(excursion, ExcursionTransitionType.ExcursionClosed, Quieted, ct);
                break;
        }
        return true;
    }

    [Theory]
    [InlineData(Write.EndSnoozeAndSend, Before.Snoozed)]
    [InlineData(Write.EndSnoozeQuietly, Before.Snoozed)]
    [InlineData(Write.ExtendSnooze, Before.Snoozed)]
    [InlineData(Write.Snooze, Before.Sounding)]
    [InlineData(Write.Silence, Before.Sounding)]
    [InlineData(Write.Release, Before.Silenced)]
    [InlineData(Write.Repeat, Before.Sounding)]
    [InlineData(Write.StartClock, Before.Sounding)]
    [InlineData(Write.EndAcknowledgement, Before.Acknowledged)]
    [InlineData(Write.EndMutes, Before.Muted)]
    [InlineData(Write.Watch, Before.Acknowledged)]
    [InlineData(Write.Close, Before.Sounding)]
    [InlineData(Write.Resolve, Before.Sounding)]
    [InlineData(Write.ExpireDeliveries, Before.Sounding)]
    [InlineData(Write.DropMutes, Before.Muted)]
    [InlineData(Write.ClearHysteresis, Before.InHysteresis)]
    [InlineData(Write.TakeUpOpening, Before.Owed)]
    [InlineData(Write.TakeUpClose, Before.Owed)]
    [InlineData(Write.SettleOpening, Before.Owed)]
    [InlineData(Write.SettleClose, Before.Owed)]
    [InlineData(Write.OweMutedOpening, Before.Sounding)]
    public async Task A_write_for_one_alert_leaves_every_other_alert_as_it_was(Write write, Before before)
    {
        var seeded = await SeedAsync(before);
        var others = await OthersAsync(seeded);

        (await MakeAsync(write, seeded)).Should().BeTrue();

        (await OthersAsync(seeded)).Should().Be(others);
    }

    /// <summary>
    /// A quiet that ends under Do Not Disturb marks only its own alert as muted, which is what sends it when
    /// Do Not Disturb ends: what another alert sent, or never sent, says nothing about this one.
    /// </summary>
    [Theory]
    [InlineData(Write.EndSnoozeQuietly, Before.Snoozed)]
    [InlineData(Write.Release, Before.Silenced)]
    public async Task A_quiet_that_ends_under_Do_Not_Disturb_mutes_its_own_alert_only(Write write, Before before)
    {
        var seeded = await SeedAsync(before);
        var (subject, twin, past) = (seeded.Subject.Instance, seeded.Twin.Instance, seeded.Past.Instance);
        await using (var db = Context(seeded.Tenant))
        {
            await db.AlertDeliveries.Where(d => d.AlertInstanceId != past).ExecuteDeleteAsync();
            await db.AlertInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.SuppressionReason, (string?)null));
        }
        var alerts = Repository(seeded.Tenant);

        var end = write == Write.Release
            ? await alerts.EndSilenceAsync(
                seeded.Subject.Excursion, Quieted, Now, null, renotifyAt: null, level: 0, null, mutedBy: "dnd:lows", CancellationToken.None)
            : await alerts.EndLapsedSnoozeAsync(
                subject, Quieted, null, renotifyAt: null, level: 0, null, mutedBy: "dnd:lows", CancellationToken.None);

        end.Should().Be(QuietEnd.Ended);
        await using var after = Context(seeded.Tenant);
        (await after.AlertInstances.ToDictionaryAsync(i => i.Id, i => i.SuppressionReason))
            .Should().BeEquivalentTo(new Dictionary<Guid, string?> { [subject] = "dnd:lows", [twin] = null, [past] = null });
    }

    /// <summary>An alert that was sent is not muted, however long nobody answers it: its repeats go on.</summary>
    [Fact]
    public async Task Only_an_open_alert_with_a_mark_is_sent_when_Do_Not_Disturb_ends()
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
            await db.AlertInstances.Where(i => i.Id == seeded.Twin.Instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SuppressionReason, (string?)null));

        (await Repository(seeded.Tenant).GetMutedAlertsAsync(CancellationToken.None))
            .Should().Equal(new MutedAlert(seeded.Subject.Excursion, seeded.Subject.Rule, seeded.Subject.Instance));
    }

    [Fact]
    public async Task A_release_is_sent_while_another_alert_is_snoozed()
    {
        var seeded = await SeedAsync(Before.Silenced);
        await using (var db = Context(seeded.Tenant))
            await db.AlertInstances.Where(i => i.Id == seeded.Twin.Instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, Now.AddMinutes(30)));

        (await MakeAsync(Write.Release, seeded)).Should().BeTrue();
    }

    [Fact]
    public async Task An_alert_that_ended_is_not_silenced()
    {
        var seeded = await SeedAsync(Before.Sounding);

        (await Repository(seeded.Tenant).SilenceExcursionAsync(
            seeded.Past.Excursion, new(Now, seeded.Subject.Rule), CancellationToken.None)).Should().BeFalse();
    }

    /// <summary>The timeline names the open rule that reaches nobody each time that is another one, and not at every check.</summary>
    [Fact]
    public async Task Each_change_of_the_rule_that_reaches_nobody_is_on_the_timeline()
    {
        var seeded = await SeedAsync(Before.Sounding);
        var checks = new[] { seeded.Twin.Rule, seeded.Twin.Rule, seeded.Opening.Rule, seeded.Twin.Rule };

        foreach (var (rule, minute) in checks.Select((rule, i) => (rule, i)))
            await Repository(seeded.Tenant).RecordUnheardSupersederAsync(
                seeded.Subject.Excursion, rule, Now.AddMinutes(minute), CancellationToken.None);

        await using var db = Context(seeded.Tenant);
        (await db.AlertExcursionEvents.Where(e => e.Kind == AlertExcursionEventKind.SupersederUnheard)
                .OrderBy(e => e.OccurredAt).Select(e => e.SupersededBy).ToListAsync())
            .Should().Equal("Twin", "Opening", "Twin");
    }

    [Fact]
    public async Task What_was_still_to_be_sent_for_an_alert_expires()
    {
        var seeded = await SeedAsync(Before.Sounding);

        await MakeAsync(Write.ExpireDeliveries, seeded);

        await using var db = Context(seeded.Tenant);
        (await db.AlertDeliveries.SingleAsync(d => d.AlertInstanceId == seeded.Subject.Instance)).Status.Should().Be("expired");
    }

    /// <summary>A gap ends what was answered before it; the snooze on the timeline is not an answer.</summary>
    [Theory]
    [InlineData(Write.EndAcknowledgement, Before.Acknowledged, 0, 0)]
    [InlineData(Write.EndMutes, Before.Muted, 3, 2)]
    public async Task An_answer_that_a_gap_ends_is_gone_and_only_an_acknowledged_alerts_escalation_starts_over(
        Write write, Before before, int count, int level)
    {
        var seeded = await SeedAsync(before);

        await MakeAsync(write, seeded);

        await using var db = Context(seeded.Tenant);
        var excursion = seeded.Subject.Excursion;
        var instance = await db.AlertInstances.SingleAsync(i => i.Id == seeded.Subject.Instance);
        (instance.Status, instance.RenotifyCount, instance.RenotifyLevel, instance.RenotifiedAt)
            .Should().Be(("triggered", count, level, (DateTime?)Now));
        (await db.AlertExcursionMutes.AnyAsync(m => m.AlertExcursionId == excursion)).Should().BeFalse();
        (await db.AlertExcursionEvents.Where(e => e.AlertExcursionId == excursion).ToDictionaryAsync(e => e.Kind, e => e.EndedAt))
            .Should().BeEquivalentTo(new Dictionary<AlertExcursionEventKind, DateTime?>
            {
                [AlertExcursionEventKind.Acknowledged] = Now,
                [AlertExcursionEventKind.Muted] = Now,
                [AlertExcursionEventKind.Snoozed] = null,
            });
    }

    /// <summary>
    /// An alert that drops again before its hysteresis ends is sounding, not recovering: repeats and
    /// escalation read the start that is cleared here.
    /// </summary>
    [Fact]
    public async Task An_alert_that_resumes_leaves_hysteresis()
    {
        var seeded = await SeedAsync(Before.InHysteresis);

        await MakeAsync(Write.ClearHysteresis, seeded);

        await using var db = Context(seeded.Tenant);
        var excursion = await db.AlertExcursions.SingleAsync(e => e.Id == seeded.Subject.Excursion);
        (excursion.HysteresisStartedAt, excursion.RenotifyFrom).Should().Be(((DateTime?)null, (DateTime?)Now));
    }

    /// <summary>An acknowledgement that a gap ended earlier keeps the time it ended at.</summary>
    [Fact]
    public async Task An_acknowledgement_that_ended_before_keeps_its_end()
    {
        var seeded = await SeedAsync(Before.Acknowledged);
        var ended = Guid.CreateVersion7();
        await using (var db = Context(seeded.Tenant))
        {
            db.AlertExcursionEvents.Add(new()
            {
                Id = ended,
                TenantId = seeded.Tenant,
                AlertExcursionId = seeded.Subject.Excursion,
                Kind = AlertExcursionEventKind.Acknowledged,
                OccurredAt = Now.AddMinutes(-28),
                ActorKind = AlertActorKind.System,
                EndedAt = Now.AddMinutes(-25),
            });
            await db.SaveChangesAsync();
        }

        (await MakeAsync(Write.EndAcknowledgement, seeded)).Should().BeTrue();

        await using var after = Context(seeded.Tenant);
        (await after.AlertExcursionEvents.SingleAsync(e => e.Id == ended)).EndedAt.Should().Be(Now.AddMinutes(-25));
    }

    /// <summary>An open alert closed because another had ended would be resolved just after it was sent.</summary>
    [Fact]
    public async Task Only_an_alert_that_ended_itself_owes_its_close()
    {
        var seeded = await SeedAsync(Before.Sounding);
        var repository = Repository(seeded.Tenant);
        async Task<Guid[]> OwedAsync()
        {
            await using var db = Context(seeded.Tenant);
            return await db.AlertExcursions.Where(e => e.ClosedOwedAt != null).Select(e => e.Id).ToArrayAsync();
        }

        (await repository.OweCloseIfEndedAsync(seeded.Subject.Excursion, Now, CancellationToken.None)).Should().BeFalse();
        (await OwedAsync()).Should().BeEmpty();

        (await repository.OweCloseIfEndedAsync(seeded.Past.Excursion, Now, CancellationToken.None)).Should().BeTrue();
        (await OwedAsync()).Should().Equal(seeded.Past.Excursion);
    }

    public enum Meanwhile { Closed, Acknowledged, InHysteresis, Silenced, Snoozed, ClockRestarted }

    /// <summary>A repeat that was decided before somebody dealt with the alert, or before it ended, is not sent.</summary>
    [Theory]
    [InlineData(Meanwhile.Closed)]
    [InlineData(Meanwhile.Acknowledged)]
    [InlineData(Meanwhile.InHysteresis)]
    [InlineData(Meanwhile.Silenced)]
    [InlineData(Meanwhile.Snoozed)]
    [InlineData(Meanwhile.ClockRestarted)]
    public async Task A_repeat_is_lost_to_what_happened_since_it_was_decided(Meanwhile meanwhile)
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            var excursion = await db.AlertExcursions.SingleAsync(e => e.Id == seeded.Subject.Excursion);
            var instance = await db.AlertInstances.SingleAsync(i => i.Id == seeded.Subject.Instance);
            switch (meanwhile)
            {
                case Meanwhile.Closed: excursion.EndedAt = Now; break;
                case Meanwhile.Acknowledged: excursion.AcknowledgedAt = Now; break;
                case Meanwhile.InHysteresis: excursion.HysteresisStartedAt = Now; break;
                case Meanwhile.Silenced: excursion.SilencedAt = Now; break;
                case Meanwhile.Snoozed: instance.SnoozedUntil = Now.AddMinutes(30); break;
                case Meanwhile.ClockRestarted: excursion.RenotifyFrom = Now; break;
            }
            await db.SaveChangesAsync();
        }

        (await MakeAsync(Write.Repeat, seeded)).Should().BeFalse();

        await using var after = Context(seeded.Tenant);
        (await after.AlertInstances.SingleAsync(i => i.Id == seeded.Subject.Instance)).RenotifyCount.Should().Be(0);
    }

    [Fact]
    public async Task An_alert_gets_an_instance_of_its_own_and_only_one()
    {
        var seeded = await SeedAsync(Before.Sounding);

        var raised = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Repository(seeded.Tenant).EnsureInstanceAsync(seeded.Opening.Excursion, Now, whileOpen: true, [], CancellationToken.None)));
        var ended = await Repository(seeded.Tenant).EnsureInstanceAsync(seeded.Past.Excursion, Now, whileOpen: true, [], CancellationToken.None);

        await using var db = Context(seeded.Tenant);
        var stored = await db.AlertInstances.SingleAsync(i => i.AlertExcursionId == seeded.Opening.Excursion);
        stored.TriggeredAt.Should().Be(Now);
        raised.Should().OnlyContain(i => i!.Id == stored.Id);
        ended.Should().BeNull("an alert that is over is not sent, whatever else is open");
    }

    /// <summary>A new alert is sent although others are, or were, silent under a rule that supersedes theirs.</summary>
    [Fact]
    public async Task A_new_alert_is_silent_only_when_it_is_itself()
    {
        var seeded = await SeedAsync(Before.Silenced);
        var repository = Repository(seeded.Tenant);

        var opened = await repository.EnsureInstanceAsync(seeded.Opening.Excursion, Now, whileOpen: true, [], CancellationToken.None);
        var silenced = await repository.EnsureInstanceAsync(seeded.Subject.Excursion, Now, whileOpen: true, [], CancellationToken.None);

        opened!.Silenced.Should().BeFalse();
        silenced!.Silenced.Should().BeTrue();
    }

    /// <summary>
    /// What can repeat is each open alert that has been raised, by its own rule's policy: one that ended,
    /// or has no instance yet, is not one, and does not stop the others.
    /// </summary>
    [Fact]
    public async Task The_repeat_candidates_are_the_open_raised_alerts_with_their_own_rules_policy()
    {
        var seeded = await SeedAsync(Before.Sounding);

        var candidates = await Repository(seeded.Tenant).GetRepeatCandidatesAsync(CancellationToken.None);

        candidates.Select(c => (c.ExcursionId, c.InstanceId, AlertRenotify.FromStored(c.Renotify)!.IntervalMinutes))
            .Should().BeEquivalentTo(
            [
                (seeded.Subject.Excursion, seeded.Subject.Instance, 30),
                (seeded.Twin.Excursion, seeded.Twin.Instance, 60),
            ]);
    }

    /// <summary>
    /// A silent alert stays a candidate for its release when no rule supersedes its rule any more, so it
    /// does not stay silent for ever. One that ended is not sent after it is over.
    /// </summary>
    [Fact]
    public async Task The_supersession_candidates_are_the_open_silent_alerts_and_those_of_a_superseded_rule()
    {
        var seeded = await SeedAsync(Before.Silenced);
        var repository = Repository(seeded.Tenant);

        var silent = await repository.GetSupersessionCandidatesAsync(new HashSet<Guid>(), CancellationToken.None);
        var superseded = await repository.GetSupersessionCandidatesAsync(
            new HashSet<Guid> { seeded.Opening.Rule, seeded.Past.Rule }, CancellationToken.None);

        silent.Select(c => (c.ExcursionId, c.InstanceId, AlertRenotify.FromStored(c.Renotify)!.IntervalMinutes))
            .Should().BeEquivalentTo(
            [
                (seeded.Subject.Excursion, (Guid?)seeded.Subject.Instance, 30),
                (seeded.Twin.Excursion, (Guid?)seeded.Twin.Instance, 60),
            ]);
        superseded.Should().HaveCount(3).And.ContainSingle(c => c.ExcursionId == seeded.Opening.Excursion && c.InstanceId == null);
    }

    /// <summary>The engine reads the level of a release from this count, and sends none while the alert is snoozed.</summary>
    [Fact]
    public async Task A_supersession_candidate_keeps_its_snooze_and_the_repeats_it_had_counted()
    {
        var seeded = await SeedAsync(Before.Acknowledged);
        await using (var db = Context(seeded.Tenant))
            await db.AlertInstances.Where(i => i.Id == seeded.Subject.Instance)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, Now.AddMinutes(30)));

        var candidates = await Repository(seeded.Tenant).GetSupersessionCandidatesAsync(
            new HashSet<Guid> { seeded.Subject.Rule, seeded.Opening.Rule }, CancellationToken.None);

        candidates.Select(c => (c.ExcursionId, c.RenotifyCount, c.SnoozedUntil)).Should().BeEquivalentTo(
            [(seeded.Subject.Excursion, 3, (DateTime?)Now.AddMinutes(30)), (seeded.Opening.Excursion, 0, null)]);
    }

    /// <summary>
    /// "Unacknowledged for 15 minutes" counts from the last time this alert's own acknowledgement for
    /// everyone ended, so the second person is called neither too early nor too late.
    /// </summary>
    [Fact]
    public async Task An_active_alert_is_unacknowledged_since_its_own_last_acknowledgement_ended()
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            void Ended(Alert alert, AlertExcursionEventKind kind, int minutesAgo) => db.AlertExcursionEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                TenantId = seeded.Tenant,
                AlertExcursionId = alert.Excursion,
                Kind = kind,
                OccurredAt = Quieted,
                ActorKind = AlertActorKind.System,
                EndedAt = Now.AddMinutes(-minutesAgo),
            });
            Ended(seeded.Subject, AlertExcursionEventKind.Acknowledged, 15);
            Ended(seeded.Subject, AlertExcursionEventKind.Acknowledged, 10);
            Ended(seeded.Subject, AlertExcursionEventKind.Muted, 5);
            Ended(seeded.Twin, AlertExcursionEventKind.Acknowledged, 1);
            await db.SaveChangesAsync();
        }

        var active = await Repository(seeded.Tenant).GetActiveAlertSnapshotsAsync(CancellationToken.None);

        active[seeded.Subject.Rule].UnacknowledgedSince.Should().Be(Now.AddMinutes(-10));
        active[seeded.Opening.Rule].UnacknowledgedSince.Should().BeNull();
        active.Should().NotContainKey(seeded.Past.Rule);
    }

    /// <summary>
    /// The seed marks every instance as muted, and adds a pending delivery to each. A delivery beside the mark is
    /// of an alert whose later send Do Not Disturb holds back: somebody was told of it.
    /// </summary>
    [Theory]
    [InlineData(ChannelType.TelegramDm, "delivered", false, false, true)]
    [InlineData(ChannelType.Webhook, "delivered", false, false, true)]
    [InlineData(ChannelType.InApp, "delivered", false, false, false)]
    [InlineData(ChannelType.DeviceAction, "delivered", false, false, false)]
    [InlineData(ChannelType.TelegramDm, "pending", false, false, false)]
    [InlineData(ChannelType.TelegramDm, "failed", false, false, false)]
    [InlineData(ChannelType.TelegramDm, "expired", false, false, false)]
    [InlineData(ChannelType.TelegramDm, "delivered", true, false, true)]
    [InlineData(ChannelType.TelegramDm, "delivered", false, true, false)]
    public async Task An_active_alert_is_delivered_once_a_service_outside_the_app_took_it_whether_or_not_a_later_send_is_held_back(
        ChannelType channel, string status, bool muted, bool test, bool delivered)
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            void Send(Alert alert, ChannelType type, string outcome, int minutesAgo, bool isTest = false) =>
                db.AlertDeliveries.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seeded.Tenant,
                    AlertInstanceId = alert.Instance,
                    ChannelType = type,
                    Destination = "1",
                    Status = outcome,
                    CreatedAt = Quieted,
                    DeliveredAt = Now.AddMinutes(-minutesAgo),
                    IsTest = isTest,
                });
            Send(seeded.Subject, channel, status, 10, test);
            Send(seeded.Subject, channel, status, 5, test);
            Send(seeded.Twin, ChannelType.TelegramDm, "delivered", 15);
            await db.SaveChangesAsync();
            if (!muted)
                await db.AlertInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.SuppressionReason, (string?)null));
        }

        var active = await Repository(seeded.Tenant).GetActiveAlertSnapshotsAsync(CancellationToken.None);

        active[seeded.Subject.Rule].DeliveredAt.Should().Be(delivered ? Now.AddMinutes(-10) : null);
        active[seeded.Subject.Rule].State.Should().Be("firing");
        active[seeded.Opening.Rule].DeliveredAt.Should().BeNull();
    }

    /// <summary>
    /// The seed marks the alert as muted. An info rule's alert is acknowledged as it opens, by nobody.
    /// </summary>
    [Theory]
    [InlineData(20, "Member", null, 20)]
    [InlineData(20, AlertExcursion.AutoAcknowledgedBy, null, null)]
    [InlineData(20, AlertExcursion.AutoAcknowledgedBy, 10, 10)]
    [InlineData(20, "Member", 10, 20)]
    [InlineData(20, "Member", 25, 25)]
    [InlineData(null, null, null, null)]
    public async Task An_alert_a_person_acknowledged_is_delivered_although_no_message_went_out(
        int? acknowledgedMinutesAgo, string? by, int? sentMinutesAgo, int? knownMinutesAgo)
    {
        DateTime? Ago(int? minutes) => minutes is { } m ? Now.AddMinutes(-m) : null;
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            await db.AlertExcursions.Where(e => e.Id == seeded.Subject.Excursion).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.AcknowledgedAt, Ago(acknowledgedMinutesAgo)).SetProperty(e => e.AcknowledgedBy, by));
            if (sentMinutesAgo is not null)
            {
                await db.AlertInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.SuppressionReason, (string?)null));
                db.AlertDeliveries.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seeded.Tenant,
                    AlertInstanceId = seeded.Subject.Instance,
                    ChannelType = ChannelType.TelegramDm,
                    Destination = "1",
                    Status = "delivered",
                    CreatedAt = Quieted,
                    DeliveredAt = Ago(sentMinutesAgo),
                });
                await db.SaveChangesAsync();
            }
        }

        var active = await Repository(seeded.Tenant).GetActiveAlertSnapshotsAsync(CancellationToken.None);

        active[seeded.Subject.Rule].DeliveredAt.Should().Be(Ago(knownMinutesAgo));
        active[seeded.Twin.Rule].DeliveredAt.Should().BeNull();
    }

    [Fact]
    public async Task What_is_read_of_one_alert_is_not_anothers()
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            void HomeAssistant(Alert alert, string instance, string status) => db.AlertDeliveries.Add(new()
            {
                Id = Guid.CreateVersion7(),
                TenantId = seeded.Tenant,
                AlertInstanceId = alert.Instance,
                ChannelType = ChannelType.HomeAssistant,
                Destination = instance,
                Status = status,
                CreatedAt = Now,
            });
            HomeAssistant(seeded.Subject, "reached", "delivered");
            HomeAssistant(seeded.Subject, "not reached", "failed");
            HomeAssistant(seeded.Twin, "told of another", "delivered");
            await db.SaveChangesAsync();
        }
        var repository = Repository(seeded.Tenant);

        (await repository.GetHomeAssistantInstancesSentExcursionAsync(seeded.Subject.Excursion, CancellationToken.None))
            .Should().Equal("reached");
        (await repository.GetInstancesForExcursionAsync(seeded.Subject.Excursion, CancellationToken.None))
            .Should().ContainSingle().Which.Id.Should().Be(seeded.Subject.Instance);
        (await repository.CountActiveExcursionsAsync(CancellationToken.None)).Should().Be(3, "one of the four has ended");
        (await repository.GetStandingUnevaluableNoticesAsync(null, CancellationToken.None)).Should().BeEmpty("an open alert is no notice");
        (await repository.HadExcursionOpenAtAsync(seeded.Subject.Rule, Now.AddMinutes(-40), CancellationToken.None)).Should().BeFalse();
        (await repository.HadExcursionOpenAtAsync(seeded.Twin.Rule, Now.AddMinutes(-40), CancellationToken.None)).Should().BeTrue();
    }

    /// <summary>
    /// A gap ends every mute made up to its bound, and the one the evaluation read however it is dated: a
    /// clock put back dates it ahead. A mute made inside the gap was made knowing of it, and stands.
    /// </summary>
    [Theory]
    [InlineData(new[] { -20, -15, -5 }, -10, new[] { -20, -15 })]
    [InlineData(new[] { 20 }, -30, new[] { 20 })]
    public async Task A_gap_ends_the_mutes_made_before_it_and_the_one_it_read(int[] mutes, int boundMinutes, int[] ended)
    {
        var seeded = await SeedAsync(Before.Sounding);
        var excursion = seeded.Subject.Excursion;
        await using (var db = Context(seeded.Tenant))
        {
            await db.AlertExcursionMutes.Where(m => m.AlertExcursionId == excursion).ExecuteDeleteAsync();
            await db.AlertExcursionEvents.Where(e => e.AlertExcursionId == excursion).ExecuteDeleteAsync();
            foreach (var minutes in mutes)
            {
                var member = Guid.CreateVersion7();
                var mute = Guid.CreateVersion7();
                db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member" });
                db.AlertExcursionMutes.Add(new() { Id = mute, TenantId = seeded.Tenant, SubjectId = member, AlertExcursionId = excursion });
                db.AlertExcursionEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seeded.Tenant,
                    AlertExcursionId = excursion,
                    Kind = AlertExcursionEventKind.Muted,
                    OccurredAt = Now.AddMinutes(minutes),
                    ActorKind = AlertActorKind.Member,
                    ActorId = member,
                });
                await db.SaveChangesAsync();
                await db.AlertExcursionMutes.Where(m => m.Id == mute)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, Now.AddMinutes(minutes)));
            }
        }

        await new AlertTrackerRepository(Contexts(seeded.Tenant)).ExecuteInTransactionAsync((t, token) => t.EndAcknowledgementAsync(
            excursion, new ExcursionAnswer(Now.AddMinutes(mutes.Min()), false, null, null, null), Now,
            mutedBy: Now.AddMinutes(boundMinutes), renotify: true, Now, token), CancellationToken.None);

        int MinutesOf(DateTime at) => (int)(at - Now).TotalMinutes;
        await using var after = Context(seeded.Tenant);
        var standing = await after.AlertExcursionMutes.Where(m => m.AlertExcursionId == excursion).Select(m => m.CreatedAt).ToListAsync();
        standing.Select(MinutesOf).Should().BeEquivalentTo(mutes.Except(ended));
        var events = await after.AlertExcursionEvents
            .Where(e => e.AlertExcursionId == excursion && e.Kind == AlertExcursionEventKind.Muted && e.EndedAt != null)
            .Select(e => e.OccurredAt).ToListAsync();
        events.Select(MinutesOf).Should().BeEquivalentTo(ended);
    }

    /// <summary>A snooze that lapses while the alert is on its way out ends without a send, so nothing sends it later.</summary>
    [Fact]
    public async Task A_snooze_that_lapses_in_hysteresis_ends_quietly()
    {
        var seeded = await SeedAsync(Before.Snoozed);
        await using (var db = Context(seeded.Tenant))
            await db.AlertExcursions.Where(e => e.Id == seeded.Subject.Excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.HysteresisStartedAt, Quieted));

        (await MakeAsync(Write.EndSnoozeQuietly, seeded)).Should().BeTrue();

        await using var after = Context(seeded.Tenant);
        (await after.AlertInstances.SingleAsync(i => i.Id == seeded.Subject.Instance)).SnoozedUntil.Should().BeNull();
    }

    /// <summary>What the engine decided is what the next evaluation reads, on a rule's first decision and on every later one.</summary>
    [Fact]
    public async Task A_rules_decision_is_stored_whole_each_time()
    {
        var seeded = await SeedAsync(Before.Sounding);
        var trackers = new AlertTrackerRepository(Contexts(seeded.Tenant));
        var rule = seeded.Opening.Rule;
        AlertTrackerState first = new()
        {
            AlertRuleId = rule,
            State = "active",
            ActiveExcursionId = seeded.Opening.Excursion,
            UpdatedAt = Quieted,
            AwaitingRearm = true,
            NextChangeAt = Now,
            NextChangeKnown = true,
            NextChangeGlucose = "a",
            HeldSince = Quieted,
            HeldFacts = "glucose:stale",
        };
        AlertTrackerState later = new()
        {
            AlertRuleId = rule,
            State = "hysteresis",
            ActiveExcursionId = seeded.Opening.Excursion,
            UpdatedAt = Now,
            HysteresisStartedAt = Now,
            NextChangeAt = Now.AddMinutes(1),
            NextChangeGlucose = "b",
            HeldSince = Now,
            HeldFacts = "predictions:absent",
        };

        foreach (var decided in new[] { first, later, first })
        {
            await trackers.UpsertTrackerStateAsync(decided, CancellationToken.None);
            (await trackers.GetTrackerStateAsync(rule, CancellationToken.None)).Should().BeEquivalentTo(
                decided, o => o.Excluding(s => s.Answer).Excluding(s => s.RenotifyFrom));
        }
    }

    /// <summary>A mute is measured from when this alert was answered, and its repeats go on from its own clock.</summary>
    [Fact]
    public async Task A_rules_state_has_the_answer_and_the_repeat_clock_of_its_own_alert()
    {
        var seeded = await SeedAsync(Before.Muted);
        await using (var db = Context(seeded.Tenant))
        {
            await db.AlertExcursionMutes.Where(m => m.AlertExcursionId == seeded.Twin.Excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, Now.AddMinutes(-50)));
            await db.AlertExcursions.Where(e => e.Id == seeded.Subject.Excursion)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, Now.AddMinutes(-10)));
        }
        var trackers = new AlertTrackerRepository(Contexts(seeded.Tenant));
        await trackers.UpsertTrackerStateAsync(
            new() { AlertRuleId = seeded.Subject.Rule, State = "active", ActiveExcursionId = seeded.Subject.Excursion, UpdatedAt = Now },
            CancellationToken.None);

        var state = await trackers.GetTrackerStateAsync(seeded.Subject.Rule, CancellationToken.None);

        (state!.Answer!.At, state.RenotifyFrom).Should().Be((Quieted, (DateTime?)Now.AddMinutes(-10)));
    }

    /// <summary>
    /// The engine gets each rule as its owner set it. One this build cannot read is none, so that its owner
    /// can still turn it off.
    /// </summary>
    [Fact]
    public async Task The_engine_reads_a_rule_as_it_is_stored_and_none_that_it_cannot_read()
    {
        var seeded = await SeedAsync(Before.Sounding);
        var (rule, unreadable) = (seeded.Subject.Rule, seeded.Twin.Rule);
        await using (var db = Context(seeded.Tenant))
        {
            await db.AlertRules.Where(r => r.Id == rule).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.EnabledAt, Quieted).SetProperty(r => r.GlucoseFreshnessMinutes, 12));
            await db.Database.ExecuteSqlAsync(
                $"UPDATE alert_rules SET condition_type = 'from_a_newer_build', is_enabled = false WHERE id = {unreadable}");
        }
        var trackers = new AlertTrackerRepository(Contexts(seeded.Tenant));

        var read = await trackers.GetRuleAsync(rule, CancellationToken.None);

        (read!.Id, read.EnabledAt, read.GlucoseFreshnessMinutes, read.Renotify!.IntervalMinutes)
            .Should().Be((rule, (DateTime?)Quieted, (int?)12, 30));
        (await trackers.GetRuleAsync(unreadable, CancellationToken.None)).Should().BeNull();
        (await trackers.IsDisabledAsync(rule, CancellationToken.None)).Should().BeFalse("only the other rule is off");
        (await trackers.IsDisabledAsync(unreadable, CancellationToken.None)).Should().BeTrue();
    }

    /// <summary>A notice is about one rule: it is given only for that rule while it is on, and ends alone.</summary>
    [Fact]
    public async Task A_notice_is_recorded_and_ended_for_its_own_rule()
    {
        var seeded = await SeedAsync(Before.Sounding);
        var repository = Repository(seeded.Tenant);
        foreach (var rule in new[] { seeded.Subject.Rule, seeded.Twin.Rule, seeded.Past.Rule })
            await new AlertTrackerRepository(Contexts(seeded.Tenant)).UpsertTrackerStateAsync(
                new() { AlertRuleId = rule, UpdatedAt = Quieted, HeldSince = Quieted }, CancellationToken.None);
        await using (var db = Context(seeded.Tenant))
            await db.AlertRules.Where(r => r.Id == seeded.Past.Rule).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsEnabled, false));

        var standing = await repository.RecordHeldNoticeAsync(seeded.Subject.Rule, Quieted, Now, CancellationToken.None);
        var ending = await repository.RecordHeldNoticeAsync(seeded.Twin.Rule, Quieted, Now, CancellationToken.None);
        var ofARuleThatIsOff = await repository.RecordHeldNoticeAsync(seeded.Past.Rule, Quieted, Now, CancellationToken.None);
        await repository.EndNoticeAsync(ending!.ExcursionId, Now.AddMinutes(1), CancellationToken.None);

        ofARuleThatIsOff.Should().BeNull();
        await using var after = Context(seeded.Tenant);
        (await after.AlertExcursions.Where(e => e.HeldSince != null).ToDictionaryAsync(e => e.Id, e => (e.AlertRuleId, e.EndedAt)))
            .Should().BeEquivalentTo(new Dictionary<Guid, (Guid, DateTime?)>
            {
                [standing!.ExcursionId] = (seeded.Subject.Rule, AlertExcursionEntity.NoticeStandingEnd),
                [ending.ExcursionId] = (seeded.Twin.Rule, Now.AddMinutes(1)),
            });
    }
}
