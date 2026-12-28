using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class DeviceEventControllerTests
{
    private readonly Mock<IDeviceEventRepository> _repoMock = new();
    private readonly Mock<IPatientDeviceRepository> _patientDevicesMock = new();
    private readonly Mock<IPatientDeviceStamper> _deviceStamperMock = new();
    private readonly Mock<ITreatmentService> _treatmentsMock = new();

    public DeviceEventControllerTests()
    {
        _treatmentsMock.Setup(t => t.EditPumpEventsAsync(
                It.IsAny<IReadOnlyCollection<(DeviceEvent Stored, DeviceEvent Sent)>>(), It.IsAny<Func<Task<DeviceEvent>>>()))
            .Returns((IReadOnlyCollection<(DeviceEvent, DeviceEvent)> _, Func<Task<DeviceEvent>> write) => write());
        _treatmentsMock.Setup(t => t.EditPumpEventsAsync(
                It.IsAny<IReadOnlyCollection<(DeviceEvent Stored, DeviceEvent Sent)>>(), It.IsAny<Func<Task<DeviceEvent[]>>>()))
            .Returns((IReadOnlyCollection<(DeviceEvent, DeviceEvent)> _, Func<Task<DeviceEvent[]>> write) => write());
    }

    private DeviceEventController CreateController()
    {
        var controller = new DeviceEventController(
            _repoMock.Object,
            _patientDevicesMock.Object,
            _deviceStamperMock.Object,
            _treatmentsMock.Object);

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static UpsertDeviceEventRequest ValidRequest(Guid? patientDeviceId = null, DeviceEventType eventType = DeviceEventType.SiteChange) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = eventType,
        PatientDeviceId = patientDeviceId,
    };

    private void SetupCreatePassthrough(Action<DeviceEvent>? capture = null) =>
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<DeviceEvent, WriteOrigin, CancellationToken>((m, _, _) => capture?.Invoke(m))
            .ReturnsAsync((DeviceEvent m, WriteOrigin _, CancellationToken _) => m);

    private void SetupRegisteredDevice(Guid patientDeviceId) =>
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(patientDeviceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientDevice { Id = patientDeviceId, DeviceCategory = DeviceCategory.InsulinPump });

    [Fact]
    public async Task CreateBulk_StampsEachEventTypeWithItsOwnCategories()
    {
        var stamped = Guid.NewGuid();
        var passes = new List<(IReadOnlyList<DeviceCategory> Categories, DeviceEventType[] Events)>();
        _deviceStamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<IDeviceAttributed>, IReadOnlyList<DeviceCategory>, string?, CancellationToken>(
                (records, categories, _, _) =>
                {
                    passes.Add((categories, [.. records.Cast<DeviceEvent>().Select(e => e.EventType)]));
                    foreach (var record in records)
                        record.PatientDeviceId = stamped;
                })
            .Returns(Task.CompletedTask);

        IEnumerable<DeviceEvent>? persisted = null;
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<DeviceEvent>, WriteOrigin, CancellationToken>((e, _, _) => persisted = e.ToList())
            .ReturnsAsync((IEnumerable<DeviceEvent> e, WriteOrigin _, CancellationToken _) => [.. e]);

        await CreateController().CreateBulk(
        [
            ValidRequest(eventType: DeviceEventType.SiteChange),
            ValidRequest(eventType: DeviceEventType.SensorChange),
            ValidRequest(patientDeviceId: Guid.Empty, eventType: DeviceEventType.ReservoirChange),
            ValidRequest(eventType: DeviceEventType.SensorStart),
        ]);

        passes.Should().HaveCount(2, "one pass per distinct category list, not one per item");
        passes.Should().ContainSingle(pass => pass.Categories.Single() == DeviceCategory.CGM)
            .Which.Events.Should().Equal(DeviceEventType.SensorChange, DeviceEventType.SensorStart);
        passes.Should().ContainSingle(pass => pass.Categories.Single() == DeviceCategory.InsulinPump)
            .Which.Events.Should().Equal(DeviceEventType.SiteChange);

        persisted.Should().NotBeNull();
        persisted!.Should().SatisfyRespectively(
            site => site.PatientDeviceId.Should().Be(stamped),
            sensorChange => sensorChange.PatientDeviceId.Should().Be(stamped),
            cleared => cleared.PatientDeviceId.Should().Be(PatientDeviceIds.None),
            sensorStart => sensorStart.PatientDeviceId.Should().Be(stamped));
    }

    [Fact]
    public async Task Create_PersistsExplicitPatientDeviceId()
    {
        var patientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(patientDeviceId);
        DeviceEvent? persisted = null;
        SetupCreatePassthrough(m => persisted = m);

        var result = await CreateController().Create(ValidRequest(patientDeviceId));

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        persisted.Should().NotBeNull();
        persisted!.PatientDeviceId.Should().Be(patientDeviceId);
    }

    [Fact]
    public async Task Create_Returns400_WhenPatientDeviceIdDoesNotResolve()
    {
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice?)null);

        var result = await CreateController().Create(ValidRequest(Guid.NewGuid()));

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.Verify(r => r.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(DeviceEventType.SensorChange, DeviceCategory.CGM)]
    [InlineData(DeviceEventType.SensorStart, DeviceCategory.CGM)]
    [InlineData(DeviceEventType.SiteChange, DeviceCategory.InsulinPump)]
    [InlineData(DeviceEventType.ReservoirChange, DeviceCategory.InsulinPump)]
    public async Task Create_StampsUnattributedEvents_WithEventTypeCategory(DeviceEventType eventType, DeviceCategory expectedCategory)
    {
        SetupCreatePassthrough();

        await CreateController().Create(ValidRequest(eventType: eventType));

        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.Is<IReadOnlyList<DeviceCategory>>(c => c.Single() == expectedCategory),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_PersistsStampedAttribution()
    {
        var patientDeviceId = Guid.NewGuid();
        _deviceStamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<IDeviceAttributed>, IReadOnlyList<DeviceCategory>, string?, CancellationToken>(
                (records, _, _, _) => records[0].PatientDeviceId = patientDeviceId)
            .Returns(Task.CompletedTask);
        DeviceEvent? persisted = null;
        SetupCreatePassthrough(m => persisted = m);

        await CreateController().Create(ValidRequest());

        persisted.Should().NotBeNull();
        persisted!.PatientDeviceId.Should().Be(patientDeviceId);
    }

    [Fact]
    public async Task Update_PreservesAttribution_WhenRequestOmitsPatientDeviceId()
    {
        var id = Guid.NewGuid();
        var existing = new DeviceEvent
        {
            Id = id,
            Timestamp = DateTime.UtcNow,
            EventType = DeviceEventType.SiteChange,
            DeviceId = Guid.NewGuid(),
            PatientDeviceId = Guid.NewGuid(),
        };
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        DeviceEvent? updated = null;
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DeviceEvent, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, DeviceEvent m, WriteOrigin _, CancellationToken _) => m);

        var result = await CreateController().Update(id, ValidRequest());

        result.Result.Should().BeOfType<OkObjectResult>();
        updated.Should().NotBeNull();
        updated!.DeviceId.Should().Be(existing.DeviceId);
        updated.PatientDeviceId.Should().Be(existing.PatientDeviceId);
    }

    [Fact]
    public async Task Update_RelinksAttribution_WhenRequestCarriesPatientDeviceId()
    {
        var id = Guid.NewGuid();
        var newPatientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(newPatientDeviceId);
        var existing = new DeviceEvent
        {
            Id = id,
            Timestamp = DateTime.UtcNow,
            EventType = DeviceEventType.SiteChange,
            PatientDeviceId = Guid.NewGuid(),
        };
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        DeviceEvent? updated = null;
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DeviceEvent, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, DeviceEvent m, WriteOrigin _, CancellationToken _) => m);

        await CreateController().Update(id, ValidRequest(newPatientDeviceId));

        updated.Should().NotBeNull();
        updated!.PatientDeviceId.Should().Be(newPatientDeviceId);
    }

    [Fact]
    public async Task Update_Returns400_WhenPatientDeviceIdDoesNotResolve()
    {
        var id = Guid.NewGuid();
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceEvent { Id = id, Timestamp = DateTime.UtcNow, EventType = DeviceEventType.SiteChange });
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice?)null);

        var result = await CreateController().Update(id, ValidRequest(Guid.NewGuid()));

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        DeviceEvent? persisted = null;
        SetupCreatePassthrough(m => persisted = m);

        var result = await CreateController().Create(ValidRequest(Guid.Empty));

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        persisted.Should().NotBeNull();
        persisted!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    [Fact]
    public async Task Update_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        var id = Guid.NewGuid();
        var existing = new DeviceEvent
        {
            Id = id,
            Timestamp = DateTime.UtcNow,
            EventType = DeviceEventType.SiteChange,
            PatientDeviceId = Guid.NewGuid(),
        };
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        DeviceEvent? updated = null;
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DeviceEvent, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, DeviceEvent m, WriteOrigin _, CancellationToken _) => m);

        var result = await CreateController().Update(id, ValidRequest(Guid.Empty));

        result.Result.Should().BeOfType<OkObjectResult>();
        updated.Should().NotBeNull();
        updated!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    private void VerifyStamperNeverRan() =>
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.IsAny<IReadOnlyList<DeviceCategory>>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task GetAll_PassesPatientDeviceIdFilter_ToRepository()
    {
        var patientDeviceId = Guid.NewGuid();
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await CreateController().GetAll(from: null, to: null, patientDeviceId: patientDeviceId);

        result.Result.Should().BeOfType<OkObjectResult>();
        _repoMock.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), patientDeviceId,
            It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetAll_FullPageWithoutIncludeTotal_LeavesTotalNullWithoutCounting()
    {
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DeviceEvent()]);

        var result = await CreateController().GetAll(from: null, to: null, limit: 1);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<DeviceEvent>>().Subject;
        response.Pagination.Total.Should().BeNull();
        _repoMock.Verify(r => r.CountAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<Guid?>(), It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetAll_CountsWithTheFiltersTheDataQueryUses()
    {
        var patientDeviceId = Guid.NewGuid();
        DeviceEventType[] expected = [DeviceEventType.SiteChange, DeviceEventType.SensorChange, DeviceEventType.PodChange];
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DeviceEvent()]);
        _repoMock
            .Setup(r => r.CountAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<IReadOnlyCollection<DeviceEventType>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);

        var result = await CreateController().GetAll(
            from: null, to: null, device: "pump-a", source: "tandem", includeTotal: true,
            patientDeviceId: patientDeviceId, eventType: expected);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<DeviceEvent>>().Subject;
        response.Pagination.Total.Should().Be(7);
        _repoMock.Verify(r => r.GetAsync(
            null, null, "pump-a", "tandem", 100, 0, true, patientDeviceId,
            It.Is<IReadOnlyCollection<DeviceEventType>?>(t => t!.SequenceEqual(expected)),
            It.IsAny<CancellationToken>()), Times.Once);
        _repoMock.Verify(r => r.CountAsync(
            null, null, "pump-a", "tandem", patientDeviceId,
            It.Is<IReadOnlyCollection<DeviceEventType>?>(t => t!.SequenceEqual(expected)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetRenewals_ReadsTheRenewingKindsOldestFirst_AndServesWhatEachRenews()
    {
        IReadOnlyCollection<DeviceEventType>? asked = null;
        bool? descending = null;
        var pod = new DeviceEvent { Id = Guid.NewGuid(), Timestamp = DateTime.UnixEpoch.AddSeconds(1), EventType = DeviceEventType.PodActivated };
        var sensor = new DeviceEvent { Id = Guid.NewGuid(), Timestamp = DateTime.UnixEpoch.AddSeconds(2), EventType = DeviceEventType.SensorStart };
        var suspend = new DeviceEvent { Id = Guid.NewGuid(), Timestamp = DateTime.UnixEpoch.AddSeconds(3), EventType = DeviceEventType.PumpSuspend };
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<DateTime?, DateTime?, string?, string?, int, int, bool, Guid?, IReadOnlyCollection<DeviceEventType>?, CancellationToken>(
                (_, _, _, _, _, _, d, _, types, _) => (descending, asked) = (d, types))
            .ReturnsAsync([pod, sensor, suspend]);

        var result = await CreateController().GetRenewals(from: null, to: null);

        asked.Should().BeEquivalentTo(
        [
            DeviceEventType.SensorStart, DeviceEventType.SensorChange,
            DeviceEventType.SiteChange, DeviceEventType.CannulaChange, DeviceEventType.PodChange, DeviceEventType.PodActivated,
            DeviceEventType.InsulinChange, DeviceEventType.ReservoirChange,
            DeviceEventType.PumpBatteryChange,
        ]);
        descending.Should().BeFalse();
        ((OkObjectResult)result.Result!).Value.Should().BeOfType<List<DeviceRenewalEvent>>().Subject.Should().BeEquivalentTo(
            [
                new DeviceRenewalEvent { Id = pod.Id, Mills = 1_000, EventType = DeviceEventType.PodActivated, Renewal = LegacyConsumableKind.Site },
                new DeviceRenewalEvent { Id = sensor.Id, Mills = 2_000, EventType = DeviceEventType.SensorStart, Renewal = LegacyConsumableKind.Sensor },
            ],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task GetRenewals_RejectsATooWideRange_WithoutReading()
    {
        var from = DateTime.UtcNow.AddDays(-(V4ReadLimits.MaxDateSpanDays + 1));

        var result = await CreateController().GetRenewals(from, DateTime.UtcNow);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.VerifyNoOtherCalls();
    }

    private static readonly DateTime ChangesFrom = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ChangesTo = ChangesFrom.AddDays(90);

    private static DeviceEvent Change(double day, DeviceEventType type) =>
        new() { Id = Guid.NewGuid(), Timestamp = ChangesFrom.AddDays(day), EventType = type };

    /// <summary>A repository that keeps to the kinds, order and limit it is asked for.</summary>
    private void SetupStored(params DeviceEvent[] stored) =>
        _repoMock
            .Setup(r => r.GetAsync(
                ChangesFrom, ChangesTo, null, null,
                It.IsAny<int>(), 0, false, null,
                It.IsAny<IReadOnlyCollection<DeviceEventType>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? _, int limit, int _, bool _, Guid? _,
                    IReadOnlyCollection<DeviceEventType>? types, CancellationToken _) =>
                stored.Where(e => types!.Contains(e.EventType)).OrderBy(e => e.Timestamp).Take(limit).ToList());

    private static List<DeviceRenewalInterval> Intervals(ActionResult<List<DeviceRenewalInterval>> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<List<DeviceRenewalInterval>>().Subject;

    [Fact]
    public async Task GetRenewalIntervals_AveragesEachKind_AndCountsAChangeLoggedTwiceOnce()
    {
        SetupStored(
            Change(0, DeviceEventType.SiteChange),
            Change(1.0 / 24, DeviceEventType.CannulaChange),
            Change(2, DeviceEventType.SiteChange),
            Change(5, DeviceEventType.PodChange),
            Change(3, DeviceEventType.SensorStart),
            Change(4, DeviceEventType.PumpSuspend));

        var intervals = Intervals(await CreateController().GetRenewalIntervals(ChangesFrom, ChangesTo));

        intervals.Should().BeEquivalentTo(
        [
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.Sensor, AverageDays = null, IntervalCount = 0 },
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.Site, AverageDays = 2.5, IntervalCount = 2 },
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.Reservoir, AverageDays = null, IntervalCount = 0 },
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.PumpBattery, AverageDays = null, IntervalCount = 0 },
        ]);
    }

    [Fact]
    public async Task GetRenewalIntervals_CountsEveryChange_PastFiveHundredEvents()
    {
        // 500 changes an eighth of a day apart, then 100 a quarter of a day apart.
        var stored = Enumerable.Range(0, 500).Select(i => i / 8.0)
            .Concat(Enumerable.Range(1, 100).Select(i => 499 / 8.0 + i / 4.0));
        SetupStored([.. stored.Select(day => Change(day, DeviceEventType.SiteChange))]);

        var site = Intervals(await CreateController().GetRenewalIntervals(ChangesFrom, ChangesTo))
            .Single(i => i.Renewal == LegacyConsumableKind.Site);

        site.IntervalCount.Should().Be(599);
        site.AverageDays.Should().BeApproximately((499 / 8.0 + 25) / 599, 1e-6);
    }

    [Fact]
    public async Task GetRenewalIntervals_LeavesAPauseOutOfTheKindThatHasIt()
    {
        SetupStored(
        [
            .. new[] { 0, 3, 6, 46, 49 }.Select(day => Change(day, DeviceEventType.SiteChange)),
            .. new[] { 0, 20, 40, 60 }.Select(day => Change(day, DeviceEventType.ReservoirChange)),
        ]);

        var intervals = Intervals(await CreateController().GetRenewalIntervals(ChangesFrom, ChangesTo));

        intervals.Single(i => i.Renewal == LegacyConsumableKind.Site).Should().BeEquivalentTo(
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.Site, AverageDays = 3, IntervalCount = 3 });
        intervals.Single(i => i.Renewal == LegacyConsumableKind.Reservoir).Should().BeEquivalentTo(
            new DeviceRenewalInterval { Renewal = LegacyConsumableKind.Reservoir, AverageDays = 20, IntervalCount = 3 });
    }

    [Fact]
    public async Task GetRenewalIntervals_WithNoEvents_ServesEveryKindWithNoAverage()
    {
        SetupStored();

        var intervals = Intervals(await CreateController().GetRenewalIntervals(ChangesFrom, ChangesTo));

        intervals.Select(i => i.Renewal).Should().BeEquivalentTo(Enum.GetValues<LegacyConsumableKind>());
        intervals.Should().OnlyContain(i => i.AverageDays == null && i.IntervalCount == 0);
    }

    [Fact]
    public async Task GetRenewalIntervals_GivesACallerLimitedTo24HoursNoAverage()
    {
        SetupStored(Change(89.2, DeviceEventType.SiteChange), Change(89.6, DeviceEventType.SiteChange));
        var reads = new Mock<ICategoryReadContext>();
        reads.SetupGet(r => r.IsHistoryClamped).Returns(true);
        var controller = CreateController();
        controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton(reads.Object).BuildServiceProvider();

        var intervals = Intervals(await controller.GetRenewalIntervals(ChangesFrom, ChangesTo));

        intervals.Should().HaveCount(4).And.OnlyContain(i => i.AverageDays == null && i.IntervalCount == 0);
    }

    [Fact]
    public async Task GetRenewalIntervals_RejectsATooWideOrOpenRange_WithoutReading()
    {
        var tooWide = await CreateController().GetRenewalIntervals(ChangesTo.AddDays(-(V4ReadLimits.MaxDateSpanDays + 1)), ChangesTo);
        var noStart = await CreateController().GetRenewalIntervals(null, ChangesTo);
        var noEnd = await CreateController().GetRenewalIntervals(ChangesFrom, null);

        foreach (var refused in new[] { tooWide, noStart, noEnd })
            refused.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.VerifyNoOtherCalls();
    }
}
