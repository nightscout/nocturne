using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A long gap in the readings ends an acknowledgement (docs/alerts/engine-semantics.md §6.5.8) through
/// the real engine, orchestrator and repositories: what is stored, what is sent, and what a race or a
/// death in between leaves. On PostgreSQL under the runtime role and Row Level Security, since the end
/// is a compare-and-set in the evaluation's transaction and a second acknowledgement rests on a partial
/// unique index.
/// </summary>
[Trait("Category", "Integration")]
public class LongGapPostgresTests(LongGapPostgresTests.Database database) : IClassFixture<LongGapPostgresTests.Database>
{
    private static readonly DateTime T0 = new(2026, 11, 22, 3, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("long_gap");

    private sealed class Patient
    {
        public required Guid Id { get; init; }
        public required AlertRuleSnapshot Rule { get; init; }
        public required Func<NocturneDbContext> Context { get; init; }
        public readonly FakeTimeProvider Time = new(T0);
        public readonly List<SensorGlucose> Readings = [];
        public readonly List<AlertPayload> Sent = [];
        public readonly HashSet<DndScope> Dnd = [];
        public SensorStateSnapshot? Sensor;
        public bool DeliveryFails;
        public readonly Mock<IExcursionResolutionHandler> Resolution = new();

        /// <summary>Runs while an alert is sent again.</summary>
        public Func<Task> WhileSending = () => Task.CompletedTask;

        private SuppliedContextFactory Contexts => new(Context);

        public AlertRepository Alerts => new(Contexts);

        public AlertTrackerRepository Trackers => new(Contexts);

        public DateTime Now => Time.GetUtcNow().UtcDateTime;

        public void At(double minutes) => Time.SetUtcNow(T0.AddMinutes(minutes));

        /// <summary>A reading taken <paramref name="late"/> minutes ago and stored now, with no evaluation.</summary>
        public SensorGlucose Store(double mgdl, double late = 0)
        {
            var reading = new SensorGlucose
            {
                Id = Guid.CreateVersion7(),
                Timestamp = Now.AddMinutes(-late),
                CreatedAt = Now,
                Mgdl = mgdl,
            };
            Readings.Add(reading);
            return reading;
        }

        /// <summary>One pass over the newest stored reading, as a glucose write starts it.</summary>
        public async Task EvaluateAsync()
        {
            var canonical = new Mock<ICanonicalGlucoseService>();
            canonical
                .Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime since, CancellationToken _) => Readings.Where(r => r.Timestamp >= since).ToList());
            canonical.LooksBackOver(() => Readings);
            canonical
                .Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Readings.MaxBy(r => r.Timestamp));
            var enricher = new Mock<ISensorContextEnricher>();
            enricher
                .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) => c with { ActiveDndScopes = Dnd, SensorState = Sensor });
            var delivery = new Mock<IAlertDeliveryService>();
            delivery
                .Setup(d => d.RenotifyAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, IReadOnlyList<AlertRuleChannelSnapshot> _, AlertPayload payload, CancellationToken _) =>
                {
                    if (DeliveryFails)
                        throw new InvalidOperationException("The process died");
                    Sent.Add(payload);
                    return WhileSending();
                });
            var tenant = SettableTenantAccessor.Resolved(Id);
            var opened = new Mock<IExcursionOpenedHandler>();
            opened
                .Setup(h => h.HandleOpenedAsync(
                    It.IsAny<AlertRuleSnapshot>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<SensorContext>(), It.IsAny<Guid>(),
                    It.IsAny<bool>(), It.IsAny<IReadOnlyList<AlertMetPoint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(async (AlertRuleSnapshot _, Guid excursion, DateTime owedAt, SensorContext _, Guid _, bool _,
                    IReadOnlyList<AlertMetPoint> _, bool _, CancellationToken ct) =>
                {
                    await Alerts.EnsureInstanceAsync(excursion, owedAt, whileOpen: false, metBy: [], ct);
                    await Alerts.SettleTransitionAsync(excursion, ExcursionTransitionType.ExcursionOpened, owedAt, ct);
                });
            var rules = new Mock<IAlertRuleRepository>();
            rules
                .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
            var gate = new AlertRuleEvaluationGate();
            var log = new ListLogger<AlertOrchestrator>();
            // A new engine per pass, as after a restart: everything it knows is stored.
            var orchestrator = new AlertOrchestrator(
                new RustBackedAlertEngine(
                    Trackers, gate, new AlertEngineErrors(new TestMeterFactory(), Time), new ConditionVersionLog(),
                    new NotTrueRecordingFloor(Time), canonical.Object, Time, NullLogger<RustBackedAlertEngine>.Instance),
                new StoredSupersession(Alerts), gate, new AlertRuleDecisions(Time), tenant, enricher.Object, opened.Object, Resolution.Object,
                Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IClockAnomalyNotice>(), Mock.Of<IAlertSupersessionCheck>(),
                new AcknowledgementEndedHandler(
                    Alerts,
                    new AlertRenotifier(
                        tenant, Alerts, rules.Object, delivery.Object, enricher.Object, canonical.Object, Time,
                        NullLogger<AlertRenotifier>.Instance),
                    Resolution.Object, NullLogger<AcknowledgementEndedHandler>.Instance),
                log);

            var newest = Readings.MaxBy(r => r.Timestamp)!;
            await orchestrator.EvaluateRulesAsync(
                [Rule], new HashSet<Guid> { Rule.Id }, CanonicalAlertEvaluator.ContextFor(newest, default), readAt: 1, runsAgain: false,
                CancellationToken.None);
            if (!DeliveryFails)
                log.Entries.Where(e => e.Exception is not null).Should().BeEmpty();
        }

        public async Task ReadAsync(double minutes, double mgdl = 60)
        {
            At(minutes);
            Store(mgdl);
            await EvaluateAsync();
        }

        public AlertAcknowledgementService Acknowledgements(ITenantMemberService? members = null) => new(
            Contexts, Mock.Of<ISignalRBroadcastService>(), members ?? Mock.Of<ITenantMemberService>(),
            Mock.Of<IEngineAlarmRelay>(), AlertReceipts.Over(Contexts, Time), Lifecycles.Engine(Time),
            NullLogger<AlertAcknowledgementService>.Instance, Time);

        public async Task AcknowledgeAsync(double minutes, string by = "Sam")
        {
            At(minutes);
            var excursion = await ExcursionAsync();
            (await Acknowledgements().AcknowledgeExcursionAsync(
                Id, excursion.Id, by, AlertAcknowledgementAuthority.System, broadcast: false, CancellationToken.None,
                new AcknowledgementOrigin("Phone app", Now)))
                .Should().Be(AlertAcknowledgementOutcome.Acknowledged);
        }

        /// <summary>The rule's one excursion with its instances: more than one fails.</summary>
        public async Task<AlertExcursionEntity> ExcursionAsync()
        {
            await using var db = Context();
            return await db.AlertExcursions.AsNoTracking().Include(e => e.Instances).SingleAsync();
        }

        public async Task EditAsync(Action<AlertExcursionEntity> edit)
        {
            await using var db = Context();
            edit(await db.AlertExcursions.Include(e => e.Instances).SingleAsync());
            await db.SaveChangesAsync();
        }

        public async Task<IReadOnlyList<AlertTimelineEntryKind>> TimelineAsync()
        {
            await using var db = Context();
            var excursion = await db.AlertExcursions.SingleAsync();
            var timeline = await AlertTimeline.ReadAsync(
                db, [excursion.Id], Array.Empty<Guid>().ToLookup(id => id, _ => (AlertReceipt)null!), CancellationToken.None);
            return timeline[excursion.Id].Select(e => e.Kind).ToList();
        }
    }

    private async Task<Patient> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"gap-{tenant:N}", "Gap");
        }

        NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, tenant);
        var row = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
            Severity = AlertRuleSeverity.Critical,
            ScopeClass = RuleScopeClass.Low,
            IsEnabled = true,
            CreatedAt = T0,
            UpdatedAt = T0,
        };
        await using (var db = Context())
        {
            db.AlertRules.Add(row);
            await db.SaveChangesAsync();
        }

        return new Patient
        {
            Id = tenant,
            Context = Context,
            Rule = new AlertRuleSnapshot(
                row.Id, tenant, row.Name, row.ConditionType, row.ConditionParams, row.Severity, "{}", 0, false, null)
            {
                ScopeClass = RuleScopeClass.Low,
            },
        };
    }

    /// <summary>A low that opened at 0, was acknowledged at 1 and judged low again at 5.</summary>
    private async Task<Patient> AcknowledgedLowAsync()
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await patient.AcknowledgeAsync(1);
        await patient.ReadAsync(5);
        return patient;
    }

    [NativeFact]
    public async Task A_low_after_five_hours_without_readings_is_sent_again_once_on_the_same_excursion()
    {
        var patient = await AcknowledgedLowAsync();

        await patient.ReadAsync(305);

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().BeNull();
        excursion.AcknowledgedBy.Should().BeNull();
        excursion.AcknowledgedApp.Should().BeNull("the app goes with the acknowledgement it sent");
        excursion.AcknowledgementGivenAt.Should().BeNull();
        excursion.WatchedUntil.Should().BeNull();
        excursion.EndedAt.Should().BeNull();
        excursion.StartedAt.Should().Be(T0);
        excursion.OpenedOwedAt.Should().BeNull("the send finished");
        var instance = excursion.Instances.Should().ContainSingle().Subject;
        instance.Status.Should().Be("triggered");
        instance.RenotifiedAt.Should().Be(patient.Now);
        instance.RenotifyCause.Should().Be(AlertRenotifyCauses.Gap);
        patient.Sent.Should().ContainSingle();

        await patient.ReadAsync(310);
        patient.Sent.Should().ContainSingle("the low is sent once for the gap");
        (await patient.Alerts.GetActiveAlertSnapshotsAsync(CancellationToken.None))[patient.Rule.Id]
            .UnacknowledgedSince.Should().Be(T0.AddMinutes(305), "an escalation waits from the end of the acknowledgement");
    }

    [NativeFact]
    public async Task The_repeats_of_a_low_sent_again_after_a_gap_count_from_that_send()
    {
        var patient = await SeedAsync();
        await using (var db = patient.Context())
        {
            (await db.AlertRules.SingleAsync()).Renotify = """{"interval_minutes":15}""";
            await db.SaveChangesAsync();
        }
        await patient.ReadAsync(0);
        (await patient.ExcursionAsync()).RenotifyFrom.Should().Be(T0);
        await patient.AcknowledgeAsync(1);
        await patient.ReadAsync(5);

        await patient.ReadAsync(305);

        (await patient.ExcursionAsync()).RenotifyFrom.Should().Be(T0.AddMinutes(305));
    }

    [NativeFact]
    public async Task It_can_be_acknowledged_again_and_the_timeline_keeps_both()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.ReadAsync(305);

        await patient.AcknowledgeAsync(306, "Alex");

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().Be(patient.Now);
        excursion.AcknowledgedBy.Should().Be("Alex");
        (await patient.TimelineAsync()).Should().Equal(
            AlertTimelineEntryKind.Acknowledged, AlertTimelineEntryKind.AcknowledgementEnded, AlertTimelineEntryKind.Acknowledged);
        await patient.ReadAsync(310);
        await patient.ReadAsync(340);
        patient.Sent.Should().ContainSingle();
    }

    private const string OldAnswer = "an answer from before the gap";

    public static TheoryData<bool, bool> EveryoneOrOneMemberForOneOrForAll => new()
    {
        { true, false }, { true, true }, { false, false },
    };

    /// <summary>
    /// Answers the low at <paramref name="arrives"/> with an answer given at <paramref name="given"/>: for
    /// everyone, by its id or with an acknowledge-all, or as one member's mute.
    /// </summary>
    /// <returns>Whether the answer applied.</returns>
    private static async Task<bool> AnswerLateAsync(
        Patient patient, double arrives, DateTime? given, bool forEveryone = true, bool all = false, Guid? member = null)
    {
        patient.At(arrives);
        var id = (await patient.ExcursionAsync()).Id;
        var origin = new AcknowledgementOrigin("Phone app", given);
        if (all)
            return (await patient.Acknowledgements().AcknowledgeAllAsync(patient.Id, OldAnswer, CancellationToken.None, origin))
                .Contains(id);

        var caller = forEveryone
            ? AlertAcknowledgementAuthority.System
            : new AlertAcknowledgementAuthority(member ?? await MemberAsync(patient), new HashSet<string>());
        var outcome = await patient.Acknowledgements().AcknowledgeExcursionAsync(
            patient.Id, id, OldAnswer, caller, broadcast: false, CancellationToken.None, origin);
        if (outcome == AlertAcknowledgementOutcome.SentAgain)
            return false;
        outcome.Should().Be(forEveryone ? AlertAcknowledgementOutcome.Acknowledged : AlertAcknowledgementOutcome.Muted);
        return true;
    }

    private static async Task<Guid> MemberAsync(Patient patient)
    {
        var member = Guid.NewGuid();
        await using var db = patient.Context();
        db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member" });
        await db.SaveChangesAsync();
        return member;
    }

    /// <summary>A member's mute that arrives at <paramref name="arrives"/>, given then or at <paramref name="given"/>.</summary>
    private static async Task MuteLateAsync(Patient patient, double arrives, DateTime? given = null)
    {
        (await AnswerLateAsync(patient, arrives, given, forEveryone: false)).Should().BeTrue();
        // The save stamps the wall clock's time.
        await using var db = patient.Context();
        await db.AlertExcursionMutes.Where(m => m.CreatedAt > T0.AddDays(1))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.CreatedAt, patient.Now));
    }

    private static async Task<(DateTime? AcknowledgedAt, int Mutes, int Events, string Status)> AnswersAsync(Patient patient)
    {
        var excursion = await patient.ExcursionAsync();
        await using var db = patient.Context();
        return (excursion.AcknowledgedAt, await db.AlertExcursionMutes.CountAsync(),
            await db.AlertExcursionEvents.CountAsync(), excursion.Instances.Single().Status);
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task An_answer_given_before_the_gap_ended_the_first_one_leaves_the_low_open(bool forEveryone, bool all)
    {
        var patient = await AcknowledgedLowAsync();
        await patient.ReadAsync(305);

        (await AnswerLateAsync(patient, 306, T0.AddMinutes(305).AddMilliseconds(-1), forEveryone, all)).Should().BeFalse();

        (await AnswersAsync(patient)).Should().Be(((DateTime?)null, 0, 1, "triggered"));
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task An_answer_given_as_or_after_the_low_was_sent_again_or_at_no_known_time_applies(bool forEveryone, bool all)
    {
        foreach (var given in new DateTime?[] { T0.AddMinutes(305), null })
        {
            var patient = await AcknowledgedLowAsync();
            await patient.ReadAsync(305);

            (await AnswerLateAsync(patient, 306, given, forEveryone, all)).Should().BeTrue();

            (await AnswersAsync(patient)).Should().Be(
                (forEveryone ? patient.Now : (DateTime?)null, forEveryone ? 0 : 1, 2, forEveryone ? "acknowledged" : "triggered"));
        }
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task An_old_answer_is_no_answer_after_a_gap_that_ended_only_a_mute(bool forEveryone, bool all)
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteLateAsync(patient, 1);
        await patient.ReadAsync(5);
        await patient.ReadAsync(305);
        patient.Sent.Should().ContainSingle();

        (await AnswerLateAsync(patient, 306, T0.AddMinutes(200), forEveryone, all)).Should().BeFalse();

        (await AnswersAsync(patient)).Should().Be(((DateTime?)null, 0, 1, "triggered"));
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_answer_is_no_answer_to_a_quiet_low_whose_first_one_the_gap_ended(bool silence)
    {
        var patient = await AcknowledgedLowAsync();
        await patient.EditAsync(e =>
        {
            if (silence)
                e.SilencedAt = T0.AddMinutes(2);
            else
                e.Instances.Single().SnoozedUntil = T0.AddMinutes(400);
        });
        await patient.ReadAsync(305);
        patient.Sent.Should().BeEmpty();

        (await AnswerLateAsync(patient, 306, T0.AddMinutes(200))).Should().BeFalse();
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_from_a_clock_that_was_reset_applies(bool forEveryone)
    {
        var patient = await AcknowledgedLowAsync();
        await patient.ReadAsync(305);

        (await AnswerLateAsync(patient, 306, T0.AddMilliseconds(-1), forEveryone)).Should().BeTrue();
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task An_old_answer_that_arrives_just_before_the_reading_that_ends_the_gap_ends_with_it(bool forEveryone, bool all)
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteLateAsync(patient, 1);
        await patient.ReadAsync(5);
        if (forEveryone)
            (await AnswerLateAsync(patient, 304, T0.AddMinutes(10), all: all)).Should().BeTrue();
        else
            await MuteLateAsync(patient, 304, T0.AddMinutes(10));

        await patient.ReadAsync(305);

        patient.Sent.Should().ContainSingle();
        (await AnswersAsync(patient)).Should().Be(((DateTime?)null, 0, 2, "triggered"));
        await using var db = patient.Context();
        (await db.AlertExcursionEvents.Select(e => e.EndedAt).ToListAsync()).Should().AllBeEquivalentTo(patient.Now);
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_answer_given_inside_the_gap_stands(bool forEveryone)
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteLateAsync(patient, 1);
        await patient.ReadAsync(5);
        if (forEveryone)
            (await AnswerLateAsync(patient, 304, T0.AddMinutes(290))).Should().BeTrue();
        else
            await MuteLateAsync(patient, 304, T0.AddMinutes(290));

        await patient.ReadAsync(305);

        if (forEveryone)
        {
            (await patient.ExcursionAsync()).AcknowledgedAt.Should().Be(T0.AddMinutes(304));
            return;
        }
        await using var db = patient.Context();
        (await db.AlertExcursionMutes.SingleAsync()).GivenAt.Should().Be(T0.AddMinutes(290));
        (await db.AlertExcursionEvents.CountAsync(e => e.EndedAt == null)).Should().Be(1);
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_answer_with_no_gap_in_the_readings_stands(bool answeredBefore)
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        if (answeredBefore)
            await MuteLateAsync(patient, 1);
        for (var minute = 5; minute <= 60; minute += 5)
            await patient.ReadAsync(minute);
        (await AnswerLateAsync(patient, 61, T0.AddMinutes(2))).Should().BeTrue();

        await patient.ReadAsync(65);
        await patient.ReadAsync(70);

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().Be(T0.AddMinutes(61));
        patient.Sent.Should().BeEmpty();
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task An_old_answer_waits_for_the_evaluation_that_is_ending_the_first_one(bool forEveryone, bool all)
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteLateAsync(patient, 1);
        var member = await MemberAsync(patient);
        var read = (await patient.Trackers.GetTrackerStateAsync(patient.Rule.Id))!;

        Task<bool>? late = null;
        await patient.Trackers.ExecuteInTransactionAsync(async (trackers, ct) =>
        {
            await trackers.EndAcknowledgementAsync(
                read.ActiveExcursionId!.Value, read.Answer!, T0.AddMinutes(305), T0.AddMinutes(275), renotify: true,
                renotifyFrom: null, ct);
            late = AnswerLateAsync(patient, 306, T0.AddMinutes(200), forEveryone, all, member);
            (await Task.WhenAny(late, Task.Delay(TimeSpan.FromSeconds(2), ct))).Should().NotBeSameAs(late);
            return true;
        }, CancellationToken.None);

        (await late!).Should().BeFalse();
        (await AnswersAsync(patient)).Should().Be(((DateTime?)null, 0, 1, "triggered"));
    }

    [NativeFact]
    public async Task An_old_answer_does_not_undo_a_new_one()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.ReadAsync(305);
        var member = await MemberAsync(patient);
        (await AnswerLateAsync(patient, 306, null, forEveryone: false, member: member)).Should().BeTrue();
        (await AnswerLateAsync(patient, 307, T0.AddMinutes(200), forEveryone: false, member: member))
            .Should().BeTrue("the member has muted it since");

        await patient.AcknowledgeAsync(308, "Alex");
        (await AnswerLateAsync(patient, 309, T0.AddMinutes(200))).Should().BeTrue("it is acknowledged");

        (await patient.ExcursionAsync()).AcknowledgedBy.Should().Be("Alex");
    }

    [NativeTheory]
    [MemberData(nameof(EveryoneOrOneMemberForOneOrForAll))]
    public async Task A_repeat_or_a_snooze_that_ended_keeps_an_answer_given_before_it(bool forEveryone, bool all)
    {
        foreach (var cause in new[] { AlertRenotifyCauses.Interval, AlertRenotifyCauses.SnoozeLapse })
        {
            var patient = await SeedAsync();
            await patient.ReadAsync(0);
            await patient.EditAsync(e =>
            {
                e.Instances.Single().RenotifiedAt = T0.AddMinutes(20);
                e.Instances.Single().RenotifyCause = cause;
            });

            (await AnswerLateAsync(patient, 25, T0.AddMinutes(10), forEveryone, all)).Should().BeTrue();
        }
    }

    [NativeFact]
    public async Task An_acknowledge_all_answers_the_other_alerts()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.ReadAsync(305);
        var other = Guid.NewGuid();
        await using (var db = patient.Context())
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = other, TenantId = patient.Id, Name = "Other", ConditionType = AlertConditionType.Threshold,
                ConditionParams = "{}", IsEnabled = true,
            });
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = other, TenantId = patient.Id, AlertRuleId = other, StartedAt = T0.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        }

        patient.At(306);
        var answered = await patient.Acknowledgements().AcknowledgeAllAsync(
            patient.Id, OldAnswer, CancellationToken.None, new AcknowledgementOrigin("Phone app", T0.AddMinutes(200)));

        answered.Should().Equal(other);
        await using var stored = patient.Context();
        (await stored.AlertExcursions.Where(e => e.AcknowledgedAt != null).Select(e => e.Id).ToListAsync()).Should().Equal(other);
    }

    [NativeFact]
    public async Task A_gap_of_thirty_minutes_keeps_the_acknowledgement_and_is_measured_from_the_stored_reading()
    {
        var patient = await AcknowledgedLowAsync();
        (await patient.ExcursionAsync()).WatchedUntil.Should().Be(T0.AddMinutes(5));

        await patient.ReadAsync(35);

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().Be(T0.AddMinutes(1));
        excursion.WatchedUntil.Should().Be(T0.AddMinutes(35));
        patient.Sent.Should().BeEmpty();
    }

    [NativeTheory]
    [InlineData(5)]
    [InlineData(1500)]
    public async Task A_batch_from_an_uploader_that_was_offline_fills_the_gap_however_old_the_acknowledgement(int watchedUntil)
    {
        var patient = await AcknowledgedLowAsync();
        await patient.EditAsync(e => e.WatchedUntil = T0.AddMinutes(watchedUntil));
        patient.At(watchedUntil + 45);
        foreach (var late in new[] { 40, 30, 20, 10, 0 })
            patient.Store(60, late);

        await patient.EvaluateAsync();

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().NotBeNull();
        patient.Sent.Should().BeEmpty();
    }

    [NativeFact]
    public async Task A_batch_after_five_hours_does_not_fill_it_nor_do_readings_without_a_value()
    {
        var patient = await AcknowledgedLowAsync();
        patient.At(305);
        for (var late = 295; late >= 0; late -= 5)
            patient.Store(60, late);
        await patient.EvaluateAsync();
        patient.Sent.Should().ContainSingle();

        await patient.AcknowledgeAsync(306);
        await patient.ReadAsync(310);
        patient.At(350);
        patient.Store(0, late: 20);
        await patient.ReadAsync(350);
        patient.Sent.Should().HaveCount(2);
    }

    [NativeFact]
    public async Task Five_hours_of_stored_readings_sent_one_at_a_time_do_not_fill_it()
    {
        var patient = await AcknowledgedLowAsync();
        for (var taken = 10; taken <= 305; taken += 5)
        {
            patient.At(305);
            patient.Store(60, 305 - taken);
            await patient.EvaluateAsync();
        }

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().BeNull();
        patient.Sent.Should().ContainSingle();
    }

    [NativeFact]
    public async Task Readings_on_time_from_a_sensor_in_error_do_not_fill_it()
    {
        var patient = await AcknowledgedLowAsync();
        patient.Sensor = new SensorStateSnapshot(SensorState.Error, T0.AddMinutes(10));
        for (var minute = 10; minute <= 120; minute += 5)
            await patient.ReadAsync(minute);
        patient.Sent.Should().BeEmpty();

        patient.Sensor = null;
        await patient.ReadAsync(125);

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().BeNull();
        patient.Sent.Should().ContainSingle();
    }

    [NativeFact]
    public async Task An_old_acknowledgement_stored_before_the_gap_was_measured_is_sent_once()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.EditAsync(e => e.WatchedUntil = null);
        await patient.ReadAsync(30);
        (await patient.ExcursionAsync()).AcknowledgedAt.Should().NotBeNull("it is not more than 30 minutes old");

        await patient.EditAsync(e => e.WatchedUntil = null);
        await patient.ReadAsync(35);
        await patient.ReadAsync(40);

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().BeNull();
        patient.Sent.Should().ContainSingle();
    }

    [NativeFact]
    public async Task A_send_that_dies_stays_owed_for_the_sweep()
    {
        var patient = await AcknowledgedLowAsync();
        patient.DeliveryFails = true;

        await patient.ReadAsync(305);

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().BeNull();
        excursion.OpenedOwedAt.Should().Be(patient.Now);
        excursion.Instances.Single().RenotifiedAt.Should().Be(patient.Now);
    }

    [NativeTheory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task A_low_that_closes_while_it_is_sent_again_is_closed_again_after_the_send(bool closes, int closedAgain)
    {
        var patient = await AcknowledgedLowAsync();
        var excursion = (await patient.ExcursionAsync()).Id;
        if (closes)
            patient.WhileSending = () => patient.EditAsync(e => e.EndedAt = patient.Now);

        await patient.ReadAsync(305);

        patient.Sent.Should().ContainSingle();
        patient.Resolution.Verify(
            h => h.CloseAgainIfEndedAsync(excursion, patient.Id, It.IsAny<CancellationToken>()), Times.Exactly(closedAgain));
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Do_not_disturb_holds_the_send_back_of_an_alert_sent_before_or_not_and_leaves_nothing_owed(bool sentBefore)
    {
        var patient = await AcknowledgedLowAsync();
        await using (var db = patient.Context())
        {
            // A critical alert goes through Do Not Disturb; a warning does not.
            (await db.AlertRules.SingleAsync()).Severity = AlertRuleSeverity.Warning;
            await db.SaveChangesAsync();
        }
        var warning = new Patient
        {
            Id = patient.Id,
            Context = patient.Context,
            Rule = patient.Rule with { Severity = AlertRuleSeverity.Warning },
        };
        warning.Readings.AddRange(patient.Readings);
        warning.Dnd.Add(DndScope.All);
        var instance = (await warning.ExcursionAsync()).Instances.Single().Id;
        if (sentBefore)
        {
            await using var db = warning.Context();
            db.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = warning.Id,
                AlertInstanceId = instance,
                ChannelType = ChannelType.InApp,
                Destination = "member",
                Status = "delivered",
                CreatedAt = T0,
            });
            await db.SaveChangesAsync();
        }
        else
        {
            await warning.Alerts.MarkInstanceSuppressedAsync(instance, "dnd:all", CancellationToken.None);
        }

        await warning.ReadAsync(305);

        warning.Sent.Should().BeEmpty();
        var excursion = await warning.ExcursionAsync();
        excursion.AcknowledgedAt.Should().BeNull();
        excursion.OpenedOwedAt.Should().BeNull();
        excursion.Instances.Single().SuppressionReason.Should().Be("dnd:all", "without it the clock faces sound");
    }

    [NativeFact]
    public async Task A_snooze_keeps_the_alert_quiet_until_it_lapses()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.EditAsync(e => e.Instances.Single().SnoozedUntil = T0.AddMinutes(400));

        await patient.ReadAsync(305);

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().BeNull("its lapse must find the alert unanswered");
        excursion.OpenedOwedAt.Should().BeNull();
        excursion.Instances.Single().SnoozedUntil.Should().Be(T0.AddMinutes(400));
        excursion.Instances.Single().RenotifiedAt.Should().BeNull();
        patient.Sent.Should().BeEmpty();
    }

    [NativeFact]
    public async Task An_acknowledgement_that_lands_after_the_evaluation_read_the_old_one_stands()
    {
        var patient = await AcknowledgedLowAsync();
        var read = (await patient.Trackers.GetTrackerStateAsync(patient.Rule.Id))!;
        await patient.EditAsync(e => e.AcknowledgedAt = T0.AddMinutes(304));

        (await patient.Trackers.EndAcknowledgementAsync(
            read.ActiveExcursionId!.Value, read.Answer!, T0.AddMinutes(305), T0.AddMinutes(275), renotify: true, renotifyFrom: null))
            .Should().BeNull();
        await patient.Trackers.WatchExcursionAsync(read.ActiveExcursionId!.Value, read.Answer!, T0.AddMinutes(305));

        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().Be(T0.AddMinutes(304));
        excursion.WatchedUntil.Should().Be(T0.AddMinutes(5));
        excursion.OpenedOwedAt.Should().BeNull();
    }

    /// <summary>The evaluation that read the quiet sends nothing, since the end of it does.</summary>
    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_quiet_that_ended_after_the_evaluation_read_it_leaves_the_alert_to_the_next(bool silence)
    {
        var patient = await AcknowledgedLowAsync();
        void Quiet(AlertExcursionEntity excursion, DateTime? at)
        {
            if (silence)
                excursion.SilencedAt = at;
            else
                excursion.Instances.Single().SnoozedUntil = at;
        }
        await patient.EditAsync(e => Quiet(e, T0.AddMinutes(10)));
        var read = (await patient.Trackers.GetTrackerStateAsync(patient.Rule.Id))!;
        await patient.EditAsync(e => Quiet(e, null));

        await patient.Trackers.EndAcknowledgementAsync(
            read.ActiveExcursionId!.Value, read.Answer!, T0.AddMinutes(305), T0.AddMinutes(275), renotify: false, renotifyFrom: null);

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().Be(T0.AddMinutes(1));
        await patient.ReadAsync(305);
        patient.Sent.Should().ContainSingle();
    }

    [NativeFact]
    public async Task A_release_decided_before_the_acknowledgement_ended_does_not_end_the_silence()
    {
        var patient = await AcknowledgedLowAsync();
        await patient.EditAsync(e => e.SilencedAt = T0.AddMinutes(2));

        await patient.ReadAsync(305);

        patient.Sent.Should().BeEmpty("the release sends it");
        var excursion = await patient.ExcursionAsync();
        excursion.AcknowledgedAt.Should().BeNull();
        excursion.SilencedAt.Should().NotBeNull();
        (await patient.Alerts.EndSilenceAsync(
            excursion.Id, T0.AddMinutes(2), endedAt: T0.AddMinutes(3), hysteresisStartedAt: null, renotifyAt: null, level: 0, renotifyFrom: null, mutedBy: null,
            CancellationToken.None))
            .Should().Be(QuietEnd.Lost, "it was decided on an acknowledged alert, so it would send nothing");
    }

    [NativeFact]
    public async Task Two_evaluations_that_read_the_same_mute_send_the_alert_once()
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteAsync(patient, 1);
        var read = (await patient.Trackers.GetTrackerStateAsync(patient.Rule.Id))!;

        Task<Guid?> End() => patient.Trackers.EndAcknowledgementAsync(
            read.ActiveExcursionId!.Value, read.Answer!, T0.AddMinutes(305), T0.AddMinutes(275), renotify: true, renotifyFrom: null);

        (await End()).Should().NotBeNull();
        (await End()).Should().BeNull();
    }

    [NativeFact]
    public async Task A_members_mute_ends_as_an_acknowledgement_does_and_the_escalation_goes_on()
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteAsync(patient, 1);
        await patient.EditAsync(e => e.Instances.Single().RenotifyCount = 2);
        await patient.ReadAsync(5);
        patient.Sent.Should().BeEmpty();

        await patient.ReadAsync(305);

        patient.Sent.Should().ContainSingle();
        await using var after = patient.Context();
        (await after.AlertExcursionMutes.AnyAsync()).Should().BeFalse();
        (await after.AlertInstances.SingleAsync()).RenotifyCount.Should().Be(2, "nobody acknowledged it for everyone");
    }

    [NativeFact]
    public async Task A_mute_made_inside_the_gap_stands()
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await MuteAsync(patient, 1);
        await patient.ReadAsync(5);
        var inside = await MuteAsync(patient, 300);

        await patient.ReadAsync(305);

        patient.Sent.Should().ContainSingle();
        await using (var after = patient.Context())
            (await after.AlertExcursionMutes.SingleAsync()).SubjectId.Should().Be(inside);
        await patient.ReadAsync(310);
        patient.Sent.Should().ContainSingle();
    }

    /// <summary>A new member's mute at <paramref name="minutes"/>; returns the member.</summary>
    private static async Task<Guid> MuteAsync(Patient patient, double minutes)
    {
        patient.At(minutes);
        await using var db = patient.Context();
        var member = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Member", Username = $"m-{Guid.NewGuid():N}" };
        var mute = new AlertExcursionMuteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = patient.Id,
            SubjectId = member.Id,
            AlertExcursionId = (await db.AlertExcursions.SingleAsync()).Id,
            CreatedAt = patient.Now,
        };
        db.Subjects.Add(member);
        db.AlertExcursionMutes.Add(mute);
        await db.SaveChangesAsync();
        // The save stamps the wall clock's time.
        await db.AlertExcursionMutes.Where(m => m.Id == mute.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.CreatedAt, patient.Now));
        return member.Id;
    }

    [NativeFact]
    public async Task An_info_alert_acknowledged_as_it_was_sent_is_not_sent_again()
    {
        var patient = await SeedAsync();
        await patient.ReadAsync(0);
        await patient.AcknowledgeAsync(0, AlertExcursion.AutoAcknowledgedBy);

        await patient.ReadAsync(305);

        (await patient.ExcursionAsync()).AcknowledgedAt.Should().NotBeNull();
        patient.Sent.Should().BeEmpty();
    }
}
