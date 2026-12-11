using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Devices;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using static Nocturne.API.Tests.Controllers.V4.Profiles.UISettingsControllerHarness;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// Turning sensor change detection off marks the inferred sensor starts hidden in the transaction that
/// saves the setting, and either change puts the trackers in step once, in the tenant's job scope and
/// with no token the request can cancel.
/// </summary>
[Trait("Category", "Unit")]
public class UISettingsControllerSensorChangeTests
{
    private readonly Mock<ISensorSessionInferenceService> _sessions = new();
    private readonly Mock<ISensorSessionInferenceRunner> _runner = new();
    private readonly NocturneDbContext _db = NewDatabase();

    public UISettingsControllerSensorChangeTests()
    {
        _runner
            .Setup(r => r.RunAsync(
                UISettingsServices.Tenant,
                It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                CancellationToken.None))
            .Returns<TenantContext, Func<ISensorSessionInferenceService, CancellationToken, Task>, CancellationToken>(
                (_, work, token) => work(_sessions.Object, token));
    }

    private Task<DeviceEventEntity> SeedAsync(string? dataSource) => SeedAsync(dataSource, hidden: false);

    private async Task<DeviceEventEntity> SeedAsync(string? dataSource, bool hidden)
    {
        var row = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            EventType = "SensorStart",
            DataSource = dataSource,
            Timestamp = DateTime.UtcNow,
            InferenceHidden = hidden,
        };
        _db.DeviceEvents.Add(row);
        await _db.SaveChangesAsync();
        return row;
    }

    private Task<bool> HiddenAsync(Guid id) => _db.DeviceEvents
        .IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey, NocturneDbContext.SoftDeleteFilterKey])
        .AsNoTracking().Where(e => e.Id == id).Select(e => e.InferenceHidden).SingleAsync();

    [Fact]
    public async Task SwitchingDetectionOff_HidesTheInferredStartsAndNoOthers()
    {
        var inferred = await SeedAsync(DataSources.SensorSessionInference);
        var recorded = await SeedAsync(DataSources.XDrip);
        var controller = NewController(_db, sensorSessions: _runner.Object);

        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":false}}""");

        Assert.True(await HiddenAsync(inferred.Id));
        Assert.False(await HiddenAsync(recorded.Id));
        _sessions.Verify(s => s.ApplyDetectionSettingAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SwitchingDetectionBackOn_ShowsThemAgain()
    {
        var inferred = await SeedAsync(DataSources.SensorSessionInference, hidden: true);
        var controller = NewController(_db, sensorSessions: _runner.Object);

        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":true}}""");

        Assert.False(await HiddenAsync(inferred.Id));
        _sessions.Verify(s => s.ApplyDetectionSettingAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TwoWritesOfOneValue_PutTheTrackersInStepOnce()
    {
        await SeedAsync(DataSources.SensorSessionInference);
        var controller = NewController(_db, sensorSessions: _runner.Object);

        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":false}}""");
        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":false}}""");
        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":true}}""");
        await controller.PatchDataQuality("""{"sensorChangeDetection":{"enabled":true}}""");

        _sessions.Verify(s => s.ApplyDetectionSettingAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ASaveOfTheWholeConfiguration_MarksThemToo()
    {
        var inferred = await SeedAsync(DataSources.SensorSessionInference);
        var controller = NewController(_db, sensorSessions: _runner.Object);
        var settings = new UISettingsConfiguration();
        settings.DataQuality.SensorChangeDetection.Enabled = false;

        await controller.SaveUISettings(settings);

        Assert.True(await HiddenAsync(inferred.Id));
        _sessions.Verify(s => s.ApplyDetectionSettingAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWriteThatLeavesDetectionAsItWas_PutsNoTrackerInStep()
    {
        await SeedAsync(DataSources.SensorSessionInference);
        var controller = NewController(_db, sensorSessions: _runner.Object);

        await controller.PatchDataQuality("""{"sleepSchedule":{"bedtimeHour":1}}""");
        await controller.PatchFeatures("""{"display":{"focusHours":6}}""");
        await controller.SaveUISettings(new UISettingsConfiguration());

        _sessions.Verify(s => s.ApplyDetectionSettingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APatchOfAnotherSection_LeavesTheMarkAlone()
    {
        var inferred = await SeedAsync(DataSources.SensorSessionInference, hidden: true);
        var controller = NewController(_db, sensorSessions: _runner.Object);

        await controller.PatchFeatures("""{"display":{"focusHours":6}}""");

        Assert.True(await HiddenAsync(inferred.Id));
    }
}
