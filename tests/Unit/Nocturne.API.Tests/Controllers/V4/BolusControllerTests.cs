using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Tests.TestDoubles;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Filters;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Core.Contracts.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class BolusControllerTests
{
    private readonly Mock<IBolusRepository> _repoMock = new();
    private readonly Mock<IPatientInsulinRepository> _insulinRepoMock = new();
    private readonly Mock<IPatientDeviceRepository> _patientDevicesMock = new();
    private readonly Mock<IPatientDeviceStamper> _deviceStamperMock = new();

    private BolusController CreateController()
    {
        var controller = new BolusController(
            _repoMock.Object,
            _insulinRepoMock.Object,
            _patientDevicesMock.Object,
            _deviceStamperMock.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        return controller;
    }

    private void SetupCreatePassthrough(Action<Bolus> onCreate)
    {
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Bolus, WriteOrigin, CancellationToken>((b, _, _) => onCreate(b))
            .ReturnsAsync((Bolus b, WriteOrigin origin, CancellationToken _) => b);
    }

    [Fact]
    public async Task Create_PassesThroughCorrelationId()
    {
        var cid = Guid.NewGuid();
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var controller = CreateController();
        var request = new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            CorrelationId = cid,
        };

        await controller.Create(request);

        captured.Should().NotBeNull();
        captured!.CorrelationId.Should().Be(cid);
    }

    [Fact]
    public async Task Update_RequestCorrelationIdWins_WhenSupplied()
    {
        var existingCid = Guid.NewGuid();
        var requestCid = Guid.NewGuid();
        var id = Guid.NewGuid();
        var existing = new Bolus
        {
            Id = id,
            Timestamp = DateTime.UtcNow,
            Insulin = 2.0,
            CorrelationId = existingCid,
        };
        Bolus? captured = null;

        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Bolus, WriteOrigin, CancellationToken>((_, b, _, _) => captured = b)
            .ReturnsAsync((Guid _, Bolus b, WriteOrigin origin, CancellationToken _) => b);

        var controller = CreateController();
        var request = new UpdateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 3.0,
            CorrelationId = requestCid,
        };

        await controller.Update(id, request);

        captured.Should().NotBeNull();
        captured!.CorrelationId.Should().Be(requestCid);
    }

    [Theory]
    [InlineData(BolusKind.Algorithm, false, BolusKind.Manual)]
    [InlineData(BolusKind.Algorithm, true, BolusKind.Algorithm)]
    [InlineData(BolusKind.Algorithm, null, BolusKind.Algorithm)]
    [InlineData(BolusKind.Manual, true, BolusKind.Algorithm)]
    [InlineData(BolusKind.Manual, false, BolusKind.Manual)]
    [InlineData(BolusKind.Manual, null, BolusKind.Manual)]
    public async Task Update_StoresWhetherTheBolusIsAutomatic_AndKeepsItWhenTheRequestLeavesItOut(
        BolusKind stored, bool? requested, BolusKind expected)
    {
        var id = Guid.NewGuid();
        Bolus? captured = null;
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Bolus { Id = id, Timestamp = DateTime.UtcNow, Insulin = 2.0, Kind = stored });
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Bolus, WriteOrigin, CancellationToken>((_, b, _, _) => captured = b)
            .ReturnsAsync((Guid _, Bolus b, WriteOrigin _, CancellationToken _) => b);

        await CreateController().Update(id, new UpdateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 2.0,
            Automatic = requested,
        });

        captured!.Kind.Should().Be(expected);
        captured.Automatic.Should().Be(expected == BolusKind.Algorithm);
    }

    [Fact]
    public async Task Create_WithoutCorrelationId_ServerMintsNonEmptyGuid()
    {
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var controller = CreateController();
        var request = new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            // CorrelationId intentionally omitted
        };

        await controller.Create(request);

        captured.Should().NotBeNull();
        captured!.CorrelationId.Should().NotBeNull().And.NotBe(Guid.Empty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_WithoutCorrelationId_NamesNoGroup_WhenItsSyncKeyIsStored(bool bulk)
    {
        List<Bolus> written = [];
        SetupCreatePassthrough(written.Add);
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<Bolus> models, WriteOrigin _, CancellationToken _) => written.AddRange(models))
            .ReturnsAsync([]);
        _repoMock
            .Setup(r => r.OfStoredGroupsAsync(It.IsAny<IReadOnlyCollection<Bolus>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Bolus> models, CancellationToken _) =>
                models.Where(m => m.SyncIdentifier == "stored"));
        var named = Guid.NewGuid();
        CreateBolusRequest Request(string key, Guid? group = null) => new()
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5,
            DataSource = "app",
            SyncIdentifier = key,
            CorrelationId = group,
        };
        CreateBolusRequest[] requests = [Request("stored"), Request("new"), Request("stored", named)];

        var controller = CreateController();
        if (bulk)
            await controller.CreateBulk(requests);
        else
            foreach (var request in requests)
                await controller.Create(request);

        written.Should().HaveCount(3);
        written[0].CorrelationId.Should().BeNull("the stored bolus keeps its group");
        written[1].CorrelationId.Should().NotBeNull().And.NotBe(Guid.Empty);
        written[2].CorrelationId.Should().Be(named);
    }

    [Fact]
    public async Task Update_PreservesExistingCorrelationId_WhenRequestOmits()
    {
        var existingCid = Guid.NewGuid();
        var id = Guid.NewGuid();
        var existing = new Bolus
        {
            Id = id,
            Timestamp = DateTime.UtcNow,
            Insulin = 2.0,
            CorrelationId = existingCid,
        };
        Bolus? captured = null;

        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Bolus, WriteOrigin, CancellationToken>((_, b, _, _) => captured = b)
            .ReturnsAsync((Guid _, Bolus b, WriteOrigin origin, CancellationToken _) => b);

        var controller = CreateController();
        var request = new UpdateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 3.0,
            // CorrelationId intentionally omitted
        };

        await controller.Update(id, request);

        captured.Should().NotBeNull();
        captured!.CorrelationId.Should().Be(existingCid);
    }

    [Fact]
    public async Task Update_KeepsAnAutomaticBolusAutomatic_WhenRequestOmits()
    {
        var existing = new Bolus { Id = Guid.NewGuid(), Timestamp = DateTime.UtcNow, Insulin = 0.2, Kind = BolusKind.Algorithm };
        _repoMock.Setup(r => r.GetByIdAsync(existing.Id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _repoMock
            .Setup(r => r.UpdateAsync(existing.Id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Bolus b, WriteOrigin _, CancellationToken _) => b);

        var result = await CreateController().Update(
            existing.Id, new UpdateBolusRequest { Timestamp = DateTimeOffset.UtcNow, Insulin = 0.3 });

        var updated = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Bolus>().Subject;
        updated.Insulin.Should().Be(0.3);
        updated.Kind.Should().Be(BolusKind.Algorithm);
        updated.Automatic.Should().BeTrue();
    }

    [Fact]
    public async Task Update_PreservesExistingPatientDeviceId()
    {
        var patientDeviceId = Guid.NewGuid();
        var id = Guid.NewGuid();
        Bolus? captured = null;

        SetupExisting(id, patientDeviceId);
        CaptureUpdate(id, b => captured = b);

        await CreateController().Update(id, new UpdateBolusRequest { Timestamp = DateTimeOffset.UtcNow, Insulin = 3.0 });

        captured.Should().NotBeNull();
        captured!.PatientDeviceId.Should().Be(patientDeviceId);
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.IsAny<IReadOnlyList<DeviceCategory>>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_StampsWithInsulinDeliveryCategories_WhenRequestOmitsPatientDeviceId()
    {
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        await CreateController().Create(new CreateBolusRequest { Timestamp = DateTimeOffset.UtcNow, Insulin = 5.0 });

        captured.Should().NotBeNull();
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.Is<IReadOnlyList<DeviceCategory>>(c => c.Contains(DeviceCategory.InsulinPump) && c.Contains(DeviceCategory.SmartPen)),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_PersistsExplicitPatientDeviceId_WithoutStamping()
    {
        var patientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(patientDeviceId);
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var result = await CreateController().Create(new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            PatientDeviceId = patientDeviceId,
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        captured.Should().NotBeNull();
        captured!.PatientDeviceId.Should().Be(patientDeviceId);
    }

    [Fact]
    public async Task Create_Returns400_WhenPatientDeviceIdDoesNotResolve()
    {
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice?)null);

        var result = await CreateController().Create(new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            PatientDeviceId = Guid.NewGuid(),
        });

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _repoMock.Verify(r => r.CreateAsync(It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var result = await CreateController().Create(new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            PatientDeviceId = Guid.Empty,
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        captured.Should().NotBeNull();
        captured!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    [Fact]
    public async Task Update_RelinksAttribution_WhenRequestCarriesPatientDeviceId()
    {
        var id = Guid.NewGuid();
        var newPatientDeviceId = Guid.NewGuid();
        SetupRegisteredDevice(newPatientDeviceId);
        Bolus? captured = null;

        SetupExisting(id, Guid.NewGuid());
        CaptureUpdate(id, b => captured = b);

        await CreateController().Update(id, new UpdateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 3.0,
            PatientDeviceId = newPatientDeviceId,
        });

        captured.Should().NotBeNull();
        captured!.PatientDeviceId.Should().Be(newPatientDeviceId);
    }

    [Fact]
    public async Task Update_ClearsAttribution_AndSkipsStamping_WhenRequestSendsTheClearSentinel()
    {
        var id = Guid.NewGuid();
        Bolus? captured = null;

        SetupExisting(id, Guid.NewGuid());
        CaptureUpdate(id, b => captured = b);

        var result = await CreateController().Update(id, new UpdateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 3.0,
            PatientDeviceId = Guid.Empty,
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        captured.Should().NotBeNull();
        captured!.PatientDeviceId.Should().Be(PatientDeviceIds.None);
        VerifyStamperNeverRan();
    }

    [Fact]
    public async Task CreateBulk_StampsOnlyTheBolusesThatDidNotClearAttribution()
    {
        var stamped = Guid.NewGuid();
        var requests = new[]
        {
            new CreateBolusRequest { Timestamp = DateTimeOffset.UtcNow, Insulin = 5.0, PatientDeviceId = Guid.Empty },
            new CreateBolusRequest { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5), Insulin = 2.0 },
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

        IEnumerable<Bolus>? persisted = null;
        _repoMock
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Bolus>, WriteOrigin, CancellationToken>((b, _, _) => persisted = b.ToList())
            .ReturnsAsync((IEnumerable<Bolus> b, WriteOrigin _, CancellationToken _) => [.. b]);

        await CreateController().CreateBulk(requests);

        persisted.Should().NotBeNull();
        persisted!.Should().SatisfyRespectively(
            cleared => cleared.PatientDeviceId.Should().Be(PatientDeviceIds.None),
            attributed => attributed.PatientDeviceId.Should().Be(stamped));
    }

    private void SetupExisting(Guid id, Guid? patientDeviceId) =>
        _repoMock
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Bolus { Id = id, Timestamp = DateTime.UtcNow, Insulin = 2.0, PatientDeviceId = patientDeviceId });

    private void CaptureUpdate(Guid id, Action<Bolus> onUpdate) =>
        _repoMock
            .Setup(r => r.UpdateAsync(id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Bolus, WriteOrigin, CancellationToken>((_, b, _, _) => onUpdate(b))
            .ReturnsAsync((Guid _, Bolus b, WriteOrigin _, CancellationToken _) => b);

    private void SetupRegisteredDevice(Guid patientDeviceId) =>
        _patientDevicesMock
            .Setup(p => p.GetByIdAsync(patientDeviceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientDevice { Id = patientDeviceId, DeviceCategory = DeviceCategory.InsulinPump });

    private void VerifyStamperNeverRan() =>
        _deviceStamperMock.Verify(s => s.StampAsync(
            It.IsAny<IReadOnlyList<IDeviceAttributed>>(),
            It.IsAny<IReadOnlyList<DeviceCategory>>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

    [Theory]
    [InlineData(BolusType.Dual, null, 1.5, 1.5)]
    [InlineData(BolusType.Dual, 2d, 1.5, 1.5)]
    [InlineData(BolusType.Dual, 2d, null, 2d)]
    [InlineData(BolusType.Dual, null, null, null)]
    [InlineData(BolusType.Square, null, 1.5, null)]
    [InlineData(BolusType.Normal, null, 1.5, null)]
    [InlineData(null, null, 1.5, null)]
    public async Task Update_takes_the_part_given_at_once_of_a_dual_bolus_and_keeps_the_stored_one_when_it_is_left_out(
        BolusType? type, double? stored, double? sent, double? expected)
    {
        var id = Guid.NewGuid();
        var before = new Bolus { Id = id, Timestamp = new DateTime(2026, 10, 27, 7, 30, 0, DateTimeKind.Utc), Insulin = 4, BolusType = type, ImmediateInsulin = stored };
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(before);
        Bolus? after = null;
        CaptureUpdate(id, b => after = b);

        await CreateController().Update(id, new UpdateBolusRequest { Timestamp = before.Timestamp, Insulin = 4, Duration = 60, ImmediateInsulin = sent });

        after!.ImmediateInsulin.Should().Be(expected);
        after.BolusType.Should().Be(type);
    }

    private static readonly Guid LinkedInsulin = Guid.Parse("0192f0e4-0000-7000-8000-000000000001");

    private static TreatmentInsulinContext StoredCurve(Guid insulinId) => new()
    {
        PatientInsulinId = insulinId,
        InsulinName = "Fiasp",
        Dia = 7,
        Peak = 45,
        Curve = "ultra-rapid",
        Concentration = 100,
    };

    /// <summary>Updates a bolus stored with <paramref name="stored"/>, changing only its unabsorbed insulin.</summary>
    private Task<(Bolus Before, Bolus After)> EditUnabsorbed(TreatmentInsulinContext? stored, Guid? sentInsulin) =>
        EditUnabsorbed(stored, sentInsulin, storedType: "Fiasp", sentType: "Fiasp");

    private async Task<(Bolus Before, Bolus After)> EditUnabsorbed(
        TreatmentInsulinContext? stored, Guid? sentInsulin, string? storedType, string? sentType)
    {
        var id = Guid.NewGuid();
        var before = new Bolus
        {
            Id = id,
            Timestamp = new DateTime(2026, 10, 27, 7, 30, 0, DateTimeKind.Utc),
            Insulin = 4,
            InsulinType = storedType,
            InsulinContext = stored,
        };
        _repoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(before);
        Bolus? after = null;
        CaptureUpdate(id, b => after = b);

        await CreateController().Update(id, new UpdateBolusRequest
        {
            Timestamp = before.Timestamp,
            Insulin = before.Insulin,
            InsulinType = sentType,
            PatientInsulinId = sentInsulin,
            Unabsorbed = 1.5,
        });

        after.Should().NotBeNull();
        after!.Unabsorbed.Should().Be(1.5);
        return (before, after);
    }

    private void SetupInsulin(Guid id, string name, double dia, int peak) =>
        _insulinRepoMock.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientInsulin { Id = id, Name = name, Dia = dia, Peak = peak });

    private static double IobTwoHoursAfter(Bolus bolus)
    {
        var profile = new TherapySnapshot(
            dia: 3.0, carbsPerHour: 30.0, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
            sensitivityEntries: null, carbRatioEntries: null);
        return new IobCalculator(null!, null!, null!, null!, null!, null!)
            .CalcBolus(bolus, profile, bolus.Mills + 2 * 60 * 60 * 1000)!.IobContrib;
    }

    [Fact]
    public async Task Update_NamingTheStoredInsulin_KeepsTheStoredCurveAndTheIob_WhenTheInsulinWasChangedSince()
    {
        SetupInsulin(LinkedInsulin, "Renamed", dia: 4, peak: 75);

        var (before, after) = await EditUnabsorbed(StoredCurve(LinkedInsulin), LinkedInsulin);

        after.InsulinContext.Should().Be(StoredCurve(LinkedInsulin));
        after.InsulinType.Should().Be("Fiasp");
        IobTwoHoursAfter(after).Should().Be(IobTwoHoursAfter(before));
        IobTwoHoursAfter(new Bolus { Timestamp = before.Timestamp, Insulin = before.Insulin })
            .Should().NotBe(IobTwoHoursAfter(before), "a lost curve has to show in the insulin on board");
    }

    [Theory]
    [InlineData("0192f0e4-0000-7000-8000-000000000001")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Update_NamingTheStoredInsulin_KeepsTheStoredCurveAndTheIob_WhenNoInsulinHasThatId(string insulinId)
    {
        var stored = StoredCurve(Guid.Parse(insulinId));

        var (before, after) = await EditUnabsorbed(stored, stored.PatientInsulinId);

        after.InsulinContext.Should().Be(stored);
        IobTwoHoursAfter(after).Should().Be(IobTwoHoursAfter(before));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("0192f0e4-0000-7000-8000-000000000002")]
    public async Task Update_SendingTheIdOfNoInsulin_KeepsTheStoredCurveAndName(string sent)
    {
        var (_, after) = await EditUnabsorbed(
            StoredCurve(LinkedInsulin), Guid.Parse(sent), storedType: "Fiasp", sentType: "Humalog");

        after.InsulinContext.Should().Be(StoredCurve(LinkedInsulin));
        after.InsulinType.Should().Be("Fiasp");
    }

    [Theory]
    [InlineData("Fiasp", "Fiasp", null, "Fiasp")]
    [InlineData("Fiasp", "Fiasp", "Humalog", "Fiasp")]
    [InlineData("NovoRapid", "Fiasp", "Fiasp", "Fiasp")]
    [InlineData("NovoRapid", "Fiasp", null, "NovoRapid")]
    [InlineData("fiasp", "fiasp", "Fiasp ", "Fiasp")]
    [InlineData(null, "Fiasp", null, "Fiasp")]
    [InlineData("Unknown", "Unknown", "Humalog", "Humalog")]
    [InlineData(null, "", "Humalog", "Humalog")]
    [InlineData(null, "Unknown", null, null)]
    public async Task Update_NamingTheStoredInsulin_KeepsItsName_AndTakesOneOnlyWhenItHasNone(
        string? storedType, string snapshotName, string? sentType, string? expected)
    {
        var stored = StoredCurve(Guid.Empty) with { InsulinName = snapshotName };

        var (_, after) = await EditUnabsorbed(stored, Guid.Empty, storedType, sentType);

        after.InsulinContext.Should().Be(stored);
        after.InsulinType.Should().Be(expected);
    }

    [Fact]
    public async Task Update_NamingAnotherInsulin_TakesANewSnapshot()
    {
        var other = Guid.NewGuid();
        SetupInsulin(other, "Humalog", dia: 5, peak: 75);

        var (_, after) = await EditUnabsorbed(StoredCurve(LinkedInsulin), other);

        after.InsulinContext!.PatientInsulinId.Should().Be(other);
        after.InsulinContext.Dia.Should().Be(5);
        after.InsulinType.Should().Be("Humalog");
    }

    [Fact]
    public async Task Update_WithoutAnInsulin_ClearsTheStoredCurve()
    {
        var (_, after) = await EditUnabsorbed(StoredCurve(LinkedInsulin), sentInsulin: null);

        after.InsulinContext.Should().BeNull();
    }

    [Fact]
    public async Task Update_SendingTheEmptyInsulinId_StoresNoCurve_WhenTheBolusHasNone()
    {
        var (_, after) = await EditUnabsorbed(stored: null, Guid.Empty);

        after.InsulinContext.Should().BeNull();
    }

    [Fact]
    public async Task Create_WithPatientInsulinId_EnrichesInsulinContext()
    {
        var insulinId = Guid.NewGuid();
        var insulin = new PatientInsulin
        {
            Id = insulinId,
            Name = "Fiasp",
            Dia = 3.5,
            Peak = 55,
            Curve = "ultra-rapid",
            Concentration = 100,
        };

        _insulinRepoMock.Setup(r => r.GetByIdAsync(insulinId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(insulin);

        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var controller = CreateController();
        var request = new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            InsulinType = "whatever",
            PatientInsulinId = insulinId,
        };

        await controller.Create(request);

        captured.Should().NotBeNull();
        captured!.InsulinContext.Should().NotBeNull();
        captured.InsulinContext!.PatientInsulinId.Should().Be(insulinId);
        captured.InsulinContext.InsulinName.Should().Be("Fiasp");
        captured.InsulinContext.Dia.Should().Be(3.5);
        captured.InsulinType.Should().Be("Fiasp"); // server overwrites
    }

    [Fact]
    public async Task Create_WithInvalidPatientInsulinId_LeavesContextNull()
    {
        var badId = Guid.NewGuid();
        _insulinRepoMock.Setup(r => r.GetByIdAsync(badId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin?)null);

        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var controller = CreateController();
        var request = new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            InsulinType = "Humalog",
            PatientInsulinId = badId,
        };

        await controller.Create(request);

        captured.Should().NotBeNull();
        captured!.InsulinContext.Should().BeNull();
        captured.InsulinType.Should().Be("Humalog"); // preserved since ID didn't resolve
    }

    [Fact]
    public async Task Create_WithoutPatientInsulinId_NoEnrichment()
    {
        Bolus? captured = null;
        SetupCreatePassthrough(b => captured = b);

        var controller = CreateController();
        var request = new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            InsulinType = "Manual Entry",
        };

        await controller.Create(request);

        captured.Should().NotBeNull();
        captured!.InsulinContext.Should().BeNull();
        captured.InsulinType.Should().Be("Manual Entry");
        _insulinRepoMock.Verify(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <remarks>
    /// This controller overrides <c>Create</c> without calling the CRUD base, which is why the
    /// mapping lives in the globally-registered <see cref="RecreationBlockedFilter"/> rather than
    /// in a <c>catch</c> on the base action.
    /// </remarks>
    [Fact]
    public async Task Create_WhenTheRepositoryRefusesTheWrite_RaisesTheExceptionTheFilterMapsTo409()
    {
        _repoMock
            .Setup(r => r.CreateAsync(It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException(nameof(Bolus), "sync identifier 'sync-1' from 'aaps'"));

        var controller = CreateController();
        var act = () => controller.Create(new CreateBolusRequest
        {
            Timestamp = DateTimeOffset.UtcNow,
            Insulin = 5.0,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
        });

        var blocked = (await act.Should().ThrowAsync<RecreationBlockedException>()).Which;
        var answered = RunRecreationBlockedFilter(controller, blocked);

        answered.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        answered.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("sync identifier 'sync-1'");
    }

    private static ObjectResult RunRecreationBlockedFilter(ControllerBase controller, Exception exception)
    {
        var context = new ExceptionContext(
            new ActionContext(controller.HttpContext, new RouteData(), new ActionDescriptor()),
            [])
        {
            Exception = exception,
        };

        new RecreationBlockedFilter(new EchoingProblemDetailsFactory(), Options.Create(new JsonOptions())).OnException(context);

        context.ExceptionHandled.Should().BeTrue();
        return context.Result.Should().BeOfType<ObjectResult>().Subject;
    }

    [Fact]
    public async Task GetAll_FullPageWithoutIncludeTotal_LeavesTotalNullWithoutCounting()
    {
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus()]);

        var result = await CreateController().GetAll(from: null, to: null, limit: 1);

        var response = ((OkObjectResult)result.Result!).Value.Should().BeOfType<PaginatedResponse<Bolus>>().Subject;
        response.Pagination.Total.Should().BeNull();
        _repoMock.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_copies_are_read_once_for_a_page_and_only_when_asked_for(bool asked)
    {
        var (first, second) = (new Bolus { Id = Guid.NewGuid() }, new Bolus { Id = Guid.NewGuid() });
        _repoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, second]);
        _repoMock.Setup(r => r.GetByIdAsync(first.Id, It.IsAny<CancellationToken>())).ReturnsAsync(first);

        await CreateController().GetAll(from: null, to: null, includeCopies: asked);
        await CreateController().GetById(first.Id, includeCopies: asked);
        await CreateController().GetById(Guid.NewGuid(), includeCopies: asked);

        var named = _repoMock.Invocations.Where(i => i.Method.Name == nameof(IBolusRepository.NameCopiesAsync))
            .Select(i => (IReadOnlyCollection<Bolus>)i.Arguments[0]!).ToList();
        named.Select(r => r!.Count).Should().Equal(asked ? [2, 1] : []);
    }
}
