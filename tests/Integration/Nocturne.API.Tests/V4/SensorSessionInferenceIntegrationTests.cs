using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// Registering a CGM gives it a sensor session history: the readings it already explains are
/// attributed to it, and the warm-up gap in them becomes an inferred sensor start.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class SensorSessionInferenceIntegrationTests : ApiIntegrationTestBase
{
    public SensorSessionInferenceIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task RegisteringACgm_InfersTheSensorChangeInItsExistingReadings()
    {
        using var client = CreateAuthenticatedClient();
        var serial = Guid.NewGuid().ToString("N")[..12];
        var now = DateTime.UtcNow;
        var oldSensorEnds = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddDays(-4);
        var newSensorBegins = oldSensorEnds.AddMinutes(40);

        var readings = new List<object>();
        for (var t = oldSensorEnds.AddDays(-1); t <= oldSensorEnds; t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        for (var t = newSensorBegins; t <= newSensorBegins.AddDays(1); t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        (await client.PostAsJsonAsync("/api/v4/glucose/sensor/bulk", readings))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var registered = await client.PostAsJsonAsync("/api/v4/patient-record/devices", new
        {
            deviceCategory = "CGM",
            manufacturer = "Dexcom",
            model = "G7",
            catalogId = "dexcom-g7",
            serialNumber = serial,
            isCurrent = true,
        });
        registered.StatusCode.Should().Be(HttpStatusCode.Created);
        await using var cleanup = new DeviceCleanup(client, await IdOfAsync(registered));

        var query = $"/api/v4/observations/device-events?from={oldSensorEnds.AddHours(-1):O}&to={newSensorBegins.AddHours(1):O}" +
            $"&source={DataSources.SensorSessionInference}";
        using var body = JsonDocument.Parse(await client.GetStringAsync(query));
        var events = body.RootElement.GetProperty("data").EnumerateArray().ToList();

        events.Should().ContainSingle();
        events[0].GetProperty("timestamp").GetDateTime().ToUniversalTime().Should().Be(newSensorBegins.AddMinutes(-30));
    }

    /// <summary>
    /// An edit's withdrawal is the system's, not the editing user's: a user deletion would dismiss
    /// the gap for good, and the start could never be inferred again once the gap reopened.
    /// </summary>
    [Fact]
    public async Task AStartAnEditWithdrew_IsInferredAgainWhenItsGapReopens()
    {
        using var client = CreateAuthenticatedClient();
        var serial = Guid.NewGuid().ToString("N")[..12];
        var now = DateTime.UtcNow;
        var oldSensorEnds = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddDays(-8);
        var newSensorBegins = oldSensorEnds.AddMinutes(40);

        var readings = new List<object>();
        for (var t = oldSensorEnds.AddDays(-1); t <= oldSensorEnds; t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        for (var t = newSensorBegins; t <= newSensorBegins.AddDays(1); t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        (await client.PostAsJsonAsync("/api/v4/glucose/sensor/bulk", readings)).EnsureSuccessStatusCode();

        var device = new
        {
            deviceCategory = "CGM",
            manufacturer = "Dexcom",
            model = "G7",
            catalogId = "dexcom-g7",
            serialNumber = serial,
            isCurrent = true,
        };
        var registered = await client.PostAsJsonAsync("/api/v4/patient-record/devices", device);
        registered.EnsureSuccessStatusCode();
        var deviceId = await IdOfAsync(registered);
        await using var cleanup = new DeviceCleanup(client, deviceId);
        (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().ContainSingle();

        var fill = new List<object>();
        for (var t = oldSensorEnds.AddMinutes(5); t < newSensorBegins; t = t.AddMinutes(5))
            fill.Add(Reading(t, serial));
        var filled = await client.PostAsJsonAsync("/api/v4/glucose/sensor/bulk", fill);
        filled.EnsureSuccessStatusCode();
        var fillIds = JsonDocument.Parse(await filled.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();

        await EditStartDateAsync(client, deviceId, device, oldSensorEnds.AddDays(-3));
        (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().BeEmpty("the filled gap is no sensor change");

        foreach (var id in fillIds)
            (await client.DeleteAsync($"/api/v4/glucose/sensor/{id}")).EnsureSuccessStatusCode();
        await EditStartDateAsync(client, deviceId, device, oldSensorEnds.AddDays(-2));

        (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().ContainSingle();
    }

    /// <summary>
    /// Turning sensor change detection off hides the starts inference wrote, and turning it on shows
    /// the same rows again: nothing is deleted.
    /// </summary>
    [Fact]
    public async Task TurningDetectionOff_HidesTheInferredStartsAndTurningItOnShowsThemAgain()
    {
        using var client = CreateAuthenticatedClient();
        var (oldSensorEnds, newSensorBegins, cleanup) = await RegisterACgmWithAChangeAsync(client, daysAgo: 6);
        await using var _ = cleanup;
        try
        {
            var shown = await InferredStartsAsync(client, oldSensorEnds, newSensorBegins);
            shown.Should().ContainSingle();

            await SetDetectionAsync(client, enabled: false);
            (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().BeEmpty();

            await SetDetectionAsync(client, enabled: true);
            var again = await InferredStartsAsync(client, oldSensorEnds, newSensorBegins);
            again.Should().ContainSingle().Which.GetProperty("id").GetGuid()
                .Should().Be(shown[0].GetProperty("id").GetGuid());
            (await WithTenantScopeAsync(services =>
                services.GetRequiredService<IUISettingsService>().GetPendingSensorDetectionStepAsync()))
                .Should().BeNull("the step the write ran settled the step it owed");
        }
        finally
        {
            await SetDetectionAsync(client, enabled: true);
        }
    }

    /// <summary>
    /// A member clamped to the last 24 hours who turns detection off still hides a start older than
    /// that, and turning it on shows it again.
    /// </summary>
    [Fact]
    public async Task AClampedMembersSettingsWrite_HidesAndShowsAStartOlderThanTheirClamp()
    {
        using var client = CreateAuthenticatedClient();
        var (oldSensorEnds, newSensorBegins, cleanup) = await RegisterACgmWithAChangeAsync(client, daysAgo: 3);
        await using var _ = cleanup;
        try
        {
            (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().ContainSingle();

            await SetDetectionAsClampedMemberAsync(enabled: false);
            (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().BeEmpty();

            await SetDetectionAsClampedMemberAsync(enabled: true);
            (await InferredStartsAsync(client, oldSensorEnds, newSensorBegins)).Should().ContainSingle();
        }
        finally
        {
            await SetDetectionAsync(client, enabled: true);
        }
    }

    [Fact]
    public async Task APublicShare_SeesNoInferredStartAfterDetectionIsTurnedOff_AndSeesItAfterItIsOn()
    {
        using var client = CreateAuthenticatedClient();
        var (oldSensorEnds, newSensorBegins, cleanup) = await RegisterACgmWithAChangeAsync(client, daysAgo: 5);
        await using var _ = cleanup;
        try
        {
            await SetDetectionAsync(client, enabled: false);
            (await InferredStartsAsShareAsync(oldSensorEnds, newSensorBegins)).Should().BeEmpty();

            await SetDetectionAsync(client, enabled: true);
            (await InferredStartsAsShareAsync(oldSensorEnds, newSensorBegins)).Should().ContainSingle();
        }
        finally
        {
            await SetDetectionAsync(client, enabled: true);
        }
    }

    /// <summary>
    /// Posts a day of readings either side of a G7 warm-up <paramref name="daysAgo"/> days back and
    /// registers the G7, which infers the start of the new sensor.
    /// </summary>
    private static async Task<(DateTime OldSensorEnds, DateTime NewSensorBegins, DeviceCleanup Cleanup)> RegisterACgmWithAChangeAsync(
        HttpClient client, int daysAgo)
    {
        var serial = Guid.NewGuid().ToString("N")[..12];
        var now = DateTime.UtcNow;
        var oldSensorEnds = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddDays(-daysAgo);
        var newSensorBegins = oldSensorEnds.AddMinutes(40);

        var readings = new List<object>();
        for (var t = oldSensorEnds.AddDays(-1); t <= oldSensorEnds; t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        for (var t = newSensorBegins; t <= newSensorBegins.AddDays(1); t = t.AddMinutes(5))
            readings.Add(Reading(t, serial));
        (await client.PostAsJsonAsync("/api/v4/glucose/sensor/bulk", readings)).EnsureSuccessStatusCode();

        var registered = await client.PostAsJsonAsync("/api/v4/patient-record/devices", new
        {
            deviceCategory = "CGM",
            manufacturer = "Dexcom",
            model = "G7",
            catalogId = "dexcom-g7",
            serialNumber = serial,
            isCurrent = true,
        });
        registered.EnsureSuccessStatusCode();
        return (oldSensorEnds, newSensorBegins, new DeviceCleanup(client, await IdOfAsync(registered)));
    }

    private Task SetDetectionAsClampedMemberAsync(bool enabled) =>
        WithTenantScopeAsync(async services =>
        {
            services.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
            return await services.GetRequiredService<IUISettingsService>().PatchSectionAsync<DataQualitySettings>(
                UISettingsSections.DataQuality,
                JsonSerializer.SerializeToElement(new { sensorChangeDetection = new { enabled } }));
        });

    private Task<List<DeviceEvent>> InferredStartsAsShareAsync(DateTime oldSensorEnds, DateTime newSensorBegins) =>
        WithTenantScopeAsync(async services =>
        {
            var read = services.GetRequiredService<ICategoryReadContext>();
            read.MarkShare();
            read.SetVisibleCategories(Scope.DevicesRead);
            read.SetFullHistory(true);
            var events = await services.GetRequiredService<IDeviceEventRepository>().GetAsync(
                oldSensorEnds.AddHours(-1), newSensorBegins.AddHours(1), device: null, source: DataSources.SensorSessionInference);
            return events.ToList();
        });

    private static async Task SetDetectionAsync(HttpClient client, bool enabled)
    {
        var response = await client.PatchAsJsonAsync(
            "/api/v4/ui-settings/dataQuality", new { sensorChangeDetection = new { enabled } });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private static async Task EditStartDateAsync(HttpClient client, Guid deviceId, object device, DateTime startDate)
    {
        var json = JsonSerializer.SerializeToNode(device)!.AsObject();
        json["id"] = deviceId;
        json["startDate"] = DateOnly.FromDateTime(startDate).ToString("yyyy-MM-dd");
        var response = await client.PutAsJsonAsync($"/api/v4/patient-record/devices/{deviceId}", json);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private static async Task<List<JsonElement>> InferredStartsAsync(HttpClient client, DateTime oldSensorEnds, DateTime newSensorBegins)
    {
        var query = $"/api/v4/observations/device-events?from={oldSensorEnds.AddHours(-1):O}&to={newSensorBegins.AddHours(1):O}" +
            $"&source={DataSources.SensorSessionInference}";
        using var body = JsonDocument.Parse(await client.GetStringAsync(query));
        return body.RootElement.GetProperty("data").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static async Task<Guid> IdOfAsync(HttpResponseMessage registered) =>
        JsonDocument.Parse(await registered.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

    /// <summary>
    /// Deletes the test's device: the tenant is shared, and a Dexcom left registered is where the
    /// stamper would attribute the next test's readings before that test's own device exists.
    /// </summary>
    private sealed class DeviceCleanup(HttpClient client, Guid deviceId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() =>
            await client.DeleteAsync($"/api/v4/patient-record/devices/{deviceId}");
    }

    /// <summary>
    /// A reading carrying its sensor's serial, which tells the stamper whose it is among the other
    /// tests' Dexcoms registered in the shared tenant.
    /// </summary>
    private static object Reading(DateTime at, string serial) => new
    {
        timestamp = new DateTimeOffset(at),
        mgdl = 120,
        dataSource = DataSources.DexcomConnector,
        device = $"{DataSources.DexcomConnector} {serial}",
    };
}
