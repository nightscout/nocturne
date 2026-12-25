using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class AlertReplayReadsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime Now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);

    private static readonly Guid Tracker = Guid.CreateVersion7();

    private static (AlertConditionType Type, string Params)[] Conditions =>
    [
        (AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}"""),
        (AlertConditionType.TempBasal, """{"schema_version":2,"metric":"rate","operator":"<=","value":0}"""),
        (AlertConditionType.Iob, """{"schema_version":2,"operator":">","value":5}"""),
        (AlertConditionType.Cob, """{"schema_version":2,"operator":">","value":50}"""),
        (AlertConditionType.Reservoir, """{"schema_version":2,"operator":"<=","value":20}"""),
        (AlertConditionType.SiteAge, """{"schema_version":2,"operator":">=","minutes":4320}"""),
        (AlertConditionType.SensorAge, """{"schema_version":2,"operator":">=","minutes":14400}"""),
        (AlertConditionType.LoopStale, """{"schema_version":2,"operator":">","minutes":30}"""),
        (AlertConditionType.LoopEnactionStale, """{"schema_version":2,"operator":">","minutes":30}"""),
        (AlertConditionType.PumpSuspended, """{"schema_version":2,"is_active":true}"""),
        (AlertConditionType.UploaderBattery, """{"schema_version":2,"operator":"<=","value":20}"""),
        (AlertConditionType.TransmitterBattery, """{"schema_version":2,"metric":"voltage_a","operator":"<","value":300}"""),
        (AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":true}"""),
        (AlertConditionType.SensitivityRatio, """{"schema_version":2,"operator":">","value":1.2}"""),
        (AlertConditionType.EventualGlucose, """{"schema_version":2,"operator":"<","value":80}"""),
        (AlertConditionType.GlucoseBucket, """{"schema_version":2,"buckets":["low"]}"""),
        (AlertConditionType.TimeSinceLastCarb, """{"schema_version":2,"operator":">","minutes":240}"""),
        (AlertConditionType.TimeSinceLastFluid, """{"schema_version":2,"operator":">","minutes":240}"""),
        (AlertConditionType.SleepSessionActive, """{"schema_version":2,"is_active":true}"""),
        (AlertConditionType.PumpState, """{"schema_version":2,"mode":"Manual","is_active":true}"""),
        (AlertConditionType.StateSpanActive, """{"schema_version":2,"category":"Exercise","is_active":true}"""),
        (AlertConditionType.StateSpanActive, """{"schema_version":2,"category":"Profile","is_active":true}"""),
        (AlertConditionType.TrackerAge, $$"""{"schema_version":2,"tracker_definition_id":"{{Tracker}}","operator":">=","minutes":600}"""),
        (AlertConditionType.TimeOfDay, """{"schema_version":2,"from":"22:00","to":"06:00"}"""),
        (AlertConditionType.Predicted, """{"schema_version":2,"operator":"<","value":70,"within_minutes":30}"""),
    ];

    private static ReplayRuleOverride Draft(AlertConditionType type, string body) =>
        new(null, "draft", type, body, AlertRuleSeverity.Warning, false, false, null);

    private async Task SeedAsync(int days, int readingMinutes)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        var from = Now.AddDays(-days);
        for (var at = from; at < Now; at = at.AddMinutes(readingMinutes))
            db.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at, SysCreatedAt = at, Mgdl = 110 + 50 * Math.Sin(at.Ticks / 1e11), Device = "cgm", DataSource = "cgm" });
        var i = 0;
        for (var at = from; at < Now; at = at.AddMinutes(5), i++)
        {
            db.Add(new TempBasalEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at, EndTimestamp = at.AddMinutes(5), Rate = i % 5 * 0.4, ScheduledRate = 0.8, Origin = nameof(TempBasalOrigin.Algorithm), Device = "loop", DataSource = "loop" });
            db.Add(new ApsSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at, AidAlgorithm = "OpenAps", Enacted = i % 3 == 0, SensitivityRatio = i % 2 == 0 ? 1.1 : null, EventualBg = 100 + i % 50, Device = "loop", DataSource = "loop" });
            db.Add(new PumpSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at, BatteryPercent = 50, Reservoir = i % 12 == 0 ? 150 - i % 100 : null, Device = "loop", DataSource = "loop" });
            db.Add(new UploaderSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at, Battery = 50 + i % 40, Device = "phone", DataSource = "loop" });
            if (i % 6 == 0)
                db.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at.AddMinutes(1), Insulin = 0.3, BolusKind = nameof(BolusKind.Algorithm), Automatic = true, Device = "loop", DataSource = "loop" });
            if (i % 72 == 0)
                db.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, Timestamp = at.AddMinutes(2), Carbs = 40, Device = "loop", DataSource = "loop" });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Measure()
    {
        await SeedAsync(20, 1);
        foreach (var (type, body) in Conditions)
        {
            var heavy = type is AlertConditionType.Threshold or AlertConditionType.TempBasal or AlertConditionType.Iob;
            foreach (var hours in heavy ? new[] { 1, 6, 48 } : [1, 6])
            {
                using var log = new CommandLog();
                var watch = Stopwatch.StartNew();
                var result = await WithTenantScopeAsync(sp => sp.GetRequiredService<IAlertReplayService>().ReplayDryRunAsync(
                    null, null, Now.AddHours(-hours), Now, Draft(type, body), default));
                Console.WriteLine($"MEASURE {type} {hours}h {watch.ElapsedMilliseconds} ms {log.Commands.Count} commands {result.Events.Count} events");
            }
            if (heavy)
            {
                var watch = Stopwatch.StartNew();
                var found = await WithTenantScopeAsync(sp => sp.GetRequiredService<IAlertReplayService>().FindFiringsAsync(Draft(type, body), false, default));
                Console.WriteLine($"MEASURE {type} search {watch.ElapsedMilliseconds} ms {(found.SearchedTo - found.SearchedFrom).TotalDays} days {found.Total} firings");
            }
        }
    }

    private sealed class CommandLog : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly AsyncLocal<CommandLog?> Current = new();
        private readonly List<IDisposable> _subscriptions = [];
        public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();

        public CommandLog()
        {
            Current.Value = this;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
                _subscriptions.Add(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name));
        }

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
            _subscriptions.ForEach(s => s.Dispose());
        }
    }
}
