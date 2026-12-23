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
    public enum Before { Sounding, Snoozed, Silenced, Acknowledged, Muted }

    public enum Write
    {
        EndSnoozeAndSend, EndSnoozeQuietly, ExtendSnooze, Snooze, Silence, Release, Repeat, StartClock,
        EndAcknowledgement, EndMutes, Watch, Close, Resolve, ExpireDeliveries, DropMutes,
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
                Id = alert.Rule, TenantId = tenant, Name = name, ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                Severity = AlertRuleSeverity.Warning, ScopeClass = RuleScopeClass.Low, IsEnabled = true,
                Renotify = $$"""{"interval_minutes":{{startedMinutesAgo}},"steps":[]}""",
                CreatedAt = started, UpdatedAt = started,
            });
            var quiet = instance ? before : Before.Sounding;
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = alert.Excursion, TenantId = tenant, AlertRuleId = alert.Rule, StartedAt = started,
                EndedAt = ended ? Now.AddMinutes(-5) : null,
                SilencedAt = quiet == Before.Silenced ? Quieted : null,
                AcknowledgedAt = quiet == Before.Acknowledged ? Quieted : null,
            });
            if (instance)
                db.AlertInstances.Add(new AlertInstanceEntity
                {
                    Id = alert.Instance, TenantId = tenant, AlertExcursionId = alert.Excursion, TriggeredAt = started,
                    Status = ended ? "resolved" : quiet == Before.Acknowledged ? "acknowledged" : "triggered",
                    ResolvedAt = ended ? Now.AddMinutes(-5) : null,
                    SnoozedUntil = quiet == Before.Snoozed ? Quieted : null,
                    SnoozeCount = quiet == Before.Snoozed ? 1 : 0,
                    SuppressionReason = "dnd:all",
                    RenotifyCount = quiet == Before.Acknowledged ? 3 : 0,
                    RenotifyLevel = quiet == Before.Acknowledged ? 2 : 0,
                });
            if (instance)
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, AlertInstanceId = alert.Instance,
                    ChannelType = ChannelType.DiscordChannel, Destination = "1", CreatedAt = started,
                });
            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = member,
                AlertExcursionId = alert.Excursion,
            });
            foreach (var kind in new[] { AlertExcursionEventKind.Acknowledged, AlertExcursionEventKind.Muted, AlertExcursionEventKind.Snoozed })
                db.AlertExcursionEvents.Add(new AlertExcursionEventEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, AlertExcursionId = alert.Excursion,
                    Kind = kind, OccurredAt = Quieted, ActorKind = AlertActorKind.System,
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
                return await alerts.EndLapsedSnoozeAsync(instance, Quieted, null, Now, level: 1, Now, ct) == QuietEnd.EndedHoldingOpening;
            case Write.EndSnoozeQuietly:
                return await alerts.EndLapsedSnoozeAsync(instance, Quieted, null, null, level: 0, null, ct) == QuietEnd.Ended;
            case Write.ExtendSnooze:
                return await alerts.ExtendLapsedSnoozeAsync(instance, Quieted, Now.AddMinutes(10), 2, Now, ct);
            case Write.Snooze:
                return await alerts.RecordSnoozesAsync(
                    [new SnoozeClaim(instance, null, 0, Now.AddMinutes(30), 1)], AlertActor.System("test"), Now, ct);
            case Write.Silence:
                return await alerts.SilenceExcursionAsync(excursion, Now, ct);
            case Write.Release:
                return await alerts.EndSilenceAsync(excursion, Quieted, null, Now, level: 1, Now, ct) == QuietEnd.EndedHoldingOpening;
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
    public async Task A_write_for_one_alert_leaves_every_other_alert_as_it_was(Write write, Before before)
    {
        var seeded = await SeedAsync(before);
        var others = await OthersAsync(seeded);

        (await MakeAsync(write, seeded)).Should().BeTrue();

        (await OthersAsync(seeded)).Should().Be(others);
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
    [InlineData(Write.EndAcknowledgement, Before.Acknowledged)]
    [InlineData(Write.EndMutes, Before.Muted)]
    public async Task An_answer_that_a_gap_ends_is_gone_and_its_escalation_starts_over(Write write, Before before)
    {
        var seeded = await SeedAsync(before);

        await MakeAsync(write, seeded);

        await using var db = Context(seeded.Tenant);
        var excursion = seeded.Subject.Excursion;
        var instance = await db.AlertInstances.SingleAsync(i => i.Id == seeded.Subject.Instance);
        (instance.Status, instance.RenotifyCount, instance.RenotifyLevel, instance.RenotifiedAt)
            .Should().Be(("triggered", 0, 0, (DateTime?)Now));
        (await db.AlertExcursionMutes.AnyAsync(m => m.AlertExcursionId == excursion)).Should().BeFalse();
        (await db.AlertExcursionEvents.Where(e => e.AlertExcursionId == excursion).ToDictionaryAsync(e => e.Kind, e => e.EndedAt))
            .Should().BeEquivalentTo(new Dictionary<AlertExcursionEventKind, DateTime?>
            {
                [AlertExcursionEventKind.Acknowledged] = Now,
                [AlertExcursionEventKind.Muted] = Now,
                [AlertExcursionEventKind.Snoozed] = null,
            });
    }

    public enum Meanwhile { Closed, Acknowledged, InHysteresis, Silenced, Snoozed }

    /// <summary>A repeat that was decided before somebody dealt with the alert, or before it ended, is not sent.</summary>
    [Theory]
    [InlineData(Meanwhile.Closed)]
    [InlineData(Meanwhile.Acknowledged)]
    [InlineData(Meanwhile.InHysteresis)]
    [InlineData(Meanwhile.Silenced)]
    [InlineData(Meanwhile.Snoozed)]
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
            Repository(seeded.Tenant).EnsureInstanceAsync(seeded.Opening.Excursion, Now, whileOpen: true, CancellationToken.None)));
        var ended = await Repository(seeded.Tenant).EnsureInstanceAsync(seeded.Past.Excursion, Now, whileOpen: true, CancellationToken.None);

        await using var db = Context(seeded.Tenant);
        var stored = await db.AlertInstances.SingleAsync(i => i.AlertExcursionId == seeded.Opening.Excursion);
        raised.Should().OnlyContain(i => i!.Id == stored.Id);
        ended.Should().BeNull("an alert that is over is not sent, whatever else is open");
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
                Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, AlertExcursionId = alert.Excursion, Kind = kind,
                OccurredAt = Quieted, ActorKind = AlertActorKind.System, EndedAt = Now.AddMinutes(-minutesAgo),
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

    [Fact]
    public async Task What_is_read_of_one_alert_is_not_anothers()
    {
        var seeded = await SeedAsync(Before.Sounding);
        await using (var db = Context(seeded.Tenant))
        {
            void HomeAssistant(Alert alert, string instance, string status) => db.AlertDeliveries.Add(new()
            {
                Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, AlertInstanceId = alert.Instance,
                ChannelType = ChannelType.HomeAssistant, Destination = instance, Status = status, CreatedAt = Now,
            });
            HomeAssistant(seeded.Subject, "reached", "delivered");
            HomeAssistant(seeded.Subject, "not reached", "failed");
            HomeAssistant(seeded.Twin, "told of another", "delivered");
            await db.SaveChangesAsync();
        }
        var repository = Repository(seeded.Tenant);

        (await repository.GetHomeAssistantInstancesSentExcursionAsync(seeded.Subject.Excursion, CancellationToken.None))
            .Should().Equal("reached");
        (await repository.CountActiveExcursionsAsync(CancellationToken.None)).Should().Be(3, "one of the four has ended");
        (await repository.GetStandingUnevaluableNoticesAsync(null, CancellationToken.None)).Should().BeEmpty("an open alert is no notice");
        (await repository.HadExcursionOpenAtAsync(seeded.Subject.Rule, Now.AddMinutes(-40), CancellationToken.None)).Should().BeFalse();
        (await repository.HadExcursionOpenAtAsync(seeded.Twin.Rule, Now.AddMinutes(-40), CancellationToken.None)).Should().BeTrue();
    }
}
