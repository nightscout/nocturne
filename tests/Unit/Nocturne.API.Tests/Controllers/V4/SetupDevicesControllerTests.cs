using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Authorization;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

public class SetupDevicesControllerTests : IDisposable
{
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
            owned.Dispose();
    }

    private SetupDevicesController Build(params string[] grantedScopes)
    {
        var database = TestDbContextFactory.CreateSqlite();
        var db = database.CreateContext(Guid.CreateVersion7());
        _owned.AddRange([database, db]);
        db.Tenants.Add(new TenantEntity { Id = db.TenantId, Slug = "own", DisplayName = "Own" });
        db.SaveChanges();
        var factory = new TestNocturneDbContextFactory(db);
        var service = new DeviceSetupService(
            factory,
            new ConnectorConfigurationRepository(factory, time: TimeProvider.System),
            new PatientDeviceRepository(factory, NullLogger<PatientDeviceRepository>.Instance, time: TimeProvider.System),
            new PatientInsulinRepository(factory, NullLogger<PatientInsulinRepository>.Instance, time: TimeProvider.System),
            new PatientRecordRepository(factory, NullLogger<PatientRecordRepository>.Instance),
            Mock.Of<IPatientDeviceHistory>(),
            DeviceDateClockDoubles.Utc(),
            new TrackerRepository(factory, timeProvider: TimeProvider.System),
            new TrackerRepository(factory, timeProvider: TimeProvider.System),
            Mock.Of<ITrackerAlertRuleSyncService>(),
            Mock.Of<ITherapySettingsResolver>(t =>
                t.GetActionTimeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>())
                    == Task.FromResult(new InsulinActionTime(InsulinActionTimeSource.Unset, null, null))),
            new ConsumableTrackerWriter(
                Mock.Of<IDeviceEventRepository>(), Mock.Of<ITrackerAlertRuleSyncService>(), Rearms.Unannounced(),
                Mock.Of<IDeviceEventReactor>(), Mock.Of<ISignalRBroadcastService>(), TimeProvider.System,
                NullLogger<ConsumableTrackerWriter>.Instance),
            TimeProvider.System,
            NullLogger<DeviceSetupService>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(grantedScopes);
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() };
        return new SetupDevicesController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Theory]
    [InlineData(nameof(SetupDevicesController.GetDeviceSetup))]
    [InlineData(nameof(SetupDevicesController.GetInsulinActionTime))]
    [InlineData(nameof(SetupDevicesController.ConfirmSetupDevice))]
    [InlineData(nameof(SetupDevicesController.AddSetupInsulin))]
    [InlineData(nameof(SetupDevicesController.SetTakesNoInsulin))]
    [InlineData(nameof(SetupDevicesController.AddSetupTracker))]
    [InlineData(nameof(SetupDevicesController.RemoveSetupInsulin))]
    [InlineData(nameof(SetupDevicesController.RemoveSetupTracker))]
    public void EveryEndpoint_RefusesAMemberWhoIsNotAnOwner(string action)
    {
        var refusal = ActionGate.Evaluate(
                typeof(SetupDevicesController),
                action,
                new HashSet<string>([Scope.DevicesReadWrite, Scope.TherapyReadWrite, Scope.AlertsReadWrite]),
                new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() })
            .Should().BeOfType<ScopeForbiddenResult>().Subject;

        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refusal.Scopes.Should().Contain(Scope.FullAccess);
    }

    [Fact]
    public async Task GetInsulinActionTime_ReturnsTheResolvedTimeAndItsSource()
    {
        var result = await Build(Scope.FullAccess).GetInsulinActionTime(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.Unset, null, null));
    }

    [Fact]
    public async Task ConfirmThenTracker_ReturnsTheUpdatedSetup_WithTheOwnersTracker()
    {
        var controller = Build(Scope.FullAccess);

        var confirmed = await controller.ConfirmSetupDevice(new() { CatalogId = "dexcom-g7" }, CancellationToken.None);
        var setup = confirmed.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DeviceSetup>().Subject;
        setup.Trackers.Should().ContainSingle().Which.WearDays.Should().Be(10);

        var tracked = await controller.AddSetupTracker(
            new() { Kind = TrackerOfferKind.Sensor, Name = "Dexcom G7 sensor" }, CancellationToken.None);
        tracked.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DeviceSetup>()
            .Which.Trackers.Single().DefinitionId.Should().NotBeNull();
    }

    [Fact]
    public async Task Writes_LeaveABadCatalogueIdAndNoneOverAnInsulinToTheSetupFilter()
    {
        var controller = Build(Scope.FullAccess);

        var badId = () => controller.ConfirmSetupDevice(new() { CatalogId = "not-a-device" }, CancellationToken.None);
        await badId.Should().ThrowAsync<InputRefusedException>();

        await controller.AddSetupInsulin(new() { FormulationId = "humalog" }, CancellationToken.None);
        var none = () => controller.SetTakesNoInsulin(new() { TakesNoInsulin = true }, CancellationToken.None);
        await none.Should().ThrowAsync<ConflictRefusedException>();
    }
}
