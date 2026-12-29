using Nocturne.Core.Models;
using Nocturne.API.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Controllers.V4;

public class PatientRecordControllerTests
{
    private readonly Mock<IPatientRecordRepository> _recordRepo;
    private readonly Mock<IPatientDeviceRepository> _deviceRepo;
    private readonly Mock<IPatientInsulinRepository> _insulinRepo;
    private readonly Mock<IDeviceService> _deviceService;
    private readonly Mock<ISensorGlucoseRepository> _sensorGlucoseRepo;
    private readonly Mock<IDeviceReattributionService> _reattribution;
    private readonly Mock<ISensorSessionInferenceRunner> _sessionInference = new();
    private readonly Mock<ISensorSessionInferenceService> _inference = new();
    private readonly Mock<ITenantCache> _tenantCache = new();
    private readonly Mock<IPrimaryCgm> _primaryCgm = new();
    private readonly Mock<IDeviceTrackerProvisioner> _trackerProvisioner = new();
    private readonly PatientRecordController _controller;

    private static readonly TenantContext Tenant = new(Guid.NewGuid(), "sleepy", "Sleepy", true, IsDemo: false);
    private readonly SettableTenantAccessor _tenantAccessor = new(Tenant);

    public PatientRecordControllerTests()
    {
        _recordRepo = new Mock<IPatientRecordRepository>();
        _deviceRepo = new Mock<IPatientDeviceRepository>();
        _insulinRepo = new Mock<IPatientInsulinRepository>();
        _deviceService = new Mock<IDeviceService>();
        _sensorGlucoseRepo = new Mock<ISensorGlucoseRepository>();
        _reattribution = new Mock<IDeviceReattributionService>();

        _controller = new PatientRecordController(
            _recordRepo.Object,
            _deviceRepo.Object,
            _primaryCgm.Object,
            _insulinRepo.Object,
            _sensorGlucoseRepo.Object,
            new PatientDeviceHistory(
                _deviceService.Object, _deviceRepo.Object, _reattribution.Object, _sessionInference.Object, _tenantAccessor, new CategoryReadContext(), TimeProvider.System,
                NullLogger<PatientDeviceHistory>.Instance),
            _trackerProvisioner.Object,
            _tenantCache.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        _sessionInference
            .Setup(r => r.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns((TenantContext _, Func<ISensorSessionInferenceService, CancellationToken, Task> work, CancellationToken ct)
                => work(_inference.Object, ct));
        _deviceRepo
            .Setup(x => x.UpdateAsync(It.IsAny<Guid>(), It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, PatientDevice m, WriteOrigin _, CancellationToken _) => m);
        _reattribution
            .Setup(x => x.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        GivenUnexplained();
        _deviceRepo.Setup(x => x.MarkExplainedAsync(It.IsAny<UnexplainedDevice>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    private void GivenUnexplained(params PatientDevice[] devices) =>
        _deviceRepo
            .Setup(x => x.GetUnexplainedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. devices.Select(d => new UnexplainedDevice(d, DateTime.UtcNow, IsDeleted: false))]);

    private void GivenCreateEchoes() =>
        _deviceRepo
            .Setup(x => x.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice m, WriteOrigin _, CancellationToken _) => m);

    private static PatientDevice Cgm() => new()
    {
        Id = Guid.NewGuid(), DeviceCategory = DeviceCategory.CGM, Manufacturer = "Dexcom", Model = "G7", CatalogId = "dexcom-g7",
    };

    [Theory]
    [InlineData("America", null)]
    [InlineData("Not/A_Zone", "Europe/London")]
    [InlineData(" ", "")]
    public async Task UpdatePatientRecord_RefusesATimezoneThatNamesNoZone(string timezone, string? stored)
    {
        _recordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = stored });

        var result = await _controller.UpdatePatientRecord(new PatientRecord { Timezone = timezone }, CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<ValidationProblemDetails>()
            .Which.Errors[nameof(PatientRecord.Timezone)].Should().Equal("Timezone must name a time zone.");
        _recordRepo.Verify(
            r => r.UpdateAsync(It.IsAny<PatientRecord>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("UTC")]
    [InlineData("Australia/Sydney")]
    [InlineData("AUS Eastern Standard Time")]
    [InlineData("Old/Zone")]
    public async Task UpdatePatientRecord_StoresNoTimezoneAZoneOrTheStoredOne(string? timezone)
    {
        _recordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = "Old/Zone" });
        var sent = new PatientRecord { Timezone = timezone, PreferredName = "Sam" };

        (await _controller.UpdatePatientRecord(sent, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();

        _recordRepo.Verify(r => r.UpdateAsync(sent, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_ReadsTheTenantsOwnRate()
    {
        _recordRepo.Setup(r => r.GetCarbAbsorptionRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(25);

        var result = await _controller.GetCarbAbsorptionRate(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should()
            .Be(new CarbAbsorptionRateSetting { GramsPerHour = 25 });
    }

    [Fact]
    public async Task SetCarbAbsorptionRate_StoresIt()
    {
        var result = await _controller.SetCarbAbsorptionRate(new CarbAbsorptionRateSetting { GramsPerHour = 25 }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _recordRepo.Verify(r => r.SetCarbAbsorptionRateAsync(25, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTargetGroup_ReadsTheGroupThePersonIsJudgedAgainst()
    {
        _recordRepo.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DiabetesPopulation.Elderly);

        var result = await _controller.GetTargetGroup(CancellationToken.None);

        var state = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TargetGroupState>().Subject;
        state.Group.Should().Be(DiabetesPopulation.Elderly);
        state.Default.Should().Be(TargetGroups.Default);
        state.Choices.Select(c => c.Group).Should().Equal(TargetGroups.Choices);
        state.Choices.Should().OnlyContain(c => c.Targets.TargetLow == ClinicalTargets.ForPopulation(c.Group).TargetLow
            && c.Targets.TargetHigh == ClinicalTargets.ForPopulation(c.Group).TargetHigh
            && c.Targets.TargetTIR == ClinicalTargets.ForPopulation(c.Group).TargetTIR);
    }

    [Fact]
    public async Task SetTargetGroup_StoresItAndClearsTheStatisticsCache()
    {
        _recordRepo.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DiabetesPopulation.Pregnancy);

        var result = await _controller.SetTargetGroup(new TargetGroupSetting { Group = DiabetesPopulation.Pregnancy }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TargetGroupState>()
            .Which.Group.Should().Be(DiabetesPopulation.Pregnancy);
        _recordRepo.Verify(r => r.SetTargetGroupAsync(DiabetesPopulation.Pregnancy, It.IsAny<CancellationToken>()), Times.Once);
        _tenantCache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetTargetGroup_ClearingItReadsAsTheDefault()
    {
        _recordRepo.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TargetGroups.Default);

        var result = await _controller.SetTargetGroup(new TargetGroupSetting { Group = null }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TargetGroupState>()
            .Which.Group.Should().Be(TargetGroups.Default);
        _recordRepo.Verify(r => r.SetTargetGroupAsync(null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetTargetGroup_ARefusedGroup_ReachesTheRefusalFilterAndKeepsTheCache()
    {
        _recordRepo.Setup(r => r.SetTargetGroupAsync((DiabetesPopulation)2, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InputRefusedException("not a choice"));

        var act = () => _controller.SetTargetGroup(new TargetGroupSetting { Group = (DiabetesPopulation)2 }, CancellationToken.None);

        await act.Should().ThrowAsync<InputRefusedException>();
        _tenantCache.Verify(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetCarbAbsorptionRate_AndSetTargetGroup_LetADefectReachTheErrorHandler()
    {
        _recordRepo.Setup(r => r.SetCarbAbsorptionRateAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));
        _recordRepo.Setup(r => r.SetTargetGroupAsync(It.IsAny<DiabetesPopulation?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));

        var rate = () => _controller.SetCarbAbsorptionRate(new CarbAbsorptionRateSetting { GramsPerHour = 30 }, CancellationToken.None);
        var group = () => _controller.SetTargetGroup(new TargetGroupSetting { Group = null }, CancellationToken.None);

        await rate.Should().ThrowAsync<ArgumentException>();
        await group.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CreateDevice_ForACgm_InfersItsSensorSessionHistoryForTheTenant()
    {
        GivenCreateEchoes();
        var device = Cgm();
        GivenUnexplained(device);

        await _controller.CreateDevice(device);

        _sessionInference.Verify(r => r.RunAsync(
            Tenant, It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Once);
        _inference.Verify(i => i.InferHistoryAsync(device, It.IsAny<CancellationToken>()), Times.Once);
    }

    private void GivenStored(PatientDevice device) =>
        _deviceRepo.Setup(x => x.GetByIdAsync(device.Id, It.IsAny<CancellationToken>())).ReturnsAsync(device);

    [Fact]
    public async Task UpdateDevice_ChangingACgmsDates_ReattributesAndInfersItsHistory()
    {
        var stored = Cgm();
        GivenStored(stored);
        var edited = Cgm();
        edited.Id = stored.Id;
        edited.StartDate = new DateOnly(2026, 9, 1);
        GivenUnexplained(edited);

        await _controller.UpdateDevice(edited.Id, edited);

        _reattribution.Verify(r => r.ReattributeForDeviceAsync(edited, It.IsAny<CancellationToken>()), Times.Once);
        _inference.Verify(i => i.InferHistoryAsync(edited, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A delete that fails after its starts are gone would leave a live device without them.</summary>
    [Fact]
    public async Task DeleteDevice_ForACgm_TakesItsInferredStartsBackOnceItIsDeleted()
    {
        var stored = Cgm();
        var order = new List<string>();
        _inference
            .Setup(i => i.ForgetDeviceAsync(stored, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("forget"))
            .Returns(Task.CompletedTask);
        _deviceRepo
            .Setup(x => x.GetUnexplainedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UnexplainedDevice(stored, DateTime.UtcNow, IsDeleted: true)]);
        _deviceRepo
            .Setup(x => x.DeleteAsync(stored.Id, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("delete"))
            .Returns(Task.CompletedTask);

        await _controller.DeleteDevice(stored.Id);

        order.Should().Equal("delete", "forget");
    }

    [Fact]
    public async Task DeleteDevice_ThatFails_TakesNoStartsBack()
    {
        var stored = Cgm();
        GivenUnexplained(stored);
        _deviceRepo
            .Setup(x => x.DeleteAsync(stored.Id, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var delete = () => _controller.DeleteDevice(stored.Id);

        await delete.Should().ThrowAsync<InvalidOperationException>();
        _sessionInference.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateDevice_ProvisionsTheDevicesTrackersForTheCaller()
    {
        GivenCreateEchoes();
        var subjectId = Guid.NewGuid();
        _controller.HttpContext.Items[AuthContextKeys.AuthContext] =
            new AuthContext { IsAuthenticated = true, SubjectId = subjectId };
        var pump = new PatientDevice { DeviceCategory = DeviceCategory.InsulinPump, CatalogId = "omnipod-dash" };

        await _controller.CreateDevice(pump);

        _trackerProvisioner.Verify(
            p => p.ProvisionAsync(pump, subjectId.ToString(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateDevice_WithoutASubject_ProvisionsNoTrackers()
    {
        GivenCreateEchoes();

        await _controller.CreateDevice(new PatientDevice { DeviceCategory = DeviceCategory.InsulinPump, CatalogId = "omnipod-dash" });

        _trackerProvisioner.VerifyNoOtherCalls();
    }

    /// <summary>The device is already saved, so the request still succeeds.</summary>
    [Fact]
    public async Task CreateDevice_WhenInferringHistoryFails_StillReturnsTheCreatedDevice()
    {
        GivenCreateEchoes();
        _inference
            .Setup(i => i.InferHistoryAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        GivenUnexplained(Cgm());

        var result = await _controller.CreateDevice(Cgm());

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        _deviceRepo.Verify(x => x.MarkExplainedAsync(It.IsAny<UnexplainedDevice>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateDevice_WithSerialNumber_ResolvesDeviceId()
    {
        // Arrange
        var expectedDeviceId = Guid.NewGuid();
        var model = new PatientDevice
        {
            DeviceCategory = DeviceCategory.InsulinPump,
            Manufacturer = "Medtronic",
            Model = "780G",
            SerialNumber = "ABC123",
        };

        _deviceService
            .Setup(x => x.ResolveAsync(
                DeviceCategory.InsulinPump,
                "Medtronic 780G",
                "ABC123",
                It.IsAny<long>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedDeviceId);

        _deviceRepo
            .Setup(x => x.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice m, WriteOrigin origin, CancellationToken _) => m);

        // Act
        var result = await _controller.CreateDevice(model);

        // Assert
        _deviceService.Verify(x => x.ResolveAsync(
            DeviceCategory.InsulinPump,
            "Medtronic 780G",
            "ABC123",
            It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Once);

        var createdResult = result.Result.Should().BeOfType<CreatedAtActionResult>().Subject;
        var device = createdResult.Value.Should().BeOfType<PatientDevice>().Subject;
        device.DeviceId.Should().Be(expectedDeviceId);
    }

    [Fact]
    public async Task CreateDevice_WithoutSerialNumber_DoesNotResolveDeviceId()
    {
        // Arrange
        var model = new PatientDevice
        {
            DeviceCategory = DeviceCategory.CGM,
            Manufacturer = "Dexcom",
            Model = "G7",
            SerialNumber = null,
        };

        _deviceRepo
            .Setup(x => x.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice m, WriteOrigin origin, CancellationToken _) => m);

        // Act
        await _controller.CreateDevice(model);

        // Assert
        _deviceService.Verify(x => x.ResolveAsync(
            It.IsAny<DeviceCategory>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateDevice_WithSerialNumber_ResolvesDeviceId()
    {
        // Arrange
        var deviceId = Guid.NewGuid();
        var expectedDeviceId = Guid.NewGuid();
        var model = new PatientDevice
        {
            DeviceCategory = DeviceCategory.InsulinPump,
            Manufacturer = "Tandem",
            Model = "t:slim X2",
            SerialNumber = "XYZ789",
        };

        _deviceService
            .Setup(x => x.ResolveAsync(
                DeviceCategory.InsulinPump,
                "Tandem t:slim X2",
                "XYZ789",
                It.IsAny<long>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedDeviceId);

        _deviceRepo
            .Setup(x => x.UpdateAsync(deviceId, It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, PatientDevice m, WriteOrigin origin, CancellationToken _) => m);

        // Act
        var result = await _controller.UpdateDevice(deviceId, model);

        // Assert
        _deviceService.Verify(x => x.ResolveAsync(
            DeviceCategory.InsulinPump,
            "Tandem t:slim X2",
            "XYZ789",
            It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Once);

        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var device = okResult.Value.Should().BeOfType<PatientDevice>().Subject;
        device.DeviceId.Should().Be(expectedDeviceId);
    }

    [Fact]
    public async Task CreateDevice_WithWhitespaceSerialNumber_DoesNotResolveDeviceId()
    {
        // Arrange
        var model = new PatientDevice
        {
            DeviceCategory = DeviceCategory.CGM,
            Manufacturer = "Abbott",
            Model = "Libre 3",
            SerialNumber = "   ",
        };

        _deviceRepo
            .Setup(x => x.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice m, WriteOrigin origin, CancellationToken _) => m);

        // Act
        await _controller.CreateDevice(model);

        // Assert
        _deviceService.Verify(x => x.ResolveAsync(
            It.IsAny<DeviceCategory>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDiscoveredSources_ReturnsRepositoryResults()
    {
        var discovered = new List<DiscoveredSource>
        {
            new("xdrip", "DexcomG6", 42, DateTime.UtcNow),
        };
        _sensorGlucoseRepo
            .Setup(r => r.GetDiscoveredSourcesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(discovered);

        var result = await _controller.GetDiscoveredSources();

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(discovered);
    }

    [Fact]
    public async Task CreateDevice_ReattributesTheCreatedDevice()
    {
        var model = new PatientDevice
        {
            DeviceCategory = DeviceCategory.CGM,
            Manufacturer = "Dexcom",
            Model = "G7",
        };
        PatientDevice? created = null;
        _deviceRepo
            .Setup(x => x.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice m, WriteOrigin _, CancellationToken _) => { created = m; return m; });
        GivenUnexplained(model);

        await _controller.CreateDevice(model);

        _reattribution.Verify(
            r => r.ReattributeForDeviceAsync(created!, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReorderDevices_MapsAssignmentsToRepository()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var assignments = new List<DeviceRankAssignment>
        {
            new(a, 0),
            new(b, 1),
        };
        var changed = new List<PatientDevice> { new() { Id = a, Rank = 0 } };
        IReadOnlyList<(Guid Id, int Rank)>? captured = null;
        _deviceRepo
            .Setup(x => x.ReorderAsync(It.IsAny<IReadOnlyList<(Guid, int)>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<(Guid, int)>, WriteOrigin, CancellationToken>((r, _, _) => captured = r)
            .ReturnsAsync(changed);

        var result = await _controller.ReorderDevices(assignments);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(changed);
        captured.Should().NotBeNull();
        captured.Should().Contain((a, 0));
        captured.Should().Contain((b, 1));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task CreateInsulin_IsPrimaryWhenNoCurrentPrimarySharesItsRoleOrWhenAsked(
        bool primaryRecorded, bool askedPrimary, bool expectedPrimary)
    {
        var basal = new PatientInsulin { Id = Guid.NewGuid(), Role = InsulinRole.Basal, IsCurrent = true, IsPrimary = true, Dia = 24 };
        var bolus = new PatientInsulin { Id = Guid.NewGuid(), Role = InsulinRole.Bolus, IsCurrent = true, IsPrimary = primaryRecorded, Dia = 4 };
        _insulinRepo.Setup(r => r.GetCurrentAsync(It.IsAny<CancellationToken>())).ReturnsAsync([basal, bolus]);
        PatientInsulin? sent = null;
        _insulinRepo
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<PatientInsulin, WriteOrigin, CancellationToken>((m, _, _) => sent = m)
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);

        await _controller.CreateInsulin(new PatientInsulin
        {
            Id = Guid.NewGuid(), Name = "Humalog", Role = InsulinRole.Bolus, IsCurrent = true, Dia = 4, IsPrimary = askedPrimary,
        });

        sent!.IsPrimary.Should().Be(expectedPrimary);
        _insulinRepo.Verify(r => r.SetPrimaryAsync(sent.Id, It.IsAny<CancellationToken>()), expectedPrimary ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetPrimaryCgm_RefusesADeviceThatIsNotInUse(bool named)
    {
        var id = Guid.NewGuid();
        _primaryCgm.Setup(p => p.NameAsync(id, WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(named);

        var result = await _controller.SetPrimaryCgm(new SetPrimaryCgmRequest(id));

        ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)result).StatusCode.Should().Be(named ? 204 : 400);
    }

    [Fact]
    public async Task ReorderDevices_KeepsThePrimaryFirst_AndReturnsWhereItEndedUp()
    {
        var (primary, other) = (Cgm(), Cgm());
        primary.Rank = 1;
        other.Rank = 0;
        var moved = new PatientDevice { Id = primary.Id, DeviceCategory = DeviceCategory.CGM, Rank = -1 };
        _deviceRepo.Setup(r => r.ReorderAsync(It.IsAny<IReadOnlyList<(Guid, int)>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([other, primary]);
        _primaryCgm.Setup(p => p.KeepFirstAsync(WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(moved);

        var result = await _controller.ReorderDevices([new DeviceRankAssignment(other.Id, 0), new DeviceRankAssignment(primary.Id, 1)]);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IEnumerable<PatientDevice>>()
            .Which.Should().Equal(other, moved);
    }

    [Fact]
    public async Task AWriteOfADevice_KeepsThePrimaryFirst()
    {
        GivenCreateEchoes();
        await _controller.CreateDevice(Cgm());
        var device = Cgm();
        await _controller.UpdateDevice(device.Id, device);

        _primaryCgm.Verify(p => p.KeepFirstAsync(WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
