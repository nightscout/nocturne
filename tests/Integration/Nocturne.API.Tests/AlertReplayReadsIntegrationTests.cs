using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Oref;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;
using OrefModels = Nocturne.Core.Oref.Models;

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
            reads.Should().HaveCountLessThan(50, "{0} replays 360 steps", condition.Type);
        }
    }

    /// <summary>A pump whose battery and reservoir CareLink leaves out for the whole window, but for one status and a typed reservoir.</summary>
    [Fact]
    public async Task The_last_levels_of_a_CareLink_pump_are_read_a_fixed_number_of_times_and_are_those_of_each_step()
    {
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            for (var (at, i) = (Start.AddDays(-15), 0); at < End; at = at.AddMinutes(at < Start ? 60 : 5), i++)
            {
                var hasLevel = i < 40 || i == 500;
                db.Add(At(new PumpSnapshotEntity { Device = "CareLink BLE", DataSource = "carelink-connector", BatteryPercent = hasLevel ? 15 + i % 3 : null, Reservoir = hasLevel ? 18 : null }, at));
            }
            db.Add(At(new PumpSnapshotEntity { Device = "typed", DataSource = "manual", Reservoir = 150 }, End.AddHours(-3)));
            await db.SaveChangesAsync();
        }
        (AlertConditionType, string)[] conditions =
            [(AlertConditionType.PumpBattery, """ "operator":"<=","value":20 """), (AlertConditionType.Reservoir, """ "operator":"<=","value":20 """)];

        foreach (var condition in conditions)
            (await ReadsAsync(condition, stepMinutes: 5)).Should().HaveCountLessThan(50, "{0} replays 360 steps", condition.Item1);

        AlertRuleSnapshot[] rules = [.. conditions.Select(Rule)];
        var steps = Steps();
        var together = await WithTenantScopeAsync(async sp =>
        {
            using var window = HistoryReadWindow.Open(Start, End);
            return await ContextsAsync(sp, rules, steps);
        });
        var apart = await WithTenantScopeAsync(sp => ContextsAsync(sp, rules, steps));
        steps.Zip(together, apart).SelectMany(step => Differences(step.First, step.Second, step.Third)).Should().BeEmpty();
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

    private static readonly Guid Cgm = Guid.CreateVersion7();

    /// <summary>
    /// What a computed forecast reads beside <see cref="SeedAsync"/>: readings of two sensors with a silence, a sensor's
    /// error codes and duplicate groups, one record of which is outside many of the spans the other is in; and
    /// treatments with a note, a length or no dose.
    /// </summary>
    private async Task SeedForecastAsync(bool named)
    {
        await SeedAsync();
        foreach (var (hour, body) in new (double, Dictionary<string, object>)[]
        {
            (-19.4, new() { ["eventType"] = "Meal Bolus", ["insulin"] = 3.5, ["carbs"] = 45, ["notes"] = "lunch" }),
            (-13.3, new() { ["eventType"] = "Carb Correction", ["carbs"] = 12, ["duration"] = 90 }),
            (-12.1, new() { ["eventType"] = "Combo Bolus", ["insulin"] = 4, ["carbs"] = 30, ["duration"] = 120, ["splitNow"] = 25, ["splitExt"] = 75 }),
            (-9.7, new() { ["eventType"] = "Note", ["notes"] = "walk", ["duration"] = 30 }),
            (-6.2, new() { ["eventType"] = "Bolus Wizard", ["insulin"] = 1.4, ["carbs"] = 18 }),
        })
        {
            var at = End.AddHours(hour);
            (body["created_at"], body["enteredBy"]) = (at.ToString("O"), "test");
            (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", body)).EnsureSuccessStatusCode();
            _edges.AddRange([at, at.AddHours(6), at.AddHours(24)]);
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.Add(new PatientDeviceEntity
        {
            Id = Cgm,
            TenantId = Fixture.TenantId,
            DeviceCategory = nameof(DeviceCategory.CGM),
            Manufacturer = "Dexcom",
            Model = "G7",
            IsCurrent = true,
            IsPrimary = named,
        });
        // The leading records of the groups arrive after the others, so each group is served under the id of the other.
        var later = new List<SensorGlucoseEntity>();
        var hiddenReadings = new List<Guid>();
        for (var (i, at) = (0, Start.AddHours(-10)); at < End.AddHours(1); at = at.AddMinutes(5), i++)
        {
            if (at > End.AddHours(-17) && at < End.AddHours(-16))
                continue;
            var reading = Glucose(at.AddSeconds(i % 50), i % 37 == 0 ? 10 : 90 + i * 7 % 160, "cgm");
            if (i % 11 != 0)
            {
                db.Add(reading);
            }
            else
            {
                // Both are shown, as when no pass has flagged the copy yet; every other group is led by its older record.
                var copy = Glucose(reading.Timestamp.AddMinutes(2), reading.Mgdl + 3, "relay");
                db.Add(i % 2 == 0 ? copy : reading);
                later.Add(i % 2 == 0 ? reading : copy);
                var (leads, other) = i % 2 == 0 ? (reading, copy) : (copy, reading);
                Link(db, RecordType.SensorGlucose, (leads.Id, leads.Timestamp), (other.Id, other.Timestamp));
                if (i % 3 == 0)
                    _edges.AddRange([reading.Timestamp, copy.Timestamp, reading.Timestamp.AddMinutes(30)]);
            }
            if (i % 4 == 0)
                db.Add(Glucose(at.AddSeconds(90), 300, "other", secondary: true));
            if (i % 9 == 4)
            {
                // Three of one time: a hidden copy, and one with no more than an id to tell it apart.
                db.Add(Glucose(reading.Timestamp, 101, "cgm"));
                var hidden = Glucose(reading.Timestamp, 102, "cgm");
                db.Add(hidden);
                hiddenReadings.Add(hidden.Id);
            }
        }

        // Groups of doses whose leading record is hidden by mistake, before and after the one that is shown for it.
        var hiddenDoses = new List<object>();
        foreach (var (hour, minutes) in new[] { (-23.0, 3.0), (-11.0, -3.0), (-4.5, 3.0) })
        {
            var (shownAt, leadAt) = (End.AddHours(hour), End.AddHours(hour).AddMinutes(minutes));
            var (bolus, leadBolus) = (At(new BolusEntity { Insulin = 1.9 }, shownAt), At(new BolusEntity { Insulin = 2 }, leadAt));
            var (carbs, leadCarbs) = (At(new CarbIntakeEntity { Carbs = 24 }, shownAt), At(new CarbIntakeEntity { Carbs = 25 }, leadAt));
            db.AddRange(bolus, carbs);
            hiddenDoses.AddRange([leadBolus, leadCarbs]);
            Link(db, RecordType.Bolus, (leadBolus.Id, leadAt), (bolus.Id, shownAt));
            Link(db, RecordType.CarbIntake, (leadCarbs.Id, leadAt), (carbs.Id, shownAt));
            _edges.AddRange([shownAt, leadAt, shownAt.AddMinutes(minutes / 2), shownAt.AddHours(24), leadAt.AddHours(24), shownAt.AddMinutes(minutes / 2).AddHours(24)]);
        }
        await db.SaveChangesAsync();
        db.AddRange(later);
        db.AddRange(hiddenDoses);
        await db.SaveChangesAsync();
        // A save does not write the flag.
        var hiddenIds = hiddenDoses.Select(dose => ((IIdentified)dose).Id).ToList();
        await db.SensorGlucose.Where(r => hiddenReadings.Contains(r.Id)).ExecuteUpdateAsync(set => set.SetProperty(r => r.IsDuplicate, true));
        await db.Boluses.Where(b => hiddenIds.Contains(b.Id)).ExecuteUpdateAsync(set => set.SetProperty(b => b.IsDuplicate, true));
        await db.CarbIntakes.Where(c => hiddenIds.Contains(c.Id)).ExecuteUpdateAsync(set => set.SetProperty(c => c.IsDuplicate, true));
    }

    private void Link(Nocturne.Infrastructure.Data.NocturneDbContext db, RecordType type, (Guid Id, DateTime At) leads, (Guid Id, DateTime At) other)
    {
        var group = Guid.CreateVersion7();
        foreach (var (id, at) in new[] { leads, other })
            db.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                CanonicalId = group,
                RecordType = RecordTypeKeys.Key(type),
                RecordId = id,
                SourceTimestamp = at.ToMills(),
                DataSource = "loop",
                IsPrimary = id == leads.Id,
            });
    }

    private SensorGlucoseEntity Glucose(DateTime at, double mgdl, string source, bool secondary = false) => At(
        new SensorGlucoseEntity
        {
            Mgdl = mgdl,
            Direction = nameof(GlucoseDirection.Flat),
            Device = source,
            DataSource = source,
            PatientDeviceId = secondary ? null : Cgm,
            IsSecondaryStream = secondary,
        }, at);

    /// <summary>
    /// Asks for the forecast of each step, and keeps all that oref is given in place of what the library, which is not in
    /// this repository, makes of it.
    /// </summary>
    private sealed class GivenToOref(
        IEntryService entries, ICanonicalGlucoseService canonical, IPrimaryCgm primaryCgm, ITreatmentService treatments,
        IIobCobReader iobCob, IIobCalculator iobCalculator, IBasalRateResolver basalRate, ISensitivityResolver sensitivity,
        ICarbRatioResolver carbRatio, ITargetRangeResolver targetRange, ITherapySettingsResolver therapySettings,
        IPatientInsulinRepository insulins, TimeProvider time, Microsoft.Extensions.Logging.ILogger<PredictionService> logger)
        : PredictionService(entries, canonical, primaryCgm, treatments, iobCob, iobCalculator, basalRate, sensitivity,
            carbRatio, targetRange, therapySettings, insulins, time, logger)
    {
        private readonly List<string> _given = [];

        public async Task<string> AtAsync(DateTime at, bool ofCgm)
        {
            _given.Clear();
            try
            {
                var latest = ofCgm ? new SensorGlucose { Timestamp = at, Mgdl = 100, PatientDeviceId = Cgm } : null;
                _given.Add(JsonSerializer.Serialize(await GetPredictionsAsync(asOf: new DateTimeOffset(at), latest: latest)));
            }
            catch (NoForecastToGiveException none)
            {
                _given.Add(none.Message);
            }
            return string.Join('\n', _given);
        }

        internal override string OrefVersion() => "test";

        internal override OrefModels.IobData CalculateIob(
            OrefModels.OrefProfile profile, List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
        {
            _given.Add(JsonSerializer.Serialize(new { profile, treatments }));
            return new OrefModels.IobData { Iob = treatments.Sum(t => t.Insulin ?? 0) };
        }

        internal override OrefModels.CobResult CalculateCob(
            OrefModels.OrefProfile profile, List<OrefModels.GlucoseReading> glucose,
            List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
        {
            _given.Add(JsonSerializer.Serialize(new { glucose, treatments }));
            return new OrefModels.CobResult { Cob = treatments.Sum(t => t.Carbs ?? 0) };
        }

        internal override GlucosePredictions? GetPredictions(
            OrefModels.OrefProfile profile, OrefModels.GlucoseStatus glucoseStatus, OrefModels.IobData iobData,
            OrefModels.CurrentTemp currentTemp, DateTimeOffset now, double cob)
        {
            _given.Add(JsonSerializer.Serialize(new { glucoseStatus, currentTemp, cob }));
            return null;
        }
    }

    /// <summary>Pages that begin and end on and beside the readings, in any order.</summary>
    [Fact]
    public async Task The_readings_of_a_page_are_those_its_own_read_gives()
    {
        await SeedForecastAsync(named: true);
        var random = new Random(7635);
        var asked = Enumerable.Range(0, 250).Select(_ =>
        {
            var to = _edges[random.Next(_edges.Count)].AddMilliseconds(random.Next(-1, 2));
            return (From: to.AddMinutes(-random.Next(0, 90) * 5), To: to, Limit: random.Next(3) == 0 ? 1000 : random.Next(1, 12));
        }).Where(page => page.To >= Start && page.To < End).ToList();

        var held = await WithTenantScopeAsync(async sp =>
        {
            using var window = HistoryReadWindow.Open(Start, End);
            return await PagesAsync(sp);
        });

        held.Should().Equal(await WithTenantScopeAsync(PagesAsync));

        async Task<List<string>> PagesAsync(IServiceProvider sp)
        {
            var readings = sp.GetRequiredService<ISensorGlucoseRepository>();
            var pages = new List<string>();
            foreach (var (from, to, limit) in asked)
            {
                pages.Add(JsonSerializer.Serialize(new
                {
                    Entries = await readings.GetForEntriesAsync(from, to, null, null, limit, streams: GlucoseStreams.CanonicalExcludingEphemeral),
                    All = await readings.GetForEntriesAsync(from, to, null, null, limit, offset: 1, descending: false),
                    OfSource = await readings.GetForEntriesAsync(from, to, null, "relay", limit),
                    OfDevice = await readings.GetUsableOfDeviceAsync(Cgm, from, to, null),
                    Latest = await readings.GetLatestUsableOfDeviceAsync(Cgm, from, to, "cgm"),
                }));
            }
            return pages;
        }
    }

    private static async Task<List<string>> ForecastsAsync(IServiceProvider sp, List<DateTime> steps)
    {
        var oref = ActivatorUtilities.CreateInstance<GivenToOref>(sp);
        var given = new List<string>();
        foreach (var at in steps)
            given.Add(await oref.AtAsync(at, ofCgm: given.Count % 3 != 0));
        return given;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_step_gives_oref_what_a_read_of_its_own_gives_it(bool named)
    {
        await SeedForecastAsync(named);
        var steps = Steps();

        var together = await WithTenantScopeAsync(async sp =>
        {
            using var window = HistoryReadWindow.Open(Start, End);
            return await ForecastsAsync(sp, steps);
        });
        var apart = await WithTenantScopeAsync(sp => ForecastsAsync(sp, steps));

        together.Should().Equal(apart);
        apart.SelectMany(given => given.Split('\n')).Where(line => line.Contains("glucoseStatus")).Distinct().Should().HaveCountGreaterThan(80, "most steps have a forecast");
        apart.Count(given => given.Contains("\"glucose\"")).Should().BeGreaterThan(20, "carbs are still absorbed at many steps");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_reads_of_a_computed_forecast_do_not_grow_with_the_steps(bool named)
    {
        await SeedForecastAsync(named);

        var reads = await ReadsAsync(ForecastsAsync, stepMinutes: 5);

        reads.Should().HaveCountLessThan(90, "360 steps are read");
        reads.Count(sql => sql.Contains("FROM sensor_glucose")).Should().BeLessThan(12, "the held readings grow only back to the oldest carbs");
    }

    /// <summary>The forecast reads the doses alone, so no other treatment of the span may hold insulin, carbs or a rate.</summary>
    [Fact]
    public async Task The_doses_of_a_span_hold_all_that_oref_reads_of_its_treatments()
    {
        await SeedForecastAsync(named: false);

        await WithTenantScopeAsync(async sp =>
        {
            var treatments = sp.GetRequiredService<ITreatmentService>();
            var steps = Steps();
            var all = new List<string>();
            foreach (var at in steps)
            {
                var read = await treatments.GetTreatmentsByRangeAsync(at.AddHours(-24).ToMills(), at.ToMills());
                all.Add(Read(read.Where(t => t.EventType != TreatmentTypes.TempBasal
                    && (t.Insulin ?? t.Carbs ?? t.DeliveredRate ?? t.Rate) is not null)));
            }

            (await DosesAsync()).Should().Equal(all);
            using var window = HistoryReadWindow.Open(Start, End);
            (await DosesAsync()).Should().Equal(all, "a window holds them");
            return true;

            async Task<List<string>> DosesAsync()
            {
                var doses = new List<string>();
                foreach (var at in steps)
                    doses.Add(Read(await treatments.GetDosesByRangeAsync(at.AddHours(-24).ToMills(), at.ToMills())));
                return doses;
            }
        });

        static string Read(IEnumerable<Treatment> treatments) => string.Join('\n', treatments.OrderByDescending(t => t.Mills).Select(t =>
            $"{t.Mills:D} {t.EventType} {t.RecordId} {t.Insulin} {t.Carbs} {t.DeliveredRate ?? t.Rate} {t.Duration}"));
    }

    private Task<List<string>> ReadsAsync((AlertConditionType, string) condition, int stepMinutes) =>
        ReadsAsync((sp, steps) => ContextsAsync(sp, [Rule(condition)], steps), stepMinutes);

    private Task<List<string>> ReadsAsync(Func<IServiceProvider, List<DateTime>, Task> read, int stepMinutes) =>
        WithTenantScopeAsync(async sp =>
        {
            using var log = new CommandLog();
            using var window = HistoryReadWindow.Open(Start, End);
            var steps = Enumerable.Range(0, (int)(End - Start).TotalMinutes / stepMinutes).Select(i => Start.AddMinutes(i * stepMinutes)).ToList();
            await read(sp, steps);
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
