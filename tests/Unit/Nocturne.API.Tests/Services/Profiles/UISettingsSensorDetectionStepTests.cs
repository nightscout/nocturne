using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// The tracker step a write turning sensor change detection on owes is kept on the settings row
/// until a step settles it (<see cref="ISensorSessionInferenceService.ApplyDetectionSettingAsync"/>).
/// </summary>
[Trait("Category", "Unit")]
public sealed class UISettingsSensorDetectionStepTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.CreateVersion7());
    private readonly Mock<ISensorSessionInferenceRunner> _runner = new();

    public void Dispose() => _db.Dispose();

    private UISettingsService Service() => UISettingsServices.New(_db.ContextFactory.AsNocturneFactory(), _runner.Object);

    private Task<DataQualitySettings> SetDetectionAsync(bool enabled) =>
        Service().PatchSectionAsync<DataQualitySettings>(
            UISettingsSections.DataQuality,
            JsonSerializer.SerializeToElement(new { sensorChangeDetection = new { enabled } }));

    private async Task<DeviceEventEntity> SeedInferredStartAsync(bool hidden)
    {
        await using var db = _db.CreateContext();
        var row = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _db.TenantId,
            EventType = nameof(DeviceEventType.SensorStart),
            DataSource = DataSources.SensorSessionInference,
            Timestamp = DateTime.UtcNow.AddDays(-1),
            IsInferred = true,
            InferenceHidden = hidden,
        };
        db.DeviceEvents.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private Task<Guid?> OwedAsync() => Service().GetPendingSensorDetectionStepAsync();

    [Fact]
    public async Task TurningDetectionOn_LeavesTheStepOwedWhenTheStepAfterTheCommitFails_AndTheNextPassOffersTheNewestStart()
    {
        await SeedInferredStartAsync(hidden: true);
        _runner
            .Setup(r => r.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var write = () => SetDetectionAsync(enabled: true);
        await write.Should().ThrowAsync<TimeoutException>();

        (await Service().GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality))!
            .SensorChangeDetection.Enabled.Should().BeTrue();
        (await OwedAsync()).Should().NotBeNull();

        var pass = new LivePass(Service());
        await pass.Service.InferAsync(DateTime.UtcNow.AddHours(-48), DateTime.UtcNow);

        pass.Reactor.Verify(r => r.OnReplayedAsync(
            It.Is<IReadOnlyList<DeviceEvent>>(l => l.Count == 1 && l[0].Id == pass.Newest.Id), It.IsAny<CancellationToken>()), Times.Once);
        (await OwedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task AWriteThatLeavesDetectionOn_KeepsTheStepTheEarlierWriteLeftOwed()
    {
        await SeedInferredStartAsync(hidden: true);
        await SetDetectionAsync(enabled: true);
        var owed = await OwedAsync();

        await SetDetectionAsync(enabled: true);

        owed.Should().NotBeNull();
        (await OwedAsync()).Should().Be(owed);
    }

    [Fact]
    public async Task TurningDetectionOff_LeavesNoStepOwed()
    {
        await SeedInferredStartAsync(hidden: false);

        await SetDetectionAsync(enabled: false);

        (await OwedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task SettlingAnOlderStep_LeavesANewerOneOwed()
    {
        await SeedInferredStartAsync(hidden: true);
        await SetDetectionAsync(enabled: true);
        var older = (await OwedAsync())!.Value;
        await SetDetectionAsync(enabled: false);
        await SetDetectionAsync(enabled: true);
        var newer = (await OwedAsync())!.Value;

        await Service().ClearPendingSensorDetectionStepAsync(older);

        newer.Should().NotBe(older);
        (await OwedAsync()).Should().Be(newer);

        await Service().ClearPendingSensorDetectionStepAsync(newer);

        (await OwedAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStepPendedAfterAnOffStep_IsOwedExactlyWhenDetectionReadsOn(bool enabled)
    {
        await SetDetectionAsync(enabled);

        await Service().PendSensorDetectionStepIfOnAsync();

        (await OwedAsync()).HasValue.Should().Be(enabled);
    }

    [Fact]
    public async Task AStoredNullDetectionSetting_ReadsAsDetectionOn()
    {
        await using (var db = _db.CreateContext())
        {
            db.UISettings.Add(new UISettingsEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _db.TenantId,
                DataQuality = """{"sensorChangeDetection":null}""",
            });
            await db.SaveChangesAsync();
        }

        var pass = new LivePass(Service());
        await pass.Service.InferAsync(DateTime.UtcNow.AddHours(-48), DateTime.UtcNow);

        (await Service().GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality))!
            .SensorChangeDetection.Enabled.Should().BeTrue();
    }

    /// <summary>
    /// A live pass over one CGM with one shown inferred start no run follows, reading the settings
    /// through the real service.
    /// </summary>
    private sealed class LivePass
    {
        private static readonly PatientDevice G7 = new()
        {
            Id = Guid.CreateVersion7(),
            DeviceCategory = DeviceCategory.CGM,
            CatalogId = "dexcom-g7",
            IsCurrent = true,
        };

        public LivePass(UISettingsService settings)
        {
            Newest = new DeviceEvent
            {
                Id = Guid.CreateVersion7(),
                Timestamp = DateTime.UtcNow.AddDays(-1),
                EventType = DeviceEventType.SensorStart,
                PatientDeviceId = G7.Id,
                DataSource = DataSources.SensorSessionInference,
                SyncIdentifier = $"{G7.Id:N}:0",
            };

            var devices = new Mock<IPatientDeviceRepository>();
            devices.Setup(d => d.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            devices.Setup(d => d.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([G7]);

            var events = new Mock<IDeviceEventRepository>();
            events.Setup(e => e.GetInferredSessionStartsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([Newest]);
            events.Setup(e => e.GetAllCopiesAsync(
                    It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            Reactor.Setup(r => r.GetFollowedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<Guid>());

            var duplicates = new Mock<IDuplicateGroupReader>();
            duplicates.Setup(d => d.GetSurvivorsAsync(RecordType.DeviceEvent, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RecordType _, IReadOnlyCollection<Guid> ids, CancellationToken _) =>
                    ids.ToDictionary(id => id, _ => (IReadOnlyList<Guid>)[]));

            Service = new SensorSessionInferenceService(
                devices.Object, Mock.Of<ISensorGlucoseRepository>(), events.Object, Reactor.Object, duplicates.Object,
                Mock.Of<ISensorStateReportRepository>(), settings, TimeProvider.System,
                NullLogger<SensorSessionInferenceService>.Instance);
        }

        public DeviceEvent Newest { get; }

        public Mock<IDeviceEventReactor> Reactor { get; } = new();

        public SensorSessionInferenceService Service { get; }
    }
}
