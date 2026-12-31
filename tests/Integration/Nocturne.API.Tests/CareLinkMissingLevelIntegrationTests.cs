using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A 0 that CareLink sends in the middle of levels, from the payload to the stored status, the alerts replayed over it and
/// what the dashboard and the Nightscout API answer.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class CareLinkMissingLevelIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime Start = DateTime.UtcNow.Date.AddHours(-12);

    private static CareLinkData Payload(int minute, double? units, int? percent) => new()
    {
        MedicalDeviceFamily = "BLE",
        MedicalDeviceSerialNumber = "NG1234567H",
        MedicalDeviceTime = Start.AddMinutes(minute).ToString("yyyy-MM-dd'T'HH:mm:ss"),
        CurrentServerTime = Start.AddMinutes(minute).ToMills(),
        LastMedicalDeviceDataUpdateServerTime = Start.AddMinutes(minute).ToMills(),
        ReservoirRemainingUnits = units,
        MedicalDeviceBatteryLevelPercent = percent,
    };

    private Task PublishAsync(params (int Minute, double? Units, int? Percent)[] uploads) =>
        WithTenantScopeAsync(async sp =>
        {
            var device = sp.GetRequiredService<IConnectorPublisher>().Device;
            foreach (var (minute, units, percent) in uploads)
            {
                (await device.PublishDeviceStatusAsync(
                    [CareLinkDeviceStatusMapper.Map(Payload(minute, units, percent), pumpOffsetMs: 0)!],
                    DataSources.CareLinkConnector, WriteOrigin.Live)).Should().BeTrue();
            }

            return true;
        });

    /// <summary>The minutes the rule of a preset opened and closed at over the hours after <see cref="Start"/>.</summary>
    private Task<List<(AlertReplayEventKind Kind, int Minute)>> ReplayAsync(string preset, string onUnknown = "hold", int minutes = 180)
    {
        var rule = AlertPresets.All.Single(p => p.Id == preset);
        return WithTenantScopeAsync(async sp =>
        {
            var replay = await sp.GetRequiredService<IAlertReplayService>().ReplayDryRunAsync(
                null, null, Start, Start.AddMinutes(minutes),
                new ReplayRuleOverride(
                    null, preset, rule.ConditionType!.Value, rule.ConditionParams!, rule.Severity, AllowThroughDnd: false,
                    AutoResolveEnabled: false, AutoResolveParams: null, OnUnknown: onUnknown),
                [], CancellationToken.None);
            return replay.Events.Select(e => (e.Kind, (int)(e.At - Start).TotalMinutes)).ToList();
        });
    }

    private async Task<List<(double? Units, int? Percent)>> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.PumpSnapshots.AsNoTracking().OrderBy(s => s.Timestamp).ToListAsync())
            .ConvertAll(s => (s.Reservoir, s.BatteryPercent));
    }

    /// <summary>The captured reservoir change, whose rewind reads 0 U, and a battery that reads 0 % between two full levels.</summary>
    [Fact]
    public async Task A_zero_between_good_levels_is_not_stored_and_opens_no_alert()
    {
        await PublishAsync((0, 51.8, 100), (30, 0, 0), (60, 280.1, 100));

        (await StoredAsync()).Should().Equal((51.8, 100), (null, null), (280.1, 100));
        (await ReplayAsync("pump_battery_low")).Should().BeEmpty();
        (await ReplayAsync("reservoir_low")).Should().BeEmpty();
    }

    /// <summary>Whatever the rule does without a fact, since the last level still stands.</summary>
    [Theory]
    [InlineData("hold")]
    [InlineData("not_met")]
    [InlineData("met")]
    public async Task A_zero_after_a_low_level_leaves_the_alert_open_until_a_good_one(string onUnknown)
    {
        await PublishAsync((0, 60, 60), (30, 15, 15), (60, 0, 0), (90, 0, 0), (120, 200, 100));

        (await StoredAsync()).Should().Equal((60, 60), (15, 15), (null, null), (null, null), (200, 100));
        foreach (var preset in new[] { "pump_battery_low", "reservoir_low" })
        {
            var events = await ReplayAsync(preset, onUnknown);
            // With "met" the reservoir opens again later: no basal is known here, so its level is soon unknown.
            events.Take(2).Select(e => e.Kind).Should().Equal([AlertReplayEventKind.Fired, AlertReplayEventKind.Closed], preset);
            events[0].Minute.Should().BeInRange(30, 59, preset);
            events[1].Minute.Should().BeGreaterThanOrEqualTo(120, preset);
        }
    }

    [Fact]
    public async Task The_answers_have_the_last_levels_with_their_own_times()
    {
        await PublishAsync((0, 60, 60), (30, 15, null), (35, 0, 45), (40, 0, 0));

        var state = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/current-therapy-state");
        state.GetProperty("reservoir").GetDouble().Should().Be(15);
        state.GetProperty("reservoirMills").GetInt64().Should().Be(Start.AddMinutes(30).ToMills());
        state.GetProperty("pumpBatteryPercent").GetInt32().Should().Be(45);
        state.GetProperty("pumpBatteryPercentMills").GetInt64().Should().Be(Start.AddMinutes(35).ToMills());
        state.GetProperty("pumpValuesMills").GetInt64().Should().Be(Start.AddMinutes(30).ToMills());
        state.GetProperty("pumpLastReportedMills").GetInt64().Should().Be(Start.AddMinutes(40).ToMills());

        var v1 = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/devicestatus.json?count=1");
        AssertNoLevel(v1[0].GetProperty("pump"));
        var v3 = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v3/devicestatus?limit=1&sort$desc=date");
        AssertNoLevel(v3.GetProperty("result")[0].GetProperty("pump"));
    }

    private static void AssertNoLevel(JsonElement pump)
    {
        Output(pump, "reservoir").Should().BeNull();
        if (pump.TryGetProperty("battery", out var battery) && battery.ValueKind == JsonValueKind.Object)
            Output(battery, "percent").Should().BeNull();

        static object? Output(JsonElement of, string name) =>
            of.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetRawText() : null;
    }
}
