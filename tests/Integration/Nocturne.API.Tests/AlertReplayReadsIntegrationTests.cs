using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An alert replay reads the facts of its steps through a <see cref="HistoryReadWindow"/>: each step gets what a read of
/// its own would give it, and the reads do not grow with the steps.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class AlertReplayReadsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime End = DateTime.UtcNow.Date.AddDays(-1);
    private static readonly DateTime Start = End.AddHours(-30);

    private static readonly Guid Tracker = Guid.CreateVersion7();
    private static readonly Guid ScheduledTracker = Guid.CreateVersion7();

    private static readonly (AlertConditionType Type, string Operands)[] Conditions =
    [
        (AlertConditionType.TempBasal, """ "metric":"rate","operator":"<=","value":0 """),
        (AlertConditionType.Iob, """ "operator":">","value":5 """),
        (AlertConditionType.Cob, """ "operator":">","value":50 """),
        (AlertConditionType.Reservoir, """ "operator":"<=","value":20 """),
        (AlertConditionType.SiteAge, """ "operator":">=","minutes":4320 """),
        (AlertConditionType.SensorAge, """ "operator":">=","minutes":14400 """),
        (AlertConditionType.LoopStale, """ "operator":">","minutes":30 """),
        (AlertConditionType.LoopEnactionStale, """ "operator":">","minutes":30 """),
        (AlertConditionType.PumpSuspended, """ "is_active":true """),
        (AlertConditionType.UploaderBattery, """ "operator":"<=","value":20 """),
        (AlertConditionType.TransmitterBattery, """ "metric":"voltage_a","operator":"<","value":300 """),
        (AlertConditionType.OverrideActive, """ "is_active":true """),
        (AlertConditionType.SensitivityRatio, """ "operator":">","value":1.2 """),
        (AlertConditionType.EventualGlucose, """ "operator":"<","value":80 """),
        (AlertConditionType.Predicted, """ "operator":"<","value":70,"within_minutes":30 """),
        (AlertConditionType.GlucoseBucket, """ "buckets":["low"] """),
        (AlertConditionType.Threshold, """ "operator":"<","value_from":{"fact":"target_low"} """),
        (AlertConditionType.TimeSinceLastCarb, """ "operator":">","minutes":240 """),
        (AlertConditionType.TimeSinceLastFluid, """ "operator":">","minutes":240 """),
        (AlertConditionType.SleepSessionActive, """ "is_active":true """),
        (AlertConditionType.PumpState, """ "mode":"Manual","is_active":true """),
        (AlertConditionType.StateSpanActive, """ "category":"Exercise","is_active":true """),
        (AlertConditionType.StateSpanActive, """ "category":"TemporaryTarget","is_active":true """),
        (AlertConditionType.StateSpanActive, """ "category":"Profile","is_active":true """),
        (AlertConditionType.TrackerAge, $$""" "tracker_definition_id":"{{Tracker}}","operator":">=","minutes":600 """),
        (AlertConditionType.TrackerAge, $$""" "tracker_definition_id":"{{ScheduledTracker}}","operator":">=","minutes":600 """),
    ];

    private static AlertRuleSnapshot Rule((AlertConditionType Type, string Operands) condition) =>
        new(Guid.CreateVersion7(), Guid.Empty, condition.Type.ToString(), condition.Type,
            $$"""{"schema_version":2,{{condition.Operands}}}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);

    private readonly List<DateTime> _edges = [];

    private T At<T>(T row, DateTime at) where T : class
    {
        dynamic record = row;
        (record.Id, record.TenantId, record.Timestamp) = (Guid.CreateVersion7(), Fixture.TenantId, at);
        record.Device ??= "loop";
        record.DataSource ??= "loop";
        return row;
    }

    private StateSpanEntity Span(StateSpanCategory category, string state, double startHour, double? endHour, string? metadata = null)
    {
        var start = End.AddHours(startHour);
        DateTime? end = endHour is { } hour ? End.AddHours(hour) : null;
        _edges.Add(start);
        if (end is { } at)
            _edges.Add(at);
        return new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            Category = category.ToString(),
            State = state,
            StartTimestamp = start,
            EndTimestamp = end,
            Source = "loop",
            MetadataJson = metadata,
        };
    }

    private async Task SeedAsync()
    {
        TimeValueRow[] Schedule(double night, double day) => [new("00:00", night), new("06:30", day), new("21:15", night)];
        object Store(double night, double day) => new
        {
            dia = 6,
            timezone = "UTC",
            units = "mg/dl",
            basal = Schedule(night, day),
            sens = Schedule(50, 40),
            carbratio = Schedule(10, 8),
            target_low = Schedule(90, 80),
            target_high = Schedule(130, 120),
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", new
        {
            defaultProfile = "Default",
            startDate = End.AddDays(-30).ToString("O"),
            mills = End.AddDays(-30).ToMills(),
            store = new Dictionary<string, object> { ["Default"] = Store(0.6, 1.1), ["Sport"] = Store(0.3, 0.5) },
        })).EnsureSuccessStatusCode();
        foreach (var (hour, profile, minutes) in new[] { (-20.0, "Sport", 90), (-9.0, "Sport", 0), (-4.0, "Default", 0) })
        {
            _edges.Add(End.AddHours(hour));
            _edges.Add(End.AddHours(hour).AddMinutes(minutes));
            (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new
            {
                eventType = "Profile Switch",
                profile,
                duration = minutes,
                created_at = End.AddHours(hour).ToString("O"),
                enteredBy = "test",
            })).EnsureSuccessStatusCode();
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        for (var (i, at) = (0, Start.AddDays(-3)); at < End.AddDays(1); at = at.AddMinutes(5), i++)
        {
            // A loop that goes quiet for hours, beside a pump's own records of longer temps, one of them never ended.
            if (at < End.AddHours(-26) || (at > End.AddHours(-14) && at < End.AddHours(-3)))
                db.Add(At(new TempBasalEntity { EndTimestamp = at.AddMinutes(30), Rate = i % 7 * 0.3, ScheduledRate = i % 3 == 0 ? null : 0.8, Origin = nameof(TempBasalOrigin.Algorithm) }, at));
            if (i % 40 == 0)
                db.Add(At(new TempBasalEntity { EndTimestamp = i % 80 == 0 ? null : at.AddHours(2), Rate = 1.5, Origin = nameof(TempBasalOrigin.Manual), Device = "pump", DataSource = "pump" }, at.AddSeconds(40)));
            if (i % 2 == 0)
                db.Add(At(new BolusEntity { Insulin = 0.1, BolusKind = nameof(BolusKind.Algorithm), Automatic = true }, at.AddSeconds(50)));
            db.Add(At(new ApsSnapshotEntity { AidAlgorithm = nameof(AidAlgorithm.OpenAps), Enacted = i % 4 == 0, SensitivityRatio = i % 5 == 0 ? 0.9 + i % 4 * 0.1 : null, EventualBg = 90 + i % 60, Iob = at < End.AddHours(-12) ? null : i % 9 * 0.2, Cob = at < End.AddHours(-12) ? null : i % 30, PredictedDefaultJson = "[100,95,90]", PredictedStartTimestamp = at }, at.AddSeconds(20)));
            db.Add(At(new PumpSnapshotEntity { BatteryPercent = 100 - i % 90, Reservoir = i % 60 == 0 ? 180 - i % 120 : null, DataSource = i % 9 == 0 ? "manual" : "loop" }, at.AddSeconds(25)));
            db.Add(At(new UploaderSnapshotEntity { Device = i % 5 == 0 ? "tablet" : null, Battery = i % 6 == 0 ? null : at > End.AddHours(-9) ? 12 : 95 - i % 71, Type = i % 2 == 0 ? "phone" : TransmitterStatus.UploaderType, AdditionalPropertiesJson = $$"""{"transmitter":{"voltagea":{{290 + i % 20}} } }""" }, at.AddSeconds(30)));
        }

        // The carbs of the first day of the window are a day old before the next ones.
        foreach (var (hour, insulin, duration) in new[] { (-60.0, 4.0, 0.0), (-33.0, 2, 0), (-32.5, 3, 200), (-21, 0.4, 0), (-15.5, 1, 0), (-8, 1, 0), (-2, 2.5, 0) })
        {
            var meal = Guid.CreateVersion7();
            var at = End.AddHours(hour);
            var carbsAt = at.AddMinutes(hour < -20 ? 7 : -7);
            _edges.AddRange([at, at.AddHours(24), carbsAt, carbsAt.AddHours(24)]);
            db.Add(At(new BolusEntity { Insulin = insulin, CorrelationId = meal, Duration = duration > 0 ? duration : null, BolusType = duration > 0 ? nameof(Nocturne.Core.Models.V4.BolusType.Dual) : null, ImmediateInsulin = duration > 0 ? 1 : null }, at));
            if (insulin > 1)
                db.Add(At(new CarbIntakeEntity { Carbs = insulin * 10, CorrelationId = meal }, carbsAt));
        }
        db.Add(At(new BolusCalculationEntity { CarbInput = 12 }, End.AddHours(-5)));
        // A calculation is served with its dose, also in a day that the dose is no longer in.
        var calculated = Guid.CreateVersion7();
        db.Add(At(new BolusEntity { Insulin = 1.2, CorrelationId = calculated }, End.AddHours(-31.2)));
        db.Add(At(new BolusCalculationEntity { CarbInput = 25, CorrelationId = calculated }, End.AddHours(-31)));
        _edges.AddRange([End.AddHours(-7.2), End.AddHours(-7)]);
        _edges.Add(End.AddHours(-5));

        foreach (var (type, hour) in new[] { (DeviceEventType.SiteChange, -80.0), (DeviceEventType.SensorStart, -70), (DeviceEventType.SiteChange, -18), (DeviceEventType.SensorStart, -5) })
        {
            _edges.Add(End.AddHours(hour));
            db.Add(At(new DeviceEventEntity { EventType = type.ToString() }, End.AddHours(hour)));
        }

        // Suspensions: long before the window, never resumed, resumed by a delivery, ended, ended where it began.
        const StateSpanCategory mode = StateSpanCategory.PumpMode;
        db.AddRange(
            Span(mode, nameof(PumpModeState.Suspended), -420, -419), Span(mode, nameof(PumpModeState.Automatic), -400, -31),
            Span(mode, nameof(PumpModeState.Suspended), -31, null), Span(mode, nameof(PumpModeState.Manual), -31, -22),
            Span(mode, nameof(PumpModeState.Suspended), -25.5, -25), Span(mode, nameof(PumpModeState.Suspended), -13.2, null),
            Span(mode, nameof(PumpModeState.Automatic), -22, -10), Span(mode, nameof(PumpModeState.Suspended), -11, -11),
            Span(mode, nameof(PumpModeState.Manual), -10, null), Span(mode, nameof(PumpModeState.Suspended), -1.5, null),
            Span(StateSpanCategory.Override, "Custom", -90, -27, """{"insulinNeedsScaleFactor":0.7}"""),
            Span(StateSpanCategory.Override, "Custom", -16, -7.5, """{"insulinNeedsScaleFactor":1.4}"""),
            Span(StateSpanCategory.Override, "Custom", -3, null),
            Span(StateSpanCategory.Exercise, "Running", -45, null), Span(StateSpanCategory.Exercise, "Running", -12, -11.25),
            Span(StateSpanCategory.TemporaryTarget, "Active", -24, -19), Span(StateSpanCategory.TemporaryTarget, "Cancelled", -21, null),
            Span(StateSpanCategory.TemporaryTarget, "Active", -6, -5));
        _edges.Add(End.AddHours(-45 + 24));

        foreach (var (start, end) in new[] { (-26.0, -18.0), (-3.5, 2.5) })
        {
            _edges.AddRange([End.AddHours(start), End.AddHours(end)]);
            db.Add(new SleepSessionEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, StartTime = End.AddHours(start), EndTime = End.AddHours(end), Type = nameof(SleepSessionType.Overnight), DetectionMethod = "Automatic", Source = nameof(SleepSource.Manual) });
        }
        foreach (var (hour, volume) in new[] { (-50.0, 200m), (-17, 0), (-13, 330), (-1, 100) })
        {
            _edges.Add(End.AddHours(hour));
            db.Add(new FluidIntakeEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = End.AddHours(hour), VolumeMl = volume });
        }

        db.Add(new TrackerDefinitionEntity { Id = Tracker, TenantId = Fixture.TenantId, Name = "Site" });
        db.Add(new TrackerDefinitionEntity { Id = ScheduledTracker, TenantId = Fixture.TenantId, Name = "Visit", Mode = TrackerMode.Event });
        foreach (var (definition, start, end) in new[] { (Tracker, -100.0, (double?)-19.0), (Tracker, -19, -8), (Tracker, -6, null), (ScheduledTracker, -14, -2) })
        {
            _edges.Add(End.AddHours(start));
            if (end is { } hour)
                _edges.Add(End.AddHours(hour));
            db.Add(new TrackerInstanceEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, DefinitionId = definition, StartedAt = End.AddHours(start), CompletedAt = end is { } h ? End.AddHours(h) : null, ScheduledAt = End.AddHours(start + 30), RecordedAt = End.AddHours(start + 1) });
        }
        await db.SaveChangesAsync();
    }

    private sealed record TimeValueRow(string Time, double Value);

    /// <summary>Every 45 minutes, and every edge of what was seeded with the instant after it.</summary>
    private List<DateTime> Steps() =>
    [
        .. Enumerable.Range(0, 40).Select(i => Start.AddMinutes(i * 45 + 3))
            .Concat(_edges.SelectMany(edge => new[] { edge, edge.AddMilliseconds(1) }))
            .Where(at => at >= Start && at < End)
            .Distinct()
            .Order(),
    ];

    private static SensorContext Reading(DateTime at) => new()
    {
        LatestValue = 75,
        TrendRate = null,
        LatestTimestamp = at,
        LastReadingAt = at,
        ActiveAlerts = new Dictionary<Guid, ActiveAlertSnapshot>(),
    };

    [Fact]
    public async Task Each_step_reads_what_a_read_of_its_own_gives_it()
    {
        await SeedAsync();
        AlertRuleSnapshot[] rules = [.. Conditions.Select(Rule)];
        var steps = Steps();

        var together = await WithTenantScopeAsync(async sp =>
        {
            using var window = HistoryReadWindow.Open(Start, End);
            return await ContextsAsync(sp, rules, steps);
        });
        var apart = await WithTenantScopeAsync(sp => ContextsAsync(sp, rules, steps));

        steps.Zip(together, apart).SelectMany(step => Differences(step.First, step.Second, step.Third))
            .DistinctBy(difference => difference.Fact).Should().BeEmpty();
        apart.Select(facts => facts.GetRawText()).Distinct().Should().HaveCountGreaterThan(80, "the facts move from step to step");
    }

    /// <summary>
    /// Pump modes that overlap, end where they begin, share a start or never end, read over windows that begin and end
    /// on and beside their bounds.
    /// </summary>
    [Fact]
    public async Task The_pump_modes_of_a_window_are_those_its_own_read_gives()
    {
        var random = new Random(6648);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            for (var i = 0; i < 60; i++)
            {
                var start = random.Next(-900, 0) / 2.0;
                double? end = random.Next(5) switch { 0 => null, 1 => start, _ => start + random.Next(1, 60) / 2.0 };
                db.Add(Span(StateSpanCategory.PumpMode, i % 2 == 0 ? nameof(PumpModeState.Suspended) : nameof(PumpModeState.Automatic), start, end));
            }
            await db.SaveChangesAsync();
        }
        var asked = Enumerable.Range(0, 150).Select(_ =>
        {
            var to = Start.AddMinutes(random.Next(0, 60) * 30).AddMilliseconds(random.Next(-1, 2));
            return (From: to.AddMinutes(-random.Next(0, 800) * 30).AddMilliseconds(random.Next(-1, 2)), To: to);
        }).Where(range => range.To >= Start).ToList();

        var held = await WithTenantScopeAsync(async sp =>
        {
            using var window = HistoryReadWindow.Open(Start, End);
            return await PumpModesAsync(sp, asked);
        });

        held.Should().Equal(await WithTenantScopeAsync(sp => PumpModesAsync(sp, asked)));
    }

    private static async Task<List<string>> PumpModesAsync(IServiceProvider sp, List<(DateTime From, DateTime To)> asked)
    {
        var spans = sp.GetRequiredService<IStateSpanRepository>();
        var answers = new List<string>();
        foreach (var (from, to) in asked)
        {
            var modes = (await spans.GetByCategories([StateSpanCategory.PumpMode], from, to))[StateSpanCategory.PumpMode];
            var newest = await spans.GetNewestPumpSuspensionAsync(from.AddDays(from < Start.AddDays(-10) ? -7 : 0));
            answers.Add($"{from:O} {to:O} {newest?.Id}: {string.Join(' ', modes.Select(m => m.Id).Order())}");
        }
        return answers;
    }

    private static IEnumerable<(string Fact, string What)> Differences(DateTime at, JsonElement together, JsonElement apart)
    {
        var (held, own) = (together.EnumerateObject().ToDictionary(p => p.Name), apart.EnumerateObject().ToDictionary(p => p.Name));
        return held.Keys.Union(own.Keys)
            .Select(name => (Name: name, Held: Text(held, name), Own: Text(own, name)))
            .Where(fact => fact.Held != fact.Own)
            .Select(fact => (fact.Name, $"{at:O}: {fact.Held} in place of {fact.Own}"));

        static string? Text(Dictionary<string, JsonProperty> facts, string name) =>
            facts.TryGetValue(name, out var fact) ? fact.Value.GetRawText() : null;
    }

    private static async Task<List<JsonElement>> ContextsAsync(IServiceProvider sp, AlertRuleSnapshot[] rules, List<DateTime> steps)
    {
        var enricher = sp.GetRequiredService<ISensorContextEnricher>();
        var contexts = new List<JsonElement>();
        foreach (var at in steps)
            contexts.Add(RustEnvelopeMapper.BuildContext(await enricher.EnrichAsOfAsync(Reading(at), rules, at, [], default)));
        return contexts;
    }

    [Fact]
    public async Task The_reads_do_not_grow_with_the_steps()
    {
        await SeedAsync();
        foreach (var condition in Conditions)
        {
            var reads = await ReadsAsync(condition, stepMinutes: 5);
            reads.Should().HaveCountLessThan(45, "{0} replays 360 steps", condition.Type);
        }
    }

    [Theory]
    [InlineData(60)]
    [InlineData(5)]
    public async Task The_temp_basals_and_the_suspensions_are_read_a_fixed_number_of_times(int stepMinutes)
    {
        await SeedAsync();

        var reads = await ReadsAsync(Conditions[0], stepMinutes);

        reads.Count(sql => sql.Contains("FROM temp_basals")).Should().Be(3, "they are read for the steps, for the time before a stale record, and for the time a suspension can still end in");
        reads.Count(sql => sql.Contains("PARTITION BY")).Should().Be(1, "the pump modes in effect before the steps are read with the suspensions");
    }

    private Task<List<string>> ReadsAsync((AlertConditionType, string) condition, int stepMinutes) =>
        WithTenantScopeAsync(async sp =>
        {
            using var log = new CommandLog();
            using var window = HistoryReadWindow.Open(Start, End);
            var steps = Enumerable.Range(0, (int)(End - Start).TotalMinutes / stepMinutes).Select(i => Start.AddMinutes(i * stepMinutes)).ToList();
            await ContextsAsync(sp, [Rule(condition)], steps);
            return log.Commands.ToList();
        });

    /// <summary>The commands run in the async flow it was created in.</summary>
    private sealed class CommandLog : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly AsyncLocal<CommandLog?> Current = new();

        private readonly ConcurrentQueue<IDisposable> _subscriptions = new();

        public ConcurrentQueue<string> Commands { get; } = new();

        public CommandLog()
        {
            Current.Value = this;
            _subscriptions.Enqueue(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == DbLoggerCategoryName)
                _subscriptions.Enqueue(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name));
        }

        private const string DbLoggerCategoryName = "Microsoft.EntityFrameworkCore";

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (Current.Value == this && value.Value is CommandEventData data)
                Commands.Enqueue(data.Command.CommandText);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            Current.Value = null;
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
        }
    }
}
