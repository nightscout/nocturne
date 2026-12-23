using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Glucose;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.API.Tests.Controllers.V4.Base;
using Xunit;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class SensorGlucoseControllerTests
{
    private readonly Mock<ISensorGlucoseRepository> _repoMock = new();
    private readonly Mock<IGlucoseProcessingResolver> _glucoseResolverMock = new();
    private readonly Mock<IPatientDeviceRepository> _patientDevicesMock = new();
    private readonly Mock<IPatientDeviceStamper> _deviceStamperMock = new();

    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time =
        new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    private SensorGlucoseController CreateController(IQueryCollection? query = null)
    {
        var controller = new SensorGlucoseController(
            _repoMock.Object,
            _glucoseResolverMock.Object,
            _patientDevicesMock.Object,
            _deviceStamperMock.Object,
            _time);

        var httpContext = new DefaultHttpContext();
        if (query is not null)
            httpContext.Request.Query = query;

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return controller;
    }

    [Fact]
    public async Task Create_Returns201_WhenSuccessful()
    {
        // Arrange
        var input = new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 120
        };

        var created = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = input.Timestamp.UtcDateTime,
            Mgdl = 120
        };

        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created);

        _repoMock.As<IV4Repository<SensorGlucose>>()
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created);

        var controller = CreateController();

        // Act
        var result = await controller.Create(input);

        // Assert
        var createdResult = result.Result.Should().BeOfType<CreatedAtActionResult>().Subject;
        createdResult.StatusCode.Should().Be(StatusCodes.Status201Created);
        createdResult.Value.Should().Be(created);
    }

    [Fact]
    public async Task Create_PassesTheQualityAndSensorStatusToTheRepository()
    {
        SensorGlucose? stored = null;
        _repoMock.As<IV4Repository<SensorGlucose>>()
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<SensorGlucose, WriteOrigin, CancellationToken>((model, _, _) => stored = model)
            .ReturnsAsync((SensorGlucose model, WriteOrigin _, CancellationToken _) => model);
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<SensorGlucose, WriteOrigin, CancellationToken>((model, _, _) => stored = model)
            .ReturnsAsync((SensorGlucose model, WriteOrigin _, CancellationToken _) => model);

        await CreateController().Create(new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 76,
            Quality = SensorGlucoseQuality.Invalid,
            SensorStatus = "G7:Errors/info2",
        });

        stored!.Quality.Should().Be(SensorGlucoseQuality.Invalid);
        stored.SensorStatus.Should().Be("G7:Errors/info2");
    }

    [Fact]
    public async Task CreateBulk_Returns201_WithCreatedReadings()
    {
        // Arrange
        var requests = new[]
        {
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120 },
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow().AddMinutes(-5), Mgdl = 115 },
        };
        var created = new[]
        {
            new SensorGlucose { Id = Guid.NewGuid(), Timestamp = requests[0].Timestamp.UtcDateTime, Mgdl = 120 },
            new SensorGlucose { Id = Guid.NewGuid(), Timestamp = requests[1].Timestamp.UtcDateTime, Mgdl = 115 },
        };

        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. created]);

        var controller = CreateController();

        // Act
        var result = await controller.CreateBulk(requests);

        // Assert
        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status201Created);
        objectResult.Value.Should().BeEquivalentTo(created);
    }

    [Fact]
    public async Task Update_Returns200_WithUpdatedReading()
    {
        // Arrange
        var id = Guid.NewGuid();
        var input = new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 95 };
        var existing = new SensorGlucose { Id = id, Timestamp = input.Timestamp.UtcDateTime, Mgdl = 120 };
        var updated = new SensorGlucose { Id = id, Timestamp = input.Timestamp.UtcDateTime, Mgdl = 95 };

        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

        var controller = CreateController();

        // Act
        var result = await controller.Update(id, input);

        // Assert
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        okResult.Value.Should().Be(updated);
    }

    private static readonly DateTimeOffset FarFuture = new(2161, 2, 18, 20, 30, 31, TimeSpan.Zero);

    [Fact]
    public async Task Create_Returns400_ForAReadingDatedPastTheMargin_AndWritesNothing()
    {
        var result = await CreateController().Create(new UpsertSensorGlucoseRequest { Timestamp = FarFuture, Mgdl = 400 });

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(FutureDatedReadings.Message);
        _repoMock.As<IV4Repository<SensorGlucose>>().Verify(
            r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_Returns400_ForAReadingMovedPastTheMargin_AndWritesNothing()
    {
        var id = Guid.NewGuid();
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Id = id, Timestamp = _time.GetUtcNow().UtcDateTime, Mgdl = 120 });

        var result = await CreateController().Update(id, new UpsertSensorGlucoseRequest { Timestamp = FarFuture, Mgdl = 400 });

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.Verify(
            r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateBulk_Returns400_NamingTheReadingDatedPastTheMargin_AndWritesNothing()
    {
        var result = await CreateController().CreateBulk(
        [
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120 },
            new UpsertSensorGlucoseRequest { Timestamp = FarFuture, Mgdl = 400 },
        ]);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Contain("index 1");
        _repoMock.Verify(
            r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_StampsWithCgmCategory_AndPersistsAttribution()
    {
        var deviceId = Guid.NewGuid();
        var input = new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120 };

        // Stamper attributes the model in place before it reaches the repository.
        _deviceStamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<IDeviceAttributed>, IReadOnlyList<DeviceCategory>, string?, CancellationToken>(
                (records, _, _, _) => records[0].PatientDeviceId = deviceId)
            .Returns(Task.CompletedTask);

        SensorGlucose? persisted = null;
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<SensorGlucose, WriteOrigin, CancellationToken>((m, _, _) => persisted = m)
            .ReturnsAsync((SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        var controller = CreateController();

        await controller.Create(input);

        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.Is<IReadOnlyList<DeviceCategory>>(c => c.Contains(DeviceCategory.CGM)),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        persisted.Should().NotBeNull();
        persisted!.PatientDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task CreateBulk_StampsWithCgmCategory_AndPersistsAttribution()
    {
        var deviceId = Guid.NewGuid();
        var requests = new[]
        {
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120 },
        };

        _deviceStamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<IDeviceAttributed>, IReadOnlyList<DeviceCategory>, string?, CancellationToken>(
                (records, _, _, _) => records[0].PatientDeviceId = deviceId)
            .Returns(Task.CompletedTask);

        IEnumerable<SensorGlucose>? persisted = null;
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, WriteOrigin, CancellationToken>((m, _, _) => persisted = m.ToList())
            .ReturnsAsync((IEnumerable<SensorGlucose> m, WriteOrigin _, CancellationToken _) => [.. m]);

        var controller = CreateController();

        await controller.CreateBulk(requests);

        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.Is<IReadOnlyList<DeviceCategory>>(c => c.Contains(DeviceCategory.CGM)),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        persisted.Should().NotBeNull();
        persisted!.Single().PatientDeviceId.Should().Be(deviceId);
    }

    private void SetupRegisteredDevice(Guid patientDeviceId) =>
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(patientDeviceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientDevice { Id = patientDeviceId, DeviceCategory = DeviceCategory.CGM });

    private void VerifyStamperNeverRan() =>
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.IsAny<IReadOnlyList<DeviceCategory>>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task Create_PersistsExplicitPatientDeviceId_WithoutStamping()
    {
        var patientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(patientDeviceId);
        SensorGlucose? persisted = null;
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<SensorGlucose, WriteOrigin, CancellationToken>((m, _, _) => persisted = m)
            .ReturnsAsync((SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        var result = await CreateController().Create(new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 120,
            PatientDeviceId = patientDeviceId,
        });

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

        var result = await CreateController().Create(new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 120,
            PatientDeviceId = Guid.NewGuid(),
        });

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.Verify(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        SensorGlucose? persisted = null;
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<SensorGlucose, WriteOrigin, CancellationToken>((m, _, _) => persisted = m)
            .ReturnsAsync((SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        var result = await CreateController().Create(new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 120,
            PatientDeviceId = Guid.Empty,
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        persisted.Should().NotBeNull();
        persisted!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    [Theory]
    [InlineData(SensorGlucoseQuality.Valid, "G7:ok")]
    [InlineData(null, null)]
    public async Task Update_WritesTheQualityAndSensorStatusAsSent_AndDropsAKeptUploadTheyReplace(
        SensorGlucoseQuality? quality, string? status)
    {
        var id = Guid.NewGuid();
        SensorGlucose? updated = null;
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose
            {
                Id = id,
                Timestamp = _time.GetUtcNow().UtcDateTime,
                Mgdl = 76,
                Quality = SensorGlucoseQuality.Invalid,
                SensorStatus = "G7:Errors",
                AdditionalProperties = new() { ["quality"] = "invalid", ["units"] = "mg/dl" },
            });
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, SensorGlucose, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        await CreateController().Update(id, new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 76,
            Quality = quality,
            SensorStatus = status,
        });

        updated!.Quality.Should().Be(quality);
        updated.SensorStatus.Should().Be(status);
        updated.AdditionalProperties.Should().BeEquivalentTo(new Dictionary<string, object?> { ["units"] = "mg/dl" });
    }

    [Fact]
    public async Task Update_PreservesAttribution_AndStamps_WhenRequestOmitsPatientDeviceId()
    {
        var id = Guid.NewGuid();
        var existingDeviceId = Guid.NewGuid();
        SensorGlucose? updated = null;
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Id = id, Timestamp = _time.GetUtcNow().UtcDateTime, Mgdl = 120, PatientDeviceId = existingDeviceId });
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, SensorGlucose, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        await CreateController().Update(id, new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 95 });

        updated.Should().NotBeNull();
        updated!.PatientDeviceId.Should().Be(existingDeviceId);
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.IsAny<IReadOnlyList<DeviceCategory>>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_RelinksAttribution_WhenRequestCarriesPatientDeviceId()
    {
        var id = Guid.NewGuid();
        var newPatientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(newPatientDeviceId);
        SensorGlucose? updated = null;
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Id = id, Timestamp = _time.GetUtcNow().UtcDateTime, Mgdl = 120, PatientDeviceId = Guid.NewGuid() });
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, SensorGlucose, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        await CreateController().Update(id, new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 95,
            PatientDeviceId = newPatientDeviceId,
        });

        updated.Should().NotBeNull();
        updated!.PatientDeviceId.Should().Be(newPatientDeviceId);
    }

    [Fact]
    public async Task Update_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        var id = Guid.NewGuid();
        SensorGlucose? updated = null;
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Id = id, Timestamp = _time.GetUtcNow().UtcDateTime, Mgdl = 120, PatientDeviceId = Guid.NewGuid() });
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, SensorGlucose, WriteOrigin, CancellationToken>((_, m, _, _) => updated = m)
            .ReturnsAsync((Guid _, SensorGlucose m, WriteOrigin _, CancellationToken _) => m);

        var result = await CreateController().Update(id, new UpsertSensorGlucoseRequest
        {
            Timestamp = _time.GetUtcNow(),
            Mgdl = 95,
            PatientDeviceId = Guid.Empty,
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        updated.Should().NotBeNull();
        updated!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    [Fact]
    public async Task CreateBulk_StampsOnlyTheReadingsThatDidNotClearAttribution()
    {
        var stamped = Guid.NewGuid();
        var requests = new[]
        {
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120, PatientDeviceId = Guid.Empty },
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow().AddMinutes(-5), Mgdl = 115 },
        };

        _deviceStamperMock
            .Setup(s => s.StampAsync(
                It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
                It.IsAny<IReadOnlyList<DeviceCategory>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<IDeviceAttributed>, IReadOnlyList<DeviceCategory>, string?, CancellationToken>(
                (records, _, _, _) =>
                {
                    foreach (var record in records)
                        record.PatientDeviceId = stamped;
                })
            .Returns(Task.CompletedTask);

        IEnumerable<SensorGlucose>? persisted = null;
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, WriteOrigin, CancellationToken>((m, _, _) => persisted = m.ToList())
            .ReturnsAsync((IEnumerable<SensorGlucose> m, WriteOrigin _, CancellationToken _) => [.. m]);

        await CreateController().CreateBulk(requests);

        persisted.Should().NotBeNull();
        persisted!.Should().SatisfyRespectively(
            cleared => cleared.PatientDeviceId.Should().Be(PatientDeviceIds.None),
            attributed => attributed.PatientDeviceId.Should().Be(stamped));
    }

    [Fact]
    public async Task CreateBulk_CarriesTheSyncKeyTheRepositoryUpsertsOn()
    {
        var requests = new[]
        {
            new UpsertSensorGlucoseRequest
            {
                Timestamp = _time.GetUtcNow(), Mgdl = 120, DataSource = "xdrip", SyncIdentifier = "sg-1",
            },
        };
        IEnumerable<SensorGlucose>? persisted = null;
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, WriteOrigin, CancellationToken>((m, _, _) => persisted = m.ToList())
            .ReturnsAsync((IEnumerable<SensorGlucose> m, WriteOrigin _, CancellationToken _) => [.. m]);

        await CreateController().CreateBulk(requests);

        persisted.Should().ContainSingle().Which.Should().Match<SensorGlucose>(
            m => m.DataSource == "xdrip" && m.SyncIdentifier == "sg-1");
    }

    [Fact]
    public async Task CreateBulk_Returns400_WhenASyncIdentifierHasNoDataSource()
    {
        var requests = new[]
        {
            new UpsertSensorGlucoseRequest { Timestamp = _time.GetUtcNow(), Mgdl = 120, SyncIdentifier = "sg-1" },
        };

        var result = await RegisteredValidators.On(CreateController()).CreateBulk(requests);

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        objectResult.Value.Should().BeOfType<ProblemDetails>().Which.Detail
            .Should().Be("Sensor glucose at index 0 is invalid: DataSource: DataSource is required when SyncIdentifier is supplied.");
        _repoMock.Verify(
            r => r.BulkCreateAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetAll_FullPageWithoutIncludeTotal_LeavesTotalNullWithoutCounting()
    {
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>()))
            .ReturnsAsync([new SensorGlucose()]);

        var result = await CreateController().GetAll(from: null, to: null, limit: 1);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<SensorGlucose>>().Subject;
        response.Pagination.Total.Should().BeNull();
        _repoMock.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task GetAll_CountsWithTheFiltersTheDataQueryUses()
    {
        var patientDeviceId = Guid.NewGuid();
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>()))
            .ReturnsAsync([new SensorGlucose()]);
        _repoMock
            .Setup(r => r.CountAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(9);
        var query = new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["patientDeviceId"] = patientDeviceId.ToString(),
        });

        var result = await CreateController(query).GetAll(
            from: null, to: null, device: "g7", source: "dexcom", includeTotal: true);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<SensorGlucose>>().Subject;
        response.Pagination.Total.Should().Be(9);
        _repoMock.Verify(r => r.CountAsync(
            null, null, "g7", "dexcom", patientDeviceId, GlucoseStreams.All, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTrusted_WithNoTo_LeavesOutAReadingDatedHoursAhead_AndKeepsOneInsideTheSkew()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var stored = new[]
        {
            new SensorGlucose { Mgdl = 300, Timestamp = now.AddHours(3) },
            new SensorGlucose { Mgdl = 110, Timestamp = now.AddMinutes(4) },
            new SensorGlucose { Mgdl = 100, Timestamp = now.AddMinutes(-5) },
        };
        _repoMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, int _, int _, bool _, CancellationToken _, string? _, GlucoseStreams _) =>
                stored.Where(r => r.Timestamp <= to).ToList());

        var result = await CreateController().GetTrusted(from: null, to: null);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<SensorGlucose>>().Subject;
        response.Data.Select(r => r.Mgdl).Should().Equal(110, 100);
    }

    [Fact]
    public async Task GetTrusted_WithAToNamingTheReadingsTime_ReturnsIt()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var ahead = new SensorGlucose { Mgdl = 300, Timestamp = now.AddHours(3) };
        var to = now.AddHours(4);
        _repoMock
            .Setup(r => r.GetTrustedAsync(It.IsAny<DateTime?>(), to, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([ahead]);

        var result = await CreateController().GetTrusted(from: null, to: to);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<SensorGlucose>>().Subject;
        response.Data.Should().ContainSingle().Which.Should().BeSameAs(ahead);
    }

    [Fact]
    public async Task GetTrusted_ReadsAndCountsOnlyTheTrustedReadings()
    {
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var bound = _time.GetUtcNow().UtcDateTime.AddMinutes(5);
        _repoMock
            .Setup(r => r.GetTrustedAsync(from, bound, 50, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Mgdl = 120 }]);
        _repoMock.Setup(r => r.CountTrustedAsync(from, bound, It.IsAny<CancellationToken>())).ReturnsAsync(7);

        var result = await CreateController().GetTrusted(from, to: null, limit: 50, includeTotal: true);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<SensorGlucose>>().Subject;
        response.Data.Select(r => r.Mgdl).Should().Equal(120);
        response.Pagination.Total.Should().Be(7);
        _repoMock.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
            It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()), Times.Never);
    }
}
