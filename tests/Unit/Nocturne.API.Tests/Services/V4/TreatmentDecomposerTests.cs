using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Infrastructure;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

public class TreatmentDecomposerTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly Mock<IStateSpanService> _stateSpanServiceMock;
    private readonly Mock<ITreatmentFoodService> _treatmentFoodServiceMock;
    private readonly Mock<ITempBasalRepository> _tempBasalRepoMock;
    private readonly Mock<IDeviceService> _deviceServiceMock;
    private readonly Mock<IActiveProfileResolver> _activeProfileResolverMock;
    private readonly Mock<IPatientInsulinRepository> _insulinRepoMock;
    private readonly Mock<IPatientDeviceStamper> _stamperMock = new();
    private readonly Mock<IBasalRateResolver> _basalRateResolverMock = new Mock<IBasalRateResolver>().AnswersBasalRates(_ => null);
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _stateSpanServiceMock = new Mock<IStateSpanService>().AnswersBatchFormsPerSpan();
        _treatmentFoodServiceMock = new Mock<ITreatmentFoodService>();
        _tempBasalRepoMock = new Mock<ITempBasalRepository>().AnswersBatchFormsPerRecord();
        _deviceServiceMock = new Mock<IDeviceService>().AnswersBatchFormsPerRecord();
        _activeProfileResolverMock = new Mock<IActiveProfileResolver>().AnswersInsulinContexts(_ => null);
        _insulinRepoMock = new Mock<IPatientInsulinRepository>();

        // Default: DeviceService returns null (no device resolved)
        _deviceServiceMock
            .Setup(s => s.ResolveAsync(It.IsAny<V4Models.DeviceCategory>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);

        _decomposer = TreatmentDecomposerDoubles.Stored(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new AuditContext(),
            tempBasal: _tempBasalRepoMock.Object,
            stateSpans: _stateSpanServiceMock.Object,
            foods: _treatmentFoodServiceMock.Object,
            devices: _deviceServiceMock.Object,
            stamper: _stamperMock.Object,
            activeProfiles: _activeProfileResolverMock.Object,
            insulin: _insulinRepoMock.Object,
            relativeTempBasalRates: TempBasalTestDeps.Rates(_basalRateResolverMock.Object));
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    #region Meal Bolus → Bolus + CarbIntake

    [Fact]
    public async Task DecomposeAsync_MealBolus_CreatesBolusAndCarbIntakeWithSharedCorrelationId()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "meal-bolus-1",
            EventType = "Meal Bolus",
            Mills = 1700000000000,
            Insulin = 5.5,
            Carbs = 45,
            Protein = 10,
            Fat = 5,
            FoodType = "Sandwich",
            AbsorptionTime = 120,
            EnteredBy = "xDrip+",
            DataSource = "manual",
            UtcOffset = -300,
            BolusType = "normal"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CorrelationId.Should().NotBeNull();
        result.CreatedRecords.Should().HaveCount(2);
        result.UpdatedRecords.Should().BeEmpty();

        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        bolus.LegacyId.Should().Be("meal-bolus-1");
        bolus.Mills.Should().Be(1700000000000);
        bolus.Insulin.Should().Be(5.5);
        bolus.BolusType.Should().Be(V4Models.BolusType.Normal);
        bolus.Device.Should().Be("xDrip+");
        bolus.DataSource.Should().Be("manual");
        bolus.UtcOffset.Should().Be(-300);
        bolus.CorrelationId.Should().Be(result.CorrelationId);

        var carbIntake = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();
        carbIntake.LegacyId.Should().Be("meal-bolus-1");
        carbIntake.Mills.Should().Be(1700000000000);
        carbIntake.Carbs.Should().Be(45);
        carbIntake.CorrelationId.Should().Be(result.CorrelationId);

        // Both records share the same CorrelationId
        bolus.CorrelationId.Should().Be(carbIntake.CorrelationId);
    }

    /// <summary>
    /// The legacy <c>foodType</c> is preserved as the carb intake's <see cref="TreatmentFood"/>
    /// line. Create-only: those rows are also the user-editable food breakdown.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_MealWithFoodType_WritesTreatmentFoodLine()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "meal-food-1",
            EventType = "Meal Bolus",
            Mills = 1700000000000,
            Insulin = 5.0,
            Carbs = 45,
            FoodType = "Sandwich",
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var carbIntake = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();
        carbIntake.Id.Should().NotBeEmpty();

        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(
                It.Is<IReadOnlyCollection<TreatmentFood>>(lines => lines.Count(f =>
                    f.CarbIntakeId == carbIntake.Id && f.Note == "Sandwich" && f.Carbs == 45m) == 1),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecomposeAsync_SnackBolus_CreatesBolusAndCarbIntake()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "snack-bolus-1",
            EventType = "Snack Bolus",
            Mills = 1700000000000,
            Insulin = 2.0,
            Carbs = 15
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(2);
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
    }

    #endregion

    #region Correction Bolus → Bolus only

    [Fact]
    public async Task DecomposeAsync_CorrectionBolus_CreatesBolusOnly()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "correction-1",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0,
            Programmed = 3.0,
            Automatic = true,
            BolusType = "normal",
            EnteredBy = "Loop"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var bolus = result.CreatedRecords[0].Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(3.0);
        bolus.Programmed.Should().Be(3.0);
        bolus.Automatic.Should().BeTrue();
        bolus.BolusType.Should().Be(V4Models.BolusType.Normal);
        bolus.LegacyId.Should().Be("correction-1");
    }

    /// <remarks>
    /// The record the user deleted holds its legacy id, so the repository refuses the re-create. The
    /// decomposer must reach the same outcome the batch path reaches by dropping the record from its
    /// insert set: the upload succeeds carrying nothing for it.
    /// </remarks>
    [Fact]
    public async Task DecomposeAsync_WhenAUserDeletedRecordHoldsTheLegacyId_ReportsNothingAndSucceeds()
    {
        const string legacyId = "correction-blocked-1";
        var tombstoneId = SeedUserDeletedBolus(legacyId, insulin: 8.0);

        var result = await _decomposer.DecomposeOneAsync(new Treatment
        {
            Id = legacyId,
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0,
            BolusType = "normal",
        }, WriteOrigin.Live);

        result.CreatedRecords.Should().BeEmpty("the refused record is not reported as created");
        result.UpdatedRecords.Should().BeEmpty("nothing was updated either");

        var rows = await _context.Boluses.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        rows.Should().ContainSingle("the decomposition must not have inserted past the tombstone")
            .Which.Id.Should().Be(tombstoneId);
        rows[0].Insulin.Should().Be(8.0, "the tombstone row is left untouched");
    }

    private Guid SeedUserDeletedBolus(string legacyId, double insulin)
    {
        var entity = new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _context.TenantId,
            Timestamp = new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc),
            LegacyId = legacyId,
            Insulin = insulin,
            DeletedAt = new DateTime(2023, 11, 15, 0, 0, 0, DateTimeKind.Utc),
        };
        var entry = _context.Boluses.Add(entity);
        entry.Property("DeletedByUser").CurrentValue = true;
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        return entity.Id;
    }

    #endregion

    #region Carb Correction → CarbIntake only

    [Fact]
    public async Task DecomposeAsync_CarbCorrection_CreatesCarbIntakeOnly()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "carb-correction-1",
            EventType = "Carb Correction",
            Mills = 1700000000000,
            Carbs = 15,
            FoodType = "Juice"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var carbIntake = result.CreatedRecords[0].Should().BeOfType<V4Models.CarbIntake>().Subject;
        carbIntake.Carbs.Should().Be(15);
        carbIntake.LegacyId.Should().Be("carb-correction-1");
    }

    #endregion

    #region BG Check → BGCheck

    [Fact]
    public async Task DecomposeAsync_BGCheck_CreatesBGCheckWithCorrectFields()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bgcheck-1",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 120,
            GlucoseType = "Finger",
            Mgdl = 120,
            Mmol = 6.7,
            Units = "mg/dl",
            EnteredBy = "contour-next",
            UtcOffset = 60
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var bgCheck = result.CreatedRecords[0].Should().BeOfType<V4Models.BGCheck>().Subject;
        bgCheck.LegacyId.Should().Be("bgcheck-1");
        bgCheck.Mills.Should().Be(1700000000000);
        bgCheck.Glucose.Should().Be(120);
        bgCheck.GlucoseType.Should().Be(V4Models.GlucoseType.Finger);
        bgCheck.Units.Should().Be(V4Models.GlucoseUnit.MgDl);
        bgCheck.Mgdl.Should().Be(120, "mg/dL glucose should pass through as-is");
        bgCheck.Mmol.Should().BeApproximately(120 / 18.0182, 0.01, "mmol should be computed from glucose");
        bgCheck.Device.Should().Be("contour-next");
        bgCheck.UtcOffset.Should().Be(60);
    }

    #endregion

    #region Note → Note

    [Fact]
    public async Task DecomposeAsync_Note_CreatesNoteWithCorrectFields()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "note-1",
            EventType = "Note",
            Mills = 1700000000000,
            Notes = "Changed infusion site",
            EnteredBy = "manual",
            DataSource = "manual"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var note = result.CreatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        note.LegacyId.Should().Be("note-1");
        note.Text.Should().Be("Changed infusion site");
        note.EventType.Should().Be("Note");
        note.IsAnnouncement.Should().BeFalse();
    }

    #endregion

    #region Announcement → Note with IsAnnouncement=true

    [Fact]
    public async Task DecomposeAsync_Announcement_CreatesNoteWithIsAnnouncementTrue()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "announcement-1",
            EventType = "Announcement",
            Mills = 1700000000000,
            Notes = "Sensor warmup in progress"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var note = result.CreatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        note.LegacyId.Should().Be("announcement-1");
        note.Text.Should().Be("Sensor warmup in progress");
        note.EventType.Should().Be("Announcement");
        note.IsAnnouncement.Should().BeTrue();
    }

    #endregion

    #region TempBasal → Creates TempBasal via Repository

    [Theory]
    [InlineData("Temp Basal")]
    [InlineData("Temp Basal Start")]
    [InlineData("TempBasal")]
    public async Task DecomposeAsync_TempBasal_CreatesTempBasalViaRepository(string eventType)
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "temp-basal-1",
            EventType = eventType,
            Mills = 1700000000000,
            Rate = 1.5,
            Duration = 30
        };

        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("temp-basal-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);

        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal tb, WriteOrigin origin, CancellationToken _) => tb);

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var tempBasal = result.CreatedRecords[0].Should().BeOfType<V4Models.TempBasal>().Subject;
        tempBasal.LegacyId.Should().Be("temp-basal-1");
        tempBasal.StartMills.Should().Be(1700000000000);
        tempBasal.Rate.Should().Be(1.5);
        tempBasal.EndMills.Should().Be(1700000000000 + (30 * 60 * 1000));
        tempBasal.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);

        _tempBasalRepoMock.Verify(
            r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The temp basal path shares the other types' legacy-id upsert, so a refusal from the
    /// repository is counted like theirs rather than escaping the decomposition.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_TempBasal_CountsARefusedCreateAsSkipped()
    {
        var treatment = new Treatment
        {
            Id = "deleted-temp-basal",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Rate = 1.5,
            Duration = 30
        };

        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("deleted-temp-basal", It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);
        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException(
                nameof(V4Models.TempBasal), RecreationBlockedException.LegacyIdIdentity("deleted-temp-basal")));

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().BeEmpty();
        result.SkippedDeleted.Should().Be(1);
    }

    private void GivenScheduledBasal(double? rate)
    {
        _basalRateResolverMock.AnswersBasalRates(_ => rate);
    }

    private async Task<V4Models.TempBasal> DecomposeTempBasalAsync(Treatment treatment)
    {
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);
        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => tb);

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        return result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
    }

    private static Treatment AapsPercentTemp() => new()
    {
        Id = "aaps-percent-temp",
        EventType = "Temp Basal",
        Mills = 1700000000000,
        Duration = 30,
        Percent = -30,
        Rate = 0.7,
    };

    [Theory]
    [InlineData(-50, 0.4)]
    [InlineData(50, 1.2)]
    [InlineData(-100, 0)]
    [InlineData(0, 0.8)]
    public async Task DecomposeAsync_PercentOnlyTempBasal_ResolvesRateAgainstScheduledBasal(double percent, double expectedRate)
    {
        GivenScheduledBasal(0.8);

        var tempBasal = await DecomposeTempBasalAsync(new Treatment
        {
            Id = "percent-temp",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Duration = 30,
            Percent = percent,
        });

        tempBasal.Percent.Should().Be(percent);
        tempBasal.ScheduledRate.Should().Be(0.8);
        tempBasal.Rate.Should().BeApproximately(expectedRate, 1e-9);
        tempBasal.RateFromSchedule.Should().BeTrue();
        _basalRateResolverMock.Verify(
            r => r.FindBasalRatesAsync(It.Is<IReadOnlyList<long>>(t => t.SequenceEqual(new[] { 1700000000000L })), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// AAPS sends its own conversion, profile switch percentage included, as <c>rate</c> next to
    /// <c>percent</c>, and may upload the temp before the switch: the rate it sent is the one delivered.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_AapsPercentTempBasal_KeepsItsRateVerbatim()
    {
        GivenScheduledBasal(1.2);

        var tempBasal = await DecomposeTempBasalAsync(AapsPercentTemp());

        tempBasal.Percent.Should().Be(-30);
        tempBasal.Rate.Should().Be(0.7);
        tempBasal.RateFromSchedule.Should().BeFalse();
        tempBasal.ScheduledRate.Should().BeApproximately(1.0, 1e-9);
        _basalRateResolverMock.Verify(
            r => r.FindBasalRatesAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()), Times.Never);

        var served = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        served.Percent.Should().Be(-30);
        served.Rate.Should().Be(0.7);
        served.Absolute.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_AapsPercentTempBasalResend_DoesNotOverwriteItsRate()
    {
        GivenScheduledBasal(2.0);
        var stored = TreatmentDecomposer.MapToTempBasal(AapsPercentTemp(), correlationId: null);
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("aaps-percent-temp", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        V4Models.TempBasal? written = null;
        _tempBasalRepoMock
            .Setup(r => r.UpdateAsync(stored.Id, It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => written = tb)
            .ReturnsAsync((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => tb);

        await _decomposer.DecomposeOneAsync(AapsPercentTemp(), WriteOrigin.Live);

        written.Should().NotBeNull();
        written!.Rate.Should().Be(0.7);
        written.Percent.Should().Be(-30);
    }

    /// <summary>
    /// The basal resolver answers a hardcoded default where no schedule is in force; a rate taken from
    /// it would be invented, and 0 would read as a suspension.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_PercentOnlyTempBasalWithNoScheduleInForce_LeavesRateUnknown()
    {
        GivenScheduledBasal(null);

        var tempBasal = await DecomposeTempBasalAsync(new Treatment
        {
            Id = "unscheduled-percent-temp",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Duration = 30,
            Percent = -30,
        });

        tempBasal.Percent.Should().Be(-30);
        tempBasal.Rate.Should().BeNull();
        tempBasal.ScheduledRate.Should().BeNull();

        var served = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        served.Percent.Should().Be(-30);
        served.Absolute.Should().BeNull();
        served.Rate.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_AbsoluteBesidePercent_TakesAbsolute()
    {
        GivenScheduledBasal(0.8);

        var tempBasal = await DecomposeTempBasalAsync(new Treatment
        {
            Id = "absolute-and-percent-temp",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Duration = 30,
            Percent = -50,
            Absolute = 1.5,
        });

        tempBasal.Rate.Should().Be(1.5);
        tempBasal.Percent.Should().BeNull();
        tempBasal.ScheduledRate.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_PercentTempBasal_ReadsBackAndReDecomposesAsUploaded()
    {
        GivenScheduledBasal(0.8);

        var tempBasal = await DecomposeTempBasalAsync(new Treatment
        {
            Id = "percent-temp-readback",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Duration = 30,
            Percent = -50,
        });

        var served = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        served.Percent.Should().Be(-50);
        served.Absolute.Should().BeNull();
        served.Rate.Should().BeNull("Nightscout reads back only the percent it was sent");
        served.DeliveredRate.Should().BeApproximately(0.4, 1e-9);

        var edited = TreatmentDecomposer.MapToTempBasal(served, correlationId: null);
        edited.Percent.Should().Be(-50);
        edited.Rate.Should().BeNull();
    }

    private async Task<V4Models.TempBasal> EditStoredTempBasalAsync(V4Models.TempBasal stored, double newPercent)
    {
        var edit = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(stored);
        edit.Id = stored.LegacyId;
        edit.Percent = newPercent;
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync(stored.LegacyId!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        V4Models.TempBasal? written = null;
        _tempBasalRepoMock
            .Setup(r => r.UpdateAsync(stored.Id, It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => written = tb)
            .ReturnsAsync((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => tb);

        await _decomposer.DecomposeOneAsync(edit, WriteOrigin.Live);
        return written!;
    }

    [Fact]
    public async Task DecomposeAsync_EditingTheReadBackOfAResolvedPercentTemp_ResolvesTheNewPercent()
    {
        GivenScheduledBasal(0.8);
        var stored = await DecomposeTempBasalAsync(new Treatment
        {
            Id = "careportal-percent-temp",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Duration = 30,
            Percent = -50,
        });

        var written = await EditStoredTempBasalAsync(stored, -20);

        written.Percent.Should().Be(-20);
        written.Rate.Should().BeApproximately(0.64, 1e-9);
        written.ScheduledRate.Should().Be(0.8);
    }

    [Fact]
    public async Task DecomposeAsync_EditingThePercentOfAnUploadedRate_DropsTheEchoedRate()
    {
        GivenScheduledBasal(0.8);
        var stored = TreatmentDecomposer.MapToTempBasal(AapsPercentTemp(), correlationId: null);

        var written = await EditStoredTempBasalAsync(stored, -10);

        written.Percent.Should().Be(-10);
        written.Rate.Should().BeApproximately(0.72, 1e-9);
        written.RateFromSchedule.Should().BeTrue();
    }

    /// <summary>
    /// <see cref="Treatment.Absolute"/> stopped reading through <c>rate</c> beside a percent; the ids
    /// and fingerprints of identifier-less uploads already stored are computed as they were.
    /// </summary>
    [Fact]
    public void HashInputs_OfAPercentTempWithRate_AreThoseItWasStoredUnder()
    {
        var upload = AapsPercentTemp();
        upload.Id = null;
        var asBefore = AapsPercentTemp();
        asBefore.Id = null;
        asBefore.Absolute = asBefore.Rate;

        TreatmentDecomposer.ComputeSyntheticId(upload).Should().Be(TreatmentDecomposer.ComputeSyntheticId(asBefore));
        TreatmentDecomposer.UpstreamFingerprint(upload).Should().Be(TreatmentDecomposer.UpstreamFingerprint(asBefore));
    }

    private static Treatment TrioCarbs(Dictionary<string, object>? clientIds = null) => new()
    {
        EventType = "Carb Correction",
        Mills = 1767268800000,
        EnteredBy = "Trio",
        Carbs = 30,
        AdditionalProperties = clientIds,
    };

    /// <summary>The id a treatment with no client id was stored under before client ids were hashed.</summary>
    private const string StoredCarbsId = "syn-abda182dc104c0307b5dcb22850414106e08ab8d913e4c3da025a69be511";

    [Fact]
    public void SyntheticId_OfATreatmentWithNoClientId_IsTheIdItIsStoredUnder()
    {
        TreatmentDecomposer.ComputeSyntheticId(TrioCarbs()).Should().Be(StoredCarbsId);
        TreatmentDecomposer.ContentId(TrioCarbs()).Should().Be(StoredCarbsId);
    }

    [Theory]
    [InlineData(TreatmentClientId.Field, "syn-f21fd90ababb0b7c5216f230125764508692c6b7a19006ddafc4cf5c6870")]
    [InlineData(TreatmentClientId.NsClientIdField, "syn-79380881eb4dabf1e2717f6b8d3208bfe22fa3ef5b486cdd430a3fd16060")]
    [InlineData(TreatmentClientId.UuidField, "syn-7344f849eba3436c7b84d0318c1b0687b158534e5777bcc927b6626551f9")]
    public void SyntheticId_HashesEachClientIdAfterTheContent(string field, string expected) =>
        TreatmentDecomposer.ComputeSyntheticId(TrioCarbs(new() { [field] = "a" })).Should().Be(expected);

    [Theory]
    [InlineData(TreatmentClientId.Field)]
    [InlineData(TreatmentClientId.NsClientIdField)]
    [InlineData(TreatmentClientId.UuidField)]
    public void SyntheticId_TellsSameContentWithAnotherClientIdApart(string field)
    {
        Treatment With(string id) => TrioCarbs(new() { [field] = id });

        var first = TreatmentDecomposer.ComputeSyntheticId(With("a"));

        first.Should().NotBe(StoredCarbsId).And.NotBe(TreatmentDecomposer.ComputeSyntheticId(With("b")));
        first.Should().Be(TreatmentDecomposer.ComputeSyntheticId(With("a")));
        TreatmentDecomposer.ContentId(With("a")).Should().Be(StoredCarbsId);
    }

    #endregion

    #region Profile Switch → Delegates to IStateSpanService

    [Fact]
    public async Task DecomposeAsync_ProfileSwitch_WritesARequestedProfileActivation()
    {
        var treatment = new Treatment
        {
            Id = "profile-switch-1",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Day Profile",
            Duration = 60,
            EnteredBy = "AAPS"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var activation = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.ProfileActivation>().Subject;
        activation.LegacyId.Should().Be("profile-switch-1");
        activation.BaseProfileName.Should().Be("Day Profile");
        activation.Phase.Should().Be(V4Models.ProfileActivationPhase.Requested);
        activation.Mills.Should().Be(1700000000000);
        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DecomposeAsync_ProfileSwitchWithNoUploader_IsNamedByTheUploadedDevice()
    {
        var treatment = new Treatment
        {
            Id = "profile-switch-device",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Day Profile",
            Duration = 60,
            AdditionalProperties = new Dictionary<string, object> { ["device"] = "openaps://SM-G991B" },
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.ProfileActivation>()
            .Which.Device.Should().Be("openaps://SM-G991B");
    }

    #endregion

    #region Bolus Wizard → BolusCalculation (+ Bolus if insulin)

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithInsulin_CreatesBolusCalculationAndBolus()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bolus-wizard-1",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Insulin = 4.0,
            Carbs = 30,
            BloodGlucoseInput = 180,
            BloodGlucoseInputSource = "Sensor",
            InsulinOnBoard = 1.5,
            InsulinRecommendationForCarbs = 3.0,
            InsulinRecommendationForCorrection = 0.5,
            CR = 10.0,
            CalculationType = Nocturne.Core.Models.CalculationType.Suggested
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - should produce BolusCalculation + Bolus + CarbIntake (override rule: insulin > 0 AND carbs > 0)
        result.CreatedRecords.OfType<V4Models.BolusCalculation>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        // Override rule fires since both insulin > 0 and carbs > 0
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);

        var calc = result.CreatedRecords.OfType<V4Models.BolusCalculation>().Single();
        calc.BloodGlucoseInput.Should().Be(180);
        calc.BloodGlucoseInputSource.Should().Be("Sensor");
        calc.CarbInput.Should().Be(30);
        calc.InsulinOnBoard.Should().Be(1.5);
        calc.InsulinRecommendation.Should().Be(3.5);
        calc.InsulinRecommendationForCarbs.Should().Be(3.0);
        calc.InsulinRecommendationForCorrection.Should().Be(0.5);
        calc.CarbRatio.Should().Be(10.0);
        calc.CalculationType.Should().Be(V4Models.CalculationType.Suggested);
    }

    [Theory]
    [InlineData(3.0, null)]
    [InlineData(null, 0.5)]
    public void AnUploadThatNamesOnePartOfTheRecommendation_LeavesTheWholeUnknown(double? forCarbs, double? forCorrection)
    {
        var calculation = TreatmentDecomposer.MapToBolusCalculation(
            new Treatment
            {
                Id = "one-part",
                EventType = "Bolus Wizard",
                Mills = 1700000000000,
                InsulinRecommendationForCarbs = forCarbs,
                InsulinRecommendationForCorrection = forCorrection,
            },
            correlationId: null);

        (calculation.InsulinRecommendation, calculation.InsulinRecommendationForCarbs, calculation.InsulinRecommendationForCorrection)
            .Should().Be((null, forCarbs, forCorrection));
    }

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithoutInsulin_CreatesBolusCalculationOnly()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bolus-wizard-no-insulin",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            BloodGlucoseInput = 150,
            InsulinOnBoard = 3.0
            // No insulin, no carbs
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<V4Models.BolusCalculation>();
    }

    #endregion

    #region Override Rule: Insulin + Carbs → Always Bolus + CarbIntake

    [Fact]
    public async Task DecomposeAsync_UnknownEventTypeWithInsulinAndCarbs_ProducesBothBolusAndCarbIntake()
    {
        // Arrange - unknown event type but has both insulin and carbs
        var treatment = new Treatment
        {
            Id = "override-rule-1",
            EventType = "Custom Bolus",
            Mills = 1700000000000,
            Insulin = 3.0,
            Carbs = 20
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);

        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        bolus.Insulin.Should().Be(3.0);

        var carbIntake = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();
        carbIntake.Carbs.Should().Be(20);
    }

    [Fact]
    public async Task DecomposeAsync_CorrectionBolusWithCarbs_ProducesBothBolusAndCarbIntake()
    {
        // Arrange - Correction Bolus normally only produces a Bolus,
        // but if it has both insulin and carbs, the override rule fires
        var treatment = new Treatment
        {
            Id = "correction-with-carbs",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 2.5,
            Carbs = 10
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
    }

    #endregion

    #region Idempotency

    [Fact]
    public async Task DecomposeAsync_SameTreatmentTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "idempotent-bolus",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0
        };

        // Act - first call creates
        var firstResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);
        firstResult.UpdatedRecords.Should().BeEmpty();

        // Modify the insulin value
        treatment.Insulin = 3.5;

        // Act - second call should update
        var secondResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().HaveCount(1);

        var updated = secondResult.UpdatedRecords[0].Should().BeOfType<V4Models.Bolus>().Subject;
        updated.LegacyId.Should().Be("idempotent-bolus");
        updated.Insulin.Should().Be(3.5);
    }

    [Fact]
    public async Task DecomposeAsync_NoIdButSyncIdentifier_AdoptsSyncIdentifierAsLegacyId()
    {
        // iOS uploaders (xDrip4iOS, Trio, Loop) omit _id and send only a syncIdentifier.
        var treatment = new Treatment
        {
            Id = null,
            SyncIdentifier = "xdrip-bg-sync-1",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 250,
            GlucoseType = "Finger",
            Units = "mg/dl"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().HaveCount(1);
        var bgCheck = result.CreatedRecords[0].Should().BeOfType<V4Models.BGCheck>().Subject;
        bgCheck.LegacyId.Should().Be("xdrip-bg-sync-1");
    }

    [Fact]
    public async Task DecomposeAsync_ReuploadedTreatmentWithSameSyncIdentifier_UpdatesInsteadOfDuplicating()
    {
        // Reproduces haribo's duplicate finger-BG flood: an iOS uploader re-sends the same
        // treatment every sync with no _id but a stable syncIdentifier. Each upload arrives
        // as a freshly deserialized object (Id null), so dedup must key on the syncIdentifier.
        var firstUpload = new Treatment
        {
            Id = null,
            SyncIdentifier = "xdrip-bg-sync-dup",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 250,
            GlucoseType = "Finger",
            Units = "mg/dl"
        };
        var secondUpload = new Treatment
        {
            Id = null,
            SyncIdentifier = "xdrip-bg-sync-dup",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 250,
            GlucoseType = "Finger",
            Units = "mg/dl"
        };

        var firstResult = await _decomposer.DecomposeOneAsync(firstUpload, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);
        firstResult.UpdatedRecords.Should().BeEmpty();

        var secondResult = await _decomposer.DecomposeOneAsync(secondUpload, WriteOrigin.Live);

        // No duplicate row — the re-upload updates the existing BGCheck.
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UnchangedRecords.Should().HaveCount(1, "an identical re-upload finds its row already holding it");
        secondResult.UnchangedRecords[0].Should().BeOfType<V4Models.BGCheck>()
            .Subject.LegacyId.Should().Be("xdrip-bg-sync-dup");
    }

    [Fact]
    public async Task DecomposeAsync_IdentifierlessTreatmentReuploaded_UpdatesInsteadOfDuplicating()
    {
        // Reproduces haribo's xDrip4iOS BG check: no _id, no syncIdentifier, only eventTime.
        // Each sync re-sends the same logical event; without a synthetic id it duplicated.
        Treatment MakeUpload() => new()
        {
            Id = null,
            SyncIdentifier = null,
            EventType = "BG Check",
            EventTime = "2026-06-13T10:45:28.937Z",
            Glucose = 250,
            GlucoseType = "Finger",
            Units = "mg/dl",
            EnteredBy = "xDrip4iOS"
        };

        var firstResult = await _decomposer.DecomposeOneAsync(MakeUpload(), WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(1);
        firstResult.UpdatedRecords.Should().BeEmpty();

        var bgCheck = firstResult.CreatedRecords[0].Should().BeOfType<V4Models.BGCheck>().Subject;
        bgCheck.LegacyId.Should().StartWith("syn-");
        // eventTime is honored, not the ingestion time.
        bgCheck.Mills.Should().Be(DateTimeOffset.Parse("2026-06-13T10:45:28.937Z").ToUnixTimeMilliseconds());

        // Re-upload (fresh deserialized object, same fields) must update, not duplicate.
        var secondResult = await _decomposer.DecomposeOneAsync(MakeUpload(), WriteOrigin.Live);
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UnchangedRecords.Should().HaveCount(1, "an identical re-upload finds its row already holding it");
    }

    [Fact]
    public async Task DecomposeAsync_IdentifierlessTreatmentWithNoTime_StillCreatesWithoutSyntheticId()
    {
        // Safety guard for the synthetic-id precondition: with no _id, no syncIdentifier, and no
        // resolvable time, we must NOT hash mills=0 into a bogus shared id — leave it unidentified
        // and still create the record (no crash).
        var treatment = new Treatment
        {
            Id = null,
            SyncIdentifier = null,
            EventType = "Note",
            Notes = "no timestamp"
            // no Mills / Created_at / EventTime / Timestamp / Date
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<V4Models.Note>()
            .Subject.LegacyId.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_TwoDistinctIdentifierlessBoluses_BothPersist()
    {
        // Safety guard: dedup must NOT merge genuinely distinct doses. Two boluses a few seconds
        // apart with no id are real and must both survive (IOB correctness).
        var first = new Treatment
        {
            Id = null,
            EventType = "Correction Bolus",
            EventTime = "2026-06-13T10:45:00.000Z",
            Insulin = 1.0,
            EnteredBy = "xDrip4iOS"
        };
        var second = new Treatment
        {
            Id = null,
            EventType = "Correction Bolus",
            EventTime = "2026-06-13T10:45:05.000Z",
            Insulin = 1.0,
            EnteredBy = "xDrip4iOS"
        };

        var r1 = await _decomposer.DecomposeOneAsync(first, WriteOrigin.Live);
        var r2 = await _decomposer.DecomposeOneAsync(second, WriteOrigin.Live);

        r1.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        r2.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        r2.UpdatedRecords.Should().BeEmpty();

        r1.CreatedRecords.OfType<V4Models.Bolus>().Single().LegacyId
            .Should().NotBe(r2.CreatedRecords.OfType<V4Models.Bolus>().Single().LegacyId);
    }

    [Fact]
    public async Task DecomposeAsync_MealBolusTwice_UpdatesBothBolusAndCarbIntake()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "idempotent-meal",
            EventType = "Meal Bolus",
            Mills = 1700000000000,
            Insulin = 5.0,
            Carbs = 40
        };

        // Act - first call creates
        var firstResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().HaveCount(2);

        // Modify values
        treatment.Insulin = 6.0;
        treatment.Carbs = 50;

        // Act - second call should update both
        var secondResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().HaveCount(2);

        var updatedBolus = secondResult.UpdatedRecords.OfType<V4Models.Bolus>().Single();
        updatedBolus.Insulin.Should().Be(6.0);

        var updatedCarbIntake = secondResult.UpdatedRecords.OfType<V4Models.CarbIntake>().Single();
        updatedCarbIntake.Carbs.Should().Be(50);
    }

    #endregion

    #region Unknown/Edge Cases

    [Fact]
    public async Task DecomposeAsync_UnknownEventTypeNoInsulinNoCarbs_ReturnsEmptyResult()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "unknown-1",
            EventType = "Unknown Event",
            Mills = 1700000000000
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
        result.CorrelationId.Should().NotBeNull("a correlation ID is always generated");
        result.SkippedUnsupported.Should().Be(1);
    }

    [Fact]
    public async Task DecomposeBatchAsync_CountsATreatmentOfAnUnsupportedTypeAsSkipped()
    {
        var result = await _decomposer.DecomposeBatchAsync(
            [
                new Treatment { Id = "batch-unknown", EventType = "Unknown Event", Mills = 1700000000000 },
                new Treatment { Id = "batch-bolus", EventType = "Correction Bolus", Mills = 1700000060000, Insulin = 1.5 },
            ],
            WriteOrigin.Backfill);

        result.SkippedUnsupported.Should().Be(1);
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().ContainSingle();
    }

    /// <summary>
    /// A single-treatment write reaches the repository one record at a time; a record the user
    /// deleted is refused there and has to be counted, not dropped quietly.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_CountsARecordTheUserDeletedAsSkipped()
    {
        var treatment = new Treatment { Id = "deleted-bolus", EventType = "Correction Bolus", Mills = 1700000000000, Insulin = 2.0 };
        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        var stored = _context.Boluses.Single(e => e.LegacyId == "deleted-bolus");
        stored.DeletedAt = DateTime.UtcNow;
        _context.Entry(stored).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().BeEmpty();
        result.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task DecomposeAsync_NullEventType_ReturnsEmptyResult()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "null-event-type",
            EventType = null,
            Mills = 1700000000000
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_EmptyEventType_ReturnsEmptyResult()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "empty-event-type",
            EventType = "",
            Mills = 1700000000000
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_NullId_StillCreatesRecordWithSyntheticId()
    {
        // A treatment with no _id/syncIdentifier still decomposes, and now receives a
        // deterministic synthetic LegacyId so re-uploads can dedup against it.
        var treatment = new Treatment
        {
            Id = null,
            EventType = "Note",
            Mills = 1700000000000,
            Notes = "Test note"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var note = result.CreatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        note.LegacyId.Should().StartWith("syn-");
        note.Text.Should().Be("Test note");
    }

    [Fact]
    public async Task DecomposeAsync_NoteWithNullNotes_DefaultsToEmptyString()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "note-null-text",
            EventType = "Note",
            Mills = 1700000000000,
            Notes = null
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var note = result.CreatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        note.Text.Should().BeEmpty();
    }

    #endregion

    #region Static Mapping Methods

    [Theory]
    [InlineData("normal", V4Models.BolusType.Normal)]
    [InlineData("Normal", V4Models.BolusType.Normal)]
    [InlineData("square", V4Models.BolusType.Square)]
    [InlineData("dual", V4Models.BolusType.Dual)]
    public void ParseBolusType_KnownValues_MapsCorrectly(string input, V4Models.BolusType expected)
    {
        TreatmentDecomposer.ParseBolusType(input).Should().Be(expected);
    }

    [Fact]
    public void ParseBolusType_Null_ReturnsNull()
    {
        TreatmentDecomposer.ParseBolusType(null).Should().BeNull();
    }

    [Fact]
    public void ParseBolusType_Empty_ReturnsNull()
    {
        TreatmentDecomposer.ParseBolusType("").Should().BeNull();
    }

    [Theory]
    [InlineData("Finger", V4Models.GlucoseType.Finger)]
    [InlineData("finger", V4Models.GlucoseType.Finger)]
    [InlineData("Sensor", V4Models.GlucoseType.Sensor)]
    [InlineData("sensor", V4Models.GlucoseType.Sensor)]
    public void ParseGlucoseType_KnownValues_MapsCorrectly(string input, V4Models.GlucoseType expected)
    {
        TreatmentDecomposer.ParseGlucoseType(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("Normal, Square")]
    public void ParseBolusType_NumericOrCommaList_ReturnsNull(string input)
    {
        TreatmentDecomposer.ParseBolusType(input).Should().BeNull();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("Finger, Sensor")]
    public void ParseGlucoseType_NumericOrCommaList_ReturnsNull(string input)
    {
        TreatmentDecomposer.ParseGlucoseType(input).Should().BeNull();
    }

    [Fact]
    public void ParseGlucoseType_Null_ReturnsNull()
    {
        TreatmentDecomposer.ParseGlucoseType(null).Should().BeNull();
    }

    [Theory]
    [InlineData("mg/dl", V4Models.GlucoseUnit.MgDl)]
    [InlineData("mgdl", V4Models.GlucoseUnit.MgDl)]
    [InlineData("mg", V4Models.GlucoseUnit.MgDl)]
    [InlineData("mmol", V4Models.GlucoseUnit.Mmol)]
    [InlineData("mmol/l", V4Models.GlucoseUnit.Mmol)]
    [InlineData("mmol/L ", V4Models.GlucoseUnit.Mmol)]
    [InlineData("MMOLL", V4Models.GlucoseUnit.Mmol)]
    [InlineData("MgDl", V4Models.GlucoseUnit.MgDl)]
    [InlineData("0", null)]
    [InlineData("MgDl, Mmol", null)]
    [InlineData("g/L", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MapToBGCheck_ReadsTheTreatmentUnits(string? units, V4Models.GlucoseUnit? expected)
    {
        var treatment = new Treatment { Id = "units", Mills = 1700000000000, Glucose = 5, Units = units };

        TreatmentDecomposer.MapToBGCheck(treatment, Guid.CreateVersion7()).Units.Should().Be(expected);
    }

    [Theory]
    [InlineData(Nocturne.Core.Models.CalculationType.Suggested, V4Models.CalculationType.Suggested)]
    [InlineData(Nocturne.Core.Models.CalculationType.Manual, V4Models.CalculationType.Manual)]
    [InlineData(Nocturne.Core.Models.CalculationType.Automatic, V4Models.CalculationType.Automatic)]
    public void MapCalculationType_KnownValues_MapsCorrectly(
        Nocturne.Core.Models.CalculationType input,
        V4Models.CalculationType expected)
    {
        TreatmentDecomposer.MapCalculationType(input).Should().Be(expected);
    }

    [Fact]
    public void MapCalculationType_Null_ReturnsNull()
    {
        TreatmentDecomposer.MapCalculationType(null).Should().BeNull();
    }

    [Theory]
    [InlineData(true, "loop://Test Phone", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(false, "loop://Test Phone", null, V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, "loop://Test Phone", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(true, "loop://Test Phone", "suspend", V4Models.TempBasalOrigin.Suspended)]
    [InlineData(false, "loop://Test Phone", "suspend", V4Models.TempBasalOrigin.Suspended)]
    [InlineData(true, "openaps://AndroidAPS", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, null, null, V4Models.TempBasalOrigin.Manual)]
    public void MapToTempBasal_OriginFollowsReasonThenAutomaticFlag(
        bool? automatic, string? enteredBy, string? reason, V4Models.TempBasalOrigin expected)
    {
        var treatment = new Treatment
        {
            Id = "tb-origin-1",
            EventType = "Temp Basal",
            Mills = 1760529600000,
            Absolute = 0.4,
            Duration = 30,
            Automatic = automatic,
            EnteredBy = enteredBy,
            Reason = reason,
        };

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData("suspend", false, "Algorithm", "loop://Test Phone", V4Models.TempBasalOrigin.Suspended)]
    [InlineData(null, true, "Manual", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, false, "Algorithm", "loop://Test Phone", V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, null, "Scheduled", "loop://Test Phone", V4Models.TempBasalOrigin.Scheduled)]
    [InlineData(null, null, "sCHEDULED", null, V4Models.TempBasalOrigin.Scheduled)]
    [InlineData(null, null, null, "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    public void MapToTempBasal_EachOriginRuleBeatsTheRulesBelowIt(
        string? reason, bool? automatic, string? basalOrigin, string? enteredBy, V4Models.TempBasalOrigin expected)
    {
        var treatment = TempBasalForOrigin(reason, automatic, basalOrigin, enteredBy);

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData("Trio", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("iAPS", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("freeaps-x", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("openaps://Lotus", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("openaps://AndroidAPS", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("loop://Test Phone", null, V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "AAPS", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("xdrip", null, V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, null, V4Models.TempBasalOrigin.Manual)]
    public void MapToTempBasal_UnflaggedTempDefaultsByUploaderAndAwaitsCorroboration(
        string? enteredBy, string? app, V4Models.TempBasalOrigin expected)
    {
        var treatment = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, enteredBy);
        if (app is not null)
            treatment.AdditionalProperties = new Dictionary<string, object> { ["app"] = app };

        var tempBasal = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null);

        tempBasal.Origin.Should().Be(expected);
        tempBasal.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Uploader);
    }

    [Theory]
    [InlineData("suspend", null, null)]
    [InlineData(null, true, null)]
    [InlineData(null, false, null)]
    [InlineData(null, null, "PUMP_SUSPEND")]
    [InlineData(null, null, "EMULATED_PUMP_SUSPEND")]
    [InlineData(null, null, "FAKE_EXTENDED")]
    [InlineData(null, null, "SUPERBOLUS")]
    public void MapToTempBasal_OriginTheUploadStatesIsReported(string? reason, bool? automatic, string? type)
    {
        var treatment = TempBasalForOrigin(reason, automatic, basalOrigin: null, "openaps://AndroidAPS");
        treatment.BolusType = type;

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).OriginEvidence
            .Should().Be(V4Models.TempBasalOriginEvidence.Reported);
    }

    [Theory]
    [InlineData("PUMP_SUSPEND", V4Models.TempBasalOrigin.Suspended)]
    [InlineData("EMULATED_PUMP_SUSPEND", V4Models.TempBasalOrigin.Suspended)]
    [InlineData("FAKE_EXTENDED", V4Models.TempBasalOrigin.ExtendedBolus)]
    [InlineData("SUPERBOLUS", V4Models.TempBasalOrigin.Superbolus)]
    [InlineData("NORMAL", V4Models.TempBasalOrigin.Algorithm)]
    public void MapToTempBasal_AapsTypeNamesItsOrigin(string type, V4Models.TempBasalOrigin expected)
    {
        var treatment = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, "openaps://AndroidAPS");
        treatment.BolusType = type;

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData("NORMAL")]
    [InlineData("PUMP_SUSPEND")]
    [InlineData("EMULATED_PUMP_SUSPEND")]
    [InlineData("FAKE_EXTENDED")]
    [InlineData("SUPERBOLUS")]
    public void MapToTempBasal_ServesTheUploadedAapsTypeBackWhateverOriginItGave(string type)
    {
        var upload = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, "openaps://AndroidAPS");
        upload.BolusType = type;

        var record = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        record.AdditionalProperties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(record.AdditionalProperties));

        Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(record).BolusType.Should().Be(type);
    }

    [Fact]
    public void MapToTempBasal_AnOriginAnEditReportsOutranksTheAapsType()
    {
        var edit = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, "openaps://AndroidAPS");
        edit.BolusType = "FAKE_EXTENDED";
        edit.AdditionalProperties = new Dictionary<string, object>
        {
            [V4Models.TempBasalOriginProvenance.OriginField] = nameof(V4Models.TempBasalOrigin.Manual),
            [V4Models.TempBasalOriginProvenance.EvidenceField] = nameof(V4Models.TempBasalOriginEvidence.Reported),
        };

        TreatmentDecomposer.MapToTempBasal(edit, correlationId: null).Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
    }

    [Fact]
    public void MapToTempBasal_KeepsTheAapsFieldsAndServesThemBack()
    {
        var upload = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, "openaps://AndroidAPS");
        upload.BolusType = "NORMAL";
        upload.IsValid = true;
        upload.PumpType = "OMNIPOD_DASH";
        upload.PumpSerial = "4241";
        upload.IsReadOnly = false;
        upload.AdditionalProperties = new Dictionary<string, object> { ["app"] = "AAPS" };

        var record = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        record.AdditionalProperties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(record.AdditionalProperties));
        var served = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(record);

        served.BolusType.Should().Be("NORMAL");
        served.IsValid.Should().BeTrue();
        served.PumpType.Should().Be("OMNIPOD_DASH");
        served.PumpSerial.Should().Be("4241");
        record.App.Should().Be("AAPS");
        served.AdditionalProperties!["app"].Should().Be("AAPS");
        served.EnteredBy.Should().Be("openaps://AndroidAPS");
        served.IsReadOnly.Should().BeFalse();
    }

    [Theory]
    [InlineData(V4Models.TempBasalOrigin.Manual, null, "Trio", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Manual, null, "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Uploader, "Trio", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Uploader, "AAPS", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Snapshot, "Trio", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uncorroborated, "xdrip", V4Models.TempBasalOrigin.Manual)]
    [InlineData(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Reported, "Trio", V4Models.TempBasalOrigin.Manual)]
    public void MapToTempBasal_AnEditLocksInOnlyAReportedOrigin(
        V4Models.TempBasalOrigin stored,
        V4Models.TempBasalOriginEvidence? evidence,
        string app,
        V4Models.TempBasalOrigin expected)
    {
        var tempBasal = new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc),
            Rate = 0.4,
            Origin = stored,
            OriginEvidence = evidence,
            App = app,
        };
        var mapped = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        var treatment = JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(mapped))!;

        var edited = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null);

        edited.Origin.Should().Be(expected);
        edited.OriginEvidence.Should().Be(evidence == V4Models.TempBasalOriginEvidence.Reported
            ? V4Models.TempBasalOriginEvidence.Reported
            : V4Models.TempBasalOriginEvidence.Uploader);
    }

    private async Task<V4Models.TempBasal> PutStoredTempBasalAsync(
        V4Models.TempBasal stored, V4Models.TempBasalOrigin echoedOrigin, V4Models.TempBasalOriginEvidence echoedEvidence,
        Action<Treatment>? edit = null)
    {
        var put = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(stored);
        put.AdditionalProperties!["basalOrigin"] = echoedOrigin.ToString();
        put.AdditionalProperties["originEvidence"] = echoedEvidence.ToString();
        put = JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(put))!;
        put.Id = stored.LegacyId;
        edit?.Invoke(put);
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync(stored.LegacyId!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        V4Models.TempBasal? written = null;
        _tempBasalRepoMock
            .Setup(r => r.UpdateAsync(stored.Id, It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => written = tb)
            .ReturnsAsync((Guid _, V4Models.TempBasal tb, WriteOrigin _, CancellationToken _) => tb);

        await _decomposer.DecomposeOneAsync(put, WriteOrigin.Live);
        return written!;
    }

    private static V4Models.TempBasal StoredTempBasal(
        V4Models.TempBasalOrigin origin, V4Models.TempBasalOriginEvidence evidence) => new()
        {
            Id = Guid.CreateVersion7(),
            LegacyId = "tb-put-origin",
            StartTimestamp = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc),
            Rate = 0.4,
            Origin = origin,
            OriginEvidence = evidence,
            App = "Trio",
        };

    [Theory]
    [InlineData(V4Models.TempBasalOriginEvidence.Snapshot)]
    [InlineData(V4Models.TempBasalOriginEvidence.Uploader)]
    public async Task DecomposeAsync_APutChangingTheOriginWhileEchoingEvidence_StatesTheNewOrigin(
        V4Models.TempBasalOriginEvidence echoed)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, echoed);

        var written = await PutStoredTempBasalAsync(stored, V4Models.TempBasalOrigin.Manual, echoed);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Reported);
    }

    [Theory]
    [InlineData(V4Models.TempBasalOriginEvidence.Snapshot)]
    [InlineData(V4Models.TempBasalOriginEvidence.OtherDevice)]
    [InlineData(V4Models.TempBasalOriginEvidence.Uploader)]
    public async Task DecomposeAsync_APutEchoingTheStoredOrigin_KeepsItAndItsEvidence(
        V4Models.TempBasalOriginEvidence echoed)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, echoed);

        var written = await PutStoredTempBasalAsync(stored, V4Models.TempBasalOrigin.Algorithm, echoed);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Algorithm);
        written.OriginEvidence.Should().Be(echoed);
    }

    [Fact]
    public async Task DecomposeAsync_APutEchoingAnUncorroboratedOrigin_KeepsTheOriginForJudgingAgain()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uncorroborated);

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uncorroborated);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Algorithm);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Uploader,
            "a re-upload of the same temp sends an uncorroborated default back to be judged, and an echo is one");
    }

    [Fact]
    public async Task DecomposeAsync_APutKeepingASnapshotVerdict_KeepsItsSnapshotLink()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot);
        stored.ApsSnapshotId = Guid.CreateVersion7();

        var written = await PutStoredTempBasalAsync(stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot);

        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Snapshot);
        written.ApsSnapshotId.Should().Be(stored.ApsSnapshotId);
    }

    [Theory]
    [InlineData(V4Models.TempBasalOriginEvidence.Snapshot)]
    [InlineData(V4Models.TempBasalOriginEvidence.OtherDevice)]
    [InlineData(V4Models.TempBasalOriginEvidence.Uncorroborated)]
    public async Task DecomposeAsync_APutKeepingAVerdictOverAChangedStartOrRate_JudgesItAgain(
        V4Models.TempBasalOriginEvidence verdict)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, verdict);
        stored.ApsSnapshotId = Guid.CreateVersion7();

        var rateEdited = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, verdict, put => put.Absolute = 0.9);
        var startEdited = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, verdict, put => put.Mills += 60_000);

        foreach (var written in new[] { rateEdited, startEdited })
        {
            written.Origin.Should().Be(V4Models.TempBasalOrigin.Algorithm);
            written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Uploader);
            written.ApsSnapshotId.Should().BeNull();
        }
    }

    [Fact]
    public async Task DecomposeAsync_APutKeepingAReportedOriginOverAChangedRate_KeepsItReported()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Reported);

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Reported, put => put.Absolute = 0.9);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Reported);
    }

    [Fact]
    public async Task DecomposeAsync_ANotesOnlyEditOfAScheduleDerivedPercentTemp_KeepsItsVerdictAndLink()
    {
        GivenScheduledBasal(0.8);
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot);
        stored.Percent = -20;
        stored.Rate = 0.64;
        stored.ScheduledRate = 0.8;
        stored.RateFromSchedule = true;
        stored.ApsSnapshotId = Guid.CreateVersion7();

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot, put => put.Notes = "edited");

        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Snapshot);
        written.ApsSnapshotId.Should().Be(stored.ApsSnapshotId);
    }

    [Theory]
    [InlineData(0, 0.8)]
    [InlineData(1, null)]
    public async Task DecomposeAsync_AnAbsoluteTempSentAgain_KeepsItsScheduledRateOnlyAtTheSameStart(int movedMinutes, double? expected)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uploader);
        stored.ScheduledRate = 0.8;

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uploader,
            put => put.Mills += movedMinutes * 60_000);

        written.ScheduledRate.Should().Be(expected);
    }

    [Fact]
    public async Task DecomposeAsync_AStaleEchoOverAReportedOrigin_KeepsItsSnapshotLink()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Reported);
        stored.ApsSnapshotId = Guid.CreateVersion7();

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Reported);
        written.ApsSnapshotId.Should().Be(stored.ApsSnapshotId);
    }

    [Fact]
    public async Task DecomposeAsync_APutEchoingEvidenceTheRowHasSinceLeft_KeepsTheJudgedOrigin()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Snapshot);

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Uploader);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Snapshot);
    }

    [Fact]
    public async Task DecomposeAsync_APutEchoingAnotherOriginAndEvidenceOverAReportedOrigin_KeepsTheReportedOrigin()
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Manual, V4Models.TempBasalOriginEvidence.Reported);

        var written = await PutStoredTempBasalAsync(
            stored, V4Models.TempBasalOrigin.Algorithm, V4Models.TempBasalOriginEvidence.Snapshot);

        written.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        written.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Reported);
    }

    [Theory]
    [InlineData("SUSPEND", null, "loop://Test Phone", V4Models.TempBasalOrigin.Suspended)]
    [InlineData("", null, "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData("Low glucose", null, null, V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, "scheduled", null, V4Models.TempBasalOrigin.Scheduled)]
    [InlineData(null, "99", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "1", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "Algorithm, Manual", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "Scheduled, Suspended", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, " Scheduled", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "unknown", "loop://Test Phone", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(null, "", null, V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, 2, null, V4Models.TempBasalOrigin.Manual)]
    [InlineData(null, null, "", V4Models.TempBasalOrigin.Manual)]
    public void MapToTempBasal_UnusableReasonOrBasalOriginFallsThrough(
        string? reason, object? basalOrigin, string? enteredBy, V4Models.TempBasalOrigin expected)
    {
        var treatment = TempBasalForOrigin(reason, automatic: null, basalOrigin, enteredBy);

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData("Manual", "Reported", false)]
    [InlineData("Algorithm", "Reported", true)]
    [InlineData("Manual", null, false)]
    [InlineData("Manual", "Uploader", null)]
    public void MapToTempBasal_AnEchoedStatementKeepsItsAutomaticFlag(string basalOrigin, string? evidence, bool? expected)
    {
        var treatment = TempBasalForOrigin(reason: null, automatic: null, basalOrigin, enteredBy: null);
        if (evidence is not null)
            treatment.AdditionalProperties![V4Models.TempBasalOriginProvenance.EvidenceField] = evidence;

        var tempBasal = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null);

        TempBasalAutomaticFlag.Of(tempBasal.AdditionalProperties).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, "omnipod-dash", "omnipod-dash")]
    [InlineData("Trio", "omnipod-dash", "Trio")]
    [InlineData("Trio", null, "Trio")]
    [InlineData(null, null, null)]
    public void MapToTempBasal_TheUploadedDeviceNamesOnlyATempWithNoUploader(
        string? enteredBy, string? device, string? expected)
    {
        var treatment = TempBasalForOrigin(reason: null, automatic: null, basalOrigin: null, enteredBy);
        if (device is not null)
            treatment.AdditionalProperties = new Dictionary<string, object> { ["device"] = device };

        var tempBasal = TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null);

        tempBasal.Device.Should().Be(expected);
        tempBasal.App.Should().BeNull();
        KeptField.String(tempBasal.AdditionalProperties, UploadedAppFields.EnteredByKey).Should().Be(enteredBy);
    }

    [Theory]
    [InlineData(null, "omnipod-dash", "omnipod-dash")]
    [InlineData("xDrip+", "omnipod-dash", "xDrip+")]
    public void MapToBolus_TheUploadedDeviceNamesOnlyABolusWithNoUploader(
        string? enteredBy, string device, string expected)
    {
        var treatment = new Treatment
        {
            Id = "bolus-device-1",
            EventType = "Correction Bolus",
            Mills = 1789905600000,
            Insulin = 1.5,
            EnteredBy = enteredBy,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["device"] = JsonSerializer.SerializeToElement(device),
            },
        };

        TreatmentDecomposer.MapToBolus(treatment, correlationId: null).Device.Should().Be(expected);
    }

    private static Treatment TempBasalForOrigin(
        string? reason, bool? automatic, object? basalOrigin, string? enteredBy) => new()
        {
            Id = "tb-origin-2",
            EventType = "Temp Basal",
            Mills = 1789905600000,
            Absolute = 0.4,
            Duration = 30,
            Reason = reason,
            Automatic = automatic,
            EnteredBy = enteredBy,
            AdditionalProperties = basalOrigin is null
            ? null
            : new Dictionary<string, object> { ["basalOrigin"] = basalOrigin },
        };

    [Theory]
    [InlineData(V4Models.TempBasalOrigin.Algorithm, "openaps://AndroidAPS")]
    [InlineData(V4Models.TempBasalOrigin.Manual, "loop://Test Phone")]
    [InlineData(V4Models.TempBasalOrigin.Scheduled, "loop://Test Phone")]
    [InlineData(V4Models.TempBasalOrigin.Suspended, "Glooko")]
    [InlineData(V4Models.TempBasalOrigin.Inferred, "loop://Test Phone")]
    public void MapToTempBasal_ReportedOriginSurvivesTreatmentRoundTrip(V4Models.TempBasalOrigin origin, string app)
    {
        var tempBasal = new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = new DateTime(2025, 10, 15, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2025, 10, 15, 12, 30, 0, DateTimeKind.Utc),
            Rate = origin == V4Models.TempBasalOrigin.Suspended ? 0 : 0.4,
            Origin = origin,
            OriginEvidence = V4Models.TempBasalOriginEvidence.Reported,
            App = app,
        };

        var mapped = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        var treatment = JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(mapped))!;

        treatment.AdditionalProperties!["basalOrigin"].Should().BeOfType<JsonElement>();
        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(origin);
    }

    [Theory]
    [InlineData(V4Models.TempBasalOrigin.Algorithm, "automatic", "false", V4Models.TempBasalOrigin.Manual)]
    [InlineData(V4Models.TempBasalOrigin.Algorithm, "reason", "\"suspend\"", V4Models.TempBasalOrigin.Suspended)]
    [InlineData(V4Models.TempBasalOrigin.Manual, "automatic", "true", V4Models.TempBasalOrigin.Algorithm)]
    [InlineData(V4Models.TempBasalOrigin.Scheduled, "automatic", "true", V4Models.TempBasalOrigin.Algorithm)]
    public void MapToTempBasal_EditedFieldBeatsEchoedBasalOrigin(
        V4Models.TempBasalOrigin stored, string field, string json, V4Models.TempBasalOrigin expected)
    {
        var tempBasal = new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc),
            Rate = 0.4,
            Origin = stored,
            App = "loop://Test Phone",
        };
        var mapped = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(tempBasal);
        var body = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(mapped))!.AsObject();
        body[field] = System.Text.Json.Nodes.JsonNode.Parse(json);

        var treatment = body.Deserialize<Treatment>()!;

        TreatmentDecomposer.MapToTempBasal(treatment, correlationId: null).Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData(true, "loop://Test Phone")]
    [InlineData(false, "loop://Test Phone")]
    [InlineData(null, "loop://Test Phone")]
    [InlineData(null, "Trio")]
    [InlineData(null, "openaps://AndroidAPS")]
    public void MapToTempBasal_ReadBackReturnsOnlyTheUploadedAutomaticFlag(bool? automatic, string enteredBy)
    {
        var upload = TempBasalForOrigin(reason: null, automatic, basalOrigin: null, enteredBy);

        var record = TreatmentDecomposer.MapToTempBasal(upload, correlationId: null);
        record.AdditionalProperties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(record.AdditionalProperties));

        Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(record)
            .Automatic.Should().Be(automatic);
    }

    #endregion

    #region Event Type Case Insensitivity

    [Theory]
    [InlineData("meal bolus")]
    [InlineData("MEAL BOLUS")]
    [InlineData("Meal Bolus")]
    public async Task DecomposeAsync_EventTypeCaseInsensitive_HandlesCorrectly(string eventType)
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = $"case-test-{eventType.GetHashCode()}",
            EventType = eventType,
            Mills = 1700000000000,
            Insulin = 2.0,
            Carbs = 15
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
    }

    #endregion

    #region BGCheck Fallback Values

    [Fact]
    public async Task DecomposeAsync_BGCheckWithMmolUnits_ComputesMgdlFromGlucose()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bgcheck-mmol",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 7.2,
            GlucoseType = "Sensor",
            Units = "mmol/l"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bgCheck = result.CreatedRecords[0].Should().BeOfType<V4Models.BGCheck>().Subject;
        bgCheck.Glucose.Should().Be(7.2);
        bgCheck.GlucoseType.Should().Be(V4Models.GlucoseType.Sensor);
        bgCheck.Units.Should().Be(V4Models.GlucoseUnit.Mmol);
        bgCheck.Mmol.Should().Be(7.2, "mmol should equal Glucose when Units is Mmol");
        bgCheck.Mgdl.Should().BeApproximately(7.2 * 18.0182, 0.01, "mgdl should be computed from glucose * 18.0182");
    }

    #endregion

    #region Bolus Field Mapping Details

    [Fact]
    public async Task DecomposeAsync_CorrectionBolus_MapsAllBolusFields()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bolus-fields-test",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 4.5,
            Programmed = 5.0,
            InsulinDelivered = 4.5,
            BolusType = "dual",
            Automatic = false,
            Duration = 30,
            EnteredBy = "Omnipod",
            DataSource = "loop-connector",
            UtcOffset = -480
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolus = result.CreatedRecords[0].Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(4.5);
        bolus.Programmed.Should().Be(5.0);
        bolus.Delivered.Should().Be(4.5);
        bolus.BolusType.Should().Be(V4Models.BolusType.Dual);
        bolus.Automatic.Should().BeFalse();
        bolus.Duration.Should().Be(30);
        bolus.Device.Should().Be("Omnipod");
        bolus.DataSource.Should().Be("loop-connector");
        bolus.UtcOffset.Should().Be(-480);
    }

    #endregion

    #region Temporary Override → Delegates to IStateSpanService

    [Fact]
    public async Task DecomposeAsync_TemporaryOverride_DelegatesToStateSpanService()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "override-1",
            EventType = "Temporary Override",
            Mills = 1700000000000,
            Duration = 60,
            Reason = "Workout",
            TargetTop = 150,
            TargetBottom = 80,
            InsulinNeedsScaleFactor = 0.8,
            EnteredBy = "AAPS"
        };

        var expectedStateSpan = new StateSpan
        {
            Id = "state-span-789",
            Category = StateSpanCategory.Override,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<StateSpan>();

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.Category == StateSpanCategory.Override
                    && ss.State == "Custom"
                    && ss.StartMills == 1700000000000
                    && ss.OriginalId == "override-1"
                    && ss.Metadata != null
                    && ss.Metadata.ContainsKey("reason")
                    && ss.Metadata.ContainsKey("targetTop")
                    && ss.Metadata.ContainsKey("targetBottom")
                    && ss.Metadata.ContainsKey("insulinNeedsScaleFactor")
                    && ss.Metadata.ContainsKey("enteredBy")
                    && ss.Metadata.TryReadString(StateSpanMetadataExtensions.CollectionKey)
                        == StateSpanMetadataExtensions.TreatmentsCollection),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region APS Field Mapping - Bolus

    [Fact]
    public void MapToBolus_MapsApsFields()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "aps-bolus-1",
            Mills = 1700000000000,
            Insulin = 3.5,
            SyncIdentifier = "loop-sync-abc123",
            InsulinType = "Humalog",
            Unabsorbed = 1.2,
            IsBasalInsulin = true,
            PumpId = 42,
            PumpSerial = "SN-12345",
            PumpType = "Omnipod DASH"
        };

        // Act
        var bolus = TreatmentDecomposer.MapToBolus(treatment, correlationId);

        // Assert
        bolus.SyncIdentifier.Should().Be("loop-sync-abc123");
        bolus.InsulinType.Should().Be("Humalog");
        bolus.Unabsorbed.Should().Be(1.2);
        bolus.PumpRecordId.Should().Be("42");
    }

    #endregion

    #region APS Field Mapping - CarbIntake

    [Fact]
    public void MapToCarbIntake_MapsApsFields()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "aps-carb-1",
            Mills = 1700000000000,
            Carbs = 45,
            SyncIdentifier = "loop-sync-carb456",
            CarbTime = 15
        };

        // Act
        var carbIntake = TreatmentDecomposer.MapToCarbIntake(treatment, correlationId);

        // Assert
        carbIntake.SyncIdentifier.Should().Be("loop-sync-carb456");
        carbIntake.CarbTime.Should().Be(15);
    }

    #endregion

    #region APS Field Mapping - BolusCalculation

    [Fact]
    public void MapToBolusCalculation_MapsApsFields()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "aps-calc-1",
            Mills = 1700000000000,
            InsulinRecommendationForCarbs = 3.0,
            InsulinProgrammed = 4.5,
            EnteredInsulin = 4.0,
            SplitNow = 60,
            SplitExt = 40,
            PreBolus = 15
        };

        // Act
        var calc = TreatmentDecomposer.MapToBolusCalculation(treatment, correlationId);

        // Assert
        calc.InsulinRecommendationForCarbs.Should().Be(3.0);
        calc.InsulinProgrammed.Should().Be(4.5);
        calc.EnteredInsulin.Should().Be(4.0);
        calc.SplitNow.Should().Be(60);
        calc.SplitExt.Should().Be(40);
        calc.PreBolus.Should().Be(15);
    }

    #endregion

    #region SyncIdentifier Mapping - BGCheck, Note, DeviceEvent

    [Fact]
    public void MapToBGCheck_MapsSyncIdentifier()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "bgcheck-sync-1",
            Mills = 1700000000000,
            Glucose = 120,
            SyncIdentifier = "loop-sync-bg789"
        };

        // Act
        var bgCheck = TreatmentDecomposer.MapToBGCheck(treatment, correlationId);

        // Assert
        bgCheck.SyncIdentifier.Should().Be("loop-sync-bg789");
    }

    [Fact]
    public void MapToNote_KeepsAnImportedAnnouncementDurationInWholeMinutes()
    {
        var treatment = new Treatment { EventType = "Announcement", DurationOnWire = 30.25 };
        treatment.DisownDuration();

        var note = TreatmentDecomposer.MapToNote(treatment, null, true);

        KeptField.Double(note.AdditionalProperties, "duration").Should().Be(30);
    }

    [Fact]
    public void MapToNote_MapsSyncIdentifier()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "note-sync-1",
            Mills = 1700000000000,
            Notes = "Test note",
            EventType = "Note",
            SyncIdentifier = "loop-sync-note101"
        };

        // Act
        var note = TreatmentDecomposer.MapToNote(treatment, correlationId, false);

        // Assert
        note.SyncIdentifier.Should().Be("loop-sync-note101");
    }

    [Fact]
    public void MapToDeviceEvent_MapsSyncIdentifier()
    {
        // Arrange
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment
        {
            Id = "device-sync-1",
            Mills = 1700000000000,
            SyncIdentifier = "loop-sync-device202"
        };

        // Act
        var deviceEvent = TreatmentDecomposer.MapToDeviceEvent(treatment, correlationId, DeviceEventType.SiteChange);

        // Assert
        deviceEvent.SyncIdentifier.Should().Be("loop-sync-device202");
    }

    #endregion

    // Note: DeleteByLegacyIdAsync tests require PostgreSQL (ExecuteDeleteAsync is not
    // supported by the EF Core in-memory provider) and belong in integration tests.

    #region Override Rule Boundary Cases

    [Fact]
    public async Task DecomposeAsync_UnknownEventWithOnlyInsulin_ProducesBolusFallback()
    {
        // Arrange - unrecognized event type with insulin produces a Bolus via fallback
        var treatment = new Treatment
        {
            Id = "insulin-only-unknown",
            EventType = "Custom Event",
            Mills = 1700000000000,
            Insulin = 3.0,
            Carbs = 0
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - fallback produces a Bolus when insulin > 0
        result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>()
            .Which.Insulin.Should().Be(3.0);
    }

    [Fact]
    public async Task DecomposeAsync_UnknownEventWithOnlyCarbs_ProducesCarbIntakeFallback()
    {
        // Arrange - unrecognized event type with carbs produces a CarbIntake via fallback
        var treatment = new Treatment
        {
            Id = "carbs-only-unknown",
            EventType = "Custom Event",
            Mills = 1700000000000,
            Insulin = 0,
            Carbs = 20
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - fallback produces a CarbIntake when carbs > 0
        result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.CarbIntake>()
            .Which.Carbs.Should().Be(20);
    }

    [Fact]
    public async Task DecomposeAsync_CorrectionBolusWithOnlyInsulinNoCarbs_ProducesBolusOnly()
    {
        // Arrange - known event type "Correction Bolus" produces Bolus.
        // Carbs = 0 means override rule doesn't fire.
        var treatment = new Treatment
        {
            Id = "correction-no-carbs",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0,
            Carbs = 0
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - Correction Bolus sets produceBolus; override doesn't fire
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_CarbCorrectionWithOnlyCarbsNoInsulin_ProducesCarbIntakeOnly()
    {
        // Arrange - known event type "Carb Correction" produces CarbIntake.
        var treatment = new Treatment
        {
            Id = "carb-correction-no-insulin",
            EventType = "Carb Correction",
            Mills = 1700000000000,
            Carbs = 15
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_NegativeInsulinWithCarbs_ProducesCarbIntakeFallback()
    {
        // Arrange - negative insulin: `Insulin is > 0` is false, unknown event type
        var treatment = new Treatment
        {
            Id = "negative-insulin",
            EventType = "Unknown",
            Mills = 1700000000000,
            Insulin = -1.0,
            Carbs = 20
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - override rule needs insulin > 0, but fallback produces CarbIntake for carbs > 0
        result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.CarbIntake>()
            .Which.Carbs.Should().Be(20);
    }

    [Theory]
    [InlineData("SMB")]
    [InlineData("SMB ")]
    [InlineData("Automatic Bolus")]
    [InlineData(" automatic bolus ")]
    public async Task DecomposeAsync_AlgorithmBolusEventTypes_ProducesAlgorithmBolus(string eventType)
    {
        var treatment = new Treatment
        {
            Id = $"algo-{eventType}",
            EventType = eventType,
            Mills = 1700000000000,
            Insulin = 0.4,
            EnteredBy = "Trio"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(0.4);
        bolus.Kind.Should().Be(V4Models.BolusKind.Algorithm);
        bolus.Automatic.Should().BeTrue();
    }

    [Fact]
    public async Task DecomposeAsync_AutomaticCorrectionBolus_ProducesAlgorithmBolus()
    {
        var treatment = new Treatment
        {
            Id = "loop-auto",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 0.35,
            Automatic = true,
            EnteredBy = "loop://iPhone"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Kind.Should().Be(V4Models.BolusKind.Algorithm);
        bolus.Automatic.Should().BeTrue();
    }

    /// <summary>
    /// AAPS marks an SMB by <c>type: "SMB"</c> (and, over the v1 API, <c>isSMB: true</c>) on a
    /// <c>Correction Bolus</c>. Only its v3 client sends <c>app</c>, so an SMB from the v1 client, an
    /// older release or a Nightscout import names no app.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_AapsSmbWithoutApp_ProducesAlgorithmBolus()
    {
        var treatment = new Treatment
        {
            Id = "aaps-v1-smb",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 0.3,
            BolusType = "SMB",
            EnteredBy = "openaps://AndroidAPS",
            AdditionalProperties = new Dictionary<string, object> { ["isSMB"] = true },
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Kind.Should().Be(V4Models.BolusKind.Algorithm);
        bolus.Automatic.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task DecomposeAsync_NonAutomaticCorrectionBolus_StaysManual(bool? automatic)
    {
        var treatment = new Treatment
        {
            Id = "loop-manual",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 1.5,
            Automatic = automatic,
            EnteredBy = "loop://iPhone"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Kind.Should().Be(V4Models.BolusKind.Manual);
        bolus.Automatic.Should().BeFalse();
    }

    [Fact]
    public async Task DecomposeAsync_GenericBolus_ProducesRegularBolus()
    {
        var treatment = new Treatment
        {
            Id = "generic-bolus",
            EventType = "Bolus",
            Mills = 1700000000000,
            Insulin = 2.0,
            EnteredBy = "Trio"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(2.0);
        bolus.Kind.Should().NotBe(V4Models.BolusKind.Algorithm);
    }

    [Fact]
    public async Task DecomposeAsync_ExternalInsulin_ProducesBolus()
    {
        var treatment = new Treatment
        {
            Id = "external-insulin",
            EventType = "External Insulin",
            Mills = 1700000000000,
            Insulin = 10.0,
            EnteredBy = "Trio"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var bolus = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(10.0);
    }

    [Fact]
    public async Task DecomposeAsync_Exercise_ProducesExerciseSpanNotNote()
    {
        var treatment = new Treatment
        {
            Id = "exercise-1",
            EventType = "Exercise",
            Mills = 1700000000000,
            Notes = "30 min run",
            EnteredBy = "manual"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var span = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<StateSpan>().Subject;
        span.Category.Should().Be(StateSpanCategory.Exercise);
        span.Metadata.TryReadString("notes").Should().Be("30 min run");
    }

    [Fact]
    public async Task DecomposeAsync_ComboBolus_ProducesBolusAndCarbIntake()
    {
        var treatment = new Treatment
        {
            Id = "combo-1",
            EventType = "Combo Bolus",
            Mills = 1700000000000,
            Insulin = 4.0,
            Carbs = 30,
            EnteredBy = "pump"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Snack Bolus")]
    [InlineData("Combo Bolus")]
    public async Task DecomposeAsync_MealBolusCarryingOnlyCarbs_ProducesCarbIntakeOnly(string eventType)
    {
        // AAPS uploads the carbs half of a meal as a "Meal Bolus" with no insulin field
        var treatment = new Treatment
        {
            Id = "meal-carbs-only",
            EventType = eventType,
            Mills = 1700000000000,
            Carbs = 60,
            EnteredBy = "AAPS",
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.Bolus>().Should().BeEmpty("a zero-unit bolus is not a dose");
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().ContainSingle().Which.Carbs.Should().Be(60);
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Snack Bolus")]
    [InlineData("Combo Bolus")]
    public async Task DecomposeAsync_MealBolusCarryingOnlyInsulin_ProducesBolusOnly(string eventType)
    {
        // AAPS uploads the insulin half of a meal as a "Meal Bolus" with no carbs field
        var treatment = new Treatment
        {
            Id = "meal-insulin-only",
            EventType = eventType,
            Mills = 1700000000000,
            Insulin = 5.85,
            EnteredBy = "AAPS",
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().BeEmpty("a zero-gram carb intake is not a meal");
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().ContainSingle().Which.Insulin.Should().Be(5.85);
    }

    /// <summary>
    /// A meal entered in Nocturne and backfilled with its bolus's legacy id has carbs stored with no
    /// legacy id; the treatment's carbs update that carb intake rather than insert one beside it.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_MealWhoseStoredCarbsHaveNoLegacyId_UpdatesThemInPlace()
    {
        var factory = new TestNocturneDbContextFactory(_context);
        var group = Guid.CreateVersion7();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime;
        await new BolusRepository(factory, Mock.Of<IDuplicateLinker>(), new AuditContext(), NullLogger<BolusRepository>.Instance)
            .CreateAsync(new V4Models.Bolus { LegacyId = "native-meal", Timestamp = at, Insulin = 2, CorrelationId = group }, WriteOrigin.Live);
        var stored = await new CarbIntakeRepository(factory, Mock.Of<IDuplicateLinker>(), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance)
            .CreateAsync(new V4Models.CarbIntake { Timestamp = at, Carbs = 20, CorrelationId = group }, WriteOrigin.Live);

        await _decomposer.DecomposeOneAsync(
            new Treatment { Id = "native-meal", EventType = "Meal Bolus", Mills = 1700000000000, Insulin = 2, Carbs = 35 },
            WriteOrigin.Backfill);

        var carbs = await _context.CarbIntakes.AsNoTracking().ToListAsync();
        carbs.Should().ContainSingle();
        (carbs[0].Id, carbs[0].Carbs, carbs[0].LegacyId).Should().Be((stored.Id, 35.0, "native-meal"));
    }

    [Fact]
    public async Task DecomposeAsync_MealBolusUnderATempBasalLegacyId_WritesNothing()
    {
        // AAPS holds a temp basal it read with insulin as a bolus under the temp basal's identifier
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("syn-temp-basal", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V4Models.TempBasal { Id = Guid.CreateVersion7(), LegacyId = "syn-temp-basal", Rate = 1.25 });
        var phantom = new Treatment
        {
            Id = "syn-temp-basal",
            EventType = "Meal Bolus",
            Mills = 1700000000000,
            Insulin = 0.0014756944,
            BolusType = "NORMAL",
        };

        var result = await _decomposer.DecomposeOneAsync(phantom, WriteOrigin.Live);

        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
        result.SkippedUnsupported.Should().Be(1);
        _context.Boluses.Should().BeEmpty();
        _context.CarbIntakes.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_MealBolusWithNullInsulinAndNullCarbs_ProducesBothZeroed()
    {
        // Arrange - a Meal Bolus carrying neither half keeps both, so the record still round-trips
        var treatment = new Treatment
        {
            Id = "meal-no-data",
            EventType = "Meal Bolus",
            Mills = 1700000000000
            // Insulin=null, Carbs=null
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);

        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        bolus.Insulin.Should().Be(0, "null insulin defaults to 0 in mapping");

        var carb = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();
        carb.Carbs.Should().Be(0, "null carbs defaults to 0 in mapping");
    }

    #endregion

    #region Bolus Wizard Combinations

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithCarbsButNoInsulin_ProducesBolusCalcOnly()
    {
        // Arrange - Bolus Wizard + carbs > 0 but no insulin.
        // Override rule requires BOTH insulin > 0 AND carbs > 0, so only BolusCalc is produced.
        var treatment = new Treatment
        {
            Id = "wizard-carbs-only",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Carbs = 25,
            BloodGlucoseInput = 150
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - Bolus Wizard sets produceBolusCalc. No insulin means no Bolus.
        // Override doesn't fire (needs both). CarbIntake not produced.
        result.CreatedRecords.OfType<V4Models.BolusCalculation>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().BeEmpty();
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithInsulinAndCarbs_ProducesAllThree()
    {
        // Arrange - override rule fires: insulin + carbs both > 0
        var treatment = new Treatment
        {
            Id = "wizard-all-three",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Insulin = 4.0,
            Carbs = 30,
            BloodGlucoseInput = 180
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert - BolusCalc + Bolus (from wizard + insulin) + CarbIntake (from override rule)
        result.CreatedRecords.OfType<V4Models.BolusCalculation>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.CarbIntake>().Should().HaveCount(1);
    }

    [Fact]
    public async Task DecomposeAsync_BolusWizardNoInsulinNoCarbs_ProducesBolusCalcOnly()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "wizard-calc-only",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            BloodGlucoseInput = 90,
            InsulinOnBoard = 2.5
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<V4Models.BolusCalculation>();
    }

    #endregion

    #region Idempotency - Additional Types

    [Fact]
    public async Task DecomposeAsync_BGCheckTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "idempotent-bgcheck",
            EventType = "BG Check",
            Mills = 1700000000000,
            Glucose = 120,
            GlucoseType = "Finger",
            Units = "mg/dl"
        };

        var first = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        first.CreatedRecords.Should().HaveCount(1);

        treatment.Glucose = 125;
        var second = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        second.CreatedRecords.Should().BeEmpty();
        second.UpdatedRecords.Should().HaveCount(1);
        var updated = second.UpdatedRecords[0].Should().BeOfType<V4Models.BGCheck>().Subject;
        updated.Glucose.Should().Be(125);
    }

    [Fact]
    public async Task DecomposeAsync_NoteTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        var treatment = new Treatment
        {
            Id = "idempotent-note",
            EventType = "Note",
            Mills = 1700000000000,
            Notes = "Original note"
        };

        var first = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        first.CreatedRecords.Should().HaveCount(1);

        treatment.Notes = "Updated note";
        var second = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        second.CreatedRecords.Should().BeEmpty();
        second.UpdatedRecords.Should().HaveCount(1);
        var updated = second.UpdatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        updated.Text.Should().Be("Updated note");
    }

    [Fact]
    public async Task DecomposeAsync_BolusCalculationTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        var treatment = new Treatment
        {
            Id = "idempotent-calc",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            BloodGlucoseInput = 150
        };

        var first = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        first.CreatedRecords.Should().HaveCount(1);

        treatment.BloodGlucoseInput = 180;
        var second = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        second.CreatedRecords.Should().BeEmpty();
        second.UpdatedRecords.Should().HaveCount(1);
    }

    [Fact]
    public async Task DecomposeAsync_IdenticalNullIdTreatments_DedupViaSyntheticId()
    {
        // Two byte-identical null-id treatments at the same time are genuine duplicates
        // (e.g. an identifier-less re-upload) and now collapse via the synthetic LegacyId.
        Treatment Make() => new()
        {
            Id = null,
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 2.0
        };

        var first = await _decomposer.DecomposeOneAsync(Make(), WriteOrigin.Live);
        var second = await _decomposer.DecomposeOneAsync(Make(), WriteOrigin.Live);

        first.CreatedRecords.Should().HaveCount(1);
        first.UpdatedRecords.Should().BeEmpty();
        second.CreatedRecords.Should().BeEmpty();
        second.UnchangedRecords.Should().HaveCount(1, "an identical re-upload finds its row already holding it");
    }

    #endregion

    #region EventType Whitespace Handling

    [Fact]
    public async Task DecomposeAsync_EventTypeWithLeadingTrailingSpaces_TrimsAndMatches()
    {
        // Arrange - TreatmentDecomposer.Trim()'s the EventType
        var treatment = new Treatment
        {
            Id = "trimmed-event",
            EventType = "  Correction Bolus  ",
            Mills = 1700000000000,
            Insulin = 2.0
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.OfType<V4Models.Bolus>().Should().HaveCount(1);
    }

    #endregion

    #region ProfileSwitch EndMills Calculation

    [Fact]
    public async Task DecomposeAsync_ProfileSwitchWithDuration_CalculatesEndMills()
    {
        var treatment = new Treatment
        {
            Id = "profile-duration",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Night",
            DurationOnWire = 120, // 120 minutes
            EnteredBy = "AAPS"
        };

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var stored = await _context.ProfileActivations.SingleAsync(a => a.LegacyId == "profile-duration");
        stored.RequestedDurationMs.Should().Be(120 * 60 * 1000);
        stored.EndTimestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000 + (120 * 60 * 1000)).UtcDateTime);
    }

    [Fact]
    public async Task DecomposeAsync_ProfileSwitchWithNullDuration_HasNullEndMills()
    {
        var treatment = new Treatment
        {
            Id = "profile-no-duration",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Default"
        };

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var stored = await _context.ProfileActivations.SingleAsync(a => a.LegacyId == "profile-no-duration");
        stored.RequestedDurationMs.Should().BeNull();
        stored.EndTimestamp.Should().BeNull();
    }

    #endregion

    #region Override EndMills Calculation

    [Theory]
    [InlineData(60, null)]
    [InlineData(null, 3_600_000L)]
    public async Task DecomposeAsync_OverrideWithDuration_CalculatesEndMills(int? minutes, long? milliseconds)
    {
        var treatment = new Treatment
        {
            Id = "override-duration",
            EventType = "Temporary Override",
            Mills = 1700000000000,
            Duration = minutes,
            DurationInMilliseconds = milliseconds,
            Reason = "Eating Soon"
        };

        var expectedStateSpan = new StateSpan { Id = "ss-3", Category = StateSpanCategory.Override };
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.EndMills == 1700000000000 + (60 * 60 * 1000)),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region Served span fields

    [Theory]
    [InlineData("Temporary Override")]
    [InlineData("Temporary Target")]
    public async Task DecomposeAsync_SpanTreatmentWithNotes_KeepsThemOnTheSpanAndWritesNoNote(string eventType)
    {
        var treatment = new Treatment
        {
            Id = $"span-notes-{eventType}",
            EventType = eventType,
            Mills = 1700000000000,
            Duration = 30,
            Profile = "Weekend",
            Reason = "Synthetic",
            Notes = "Synthetic note",
            SyncIdentifier = "synthetic-sync",
        };
        StateSpan? written = null;
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<StateSpan, WriteOrigin, CancellationToken>((span, _, _) => written = span)
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().ContainSingle().Which.Should().BeOfType<StateSpan>();
        result.CreatedRecords.OfType<V4Models.Note>().Should().BeEmpty();
        written!.Metadata!["notes"].Should().Be("Synthetic note");
        written.Metadata!["syncIdentifier"].Should().Be("synthetic-sync");
    }

    [Fact]
    public async Task DecomposeAsync_ProfileSwitchWithNotes_KeepsThemOnTheActivationAndWritesNoNote()
    {
        var treatment = new Treatment
        {
            Id = "switch-notes",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Duration = 30,
            Profile = "Weekend",
            Notes = "Synthetic note",
            SyncIdentifier = "synthetic-sync",
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var activation = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.ProfileActivation>().Subject;
        result.CreatedRecords.OfType<V4Models.Note>().Should().BeEmpty();
        var served = LegacyTreatmentTables.ProjectProfileActivation(activation);
        served.Notes.Should().Be("Synthetic note");
        served.SyncIdentifier.Should().Be("synthetic-sync");
    }

    [Fact]
    public async Task DecomposeAsync_LoopOverride_KeepsCorrectionRangeAndRemoteAddressAsUploaded()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """
            {"_id":"loop-override","eventType":"Temporary Override","mills":1700000000000,"duration":60,
             "reason":"Running","correctionRange":[140,160],"remoteAddress":"synthetic-remote"}
            """)!;
        StateSpan? written = null;
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<StateSpan, WriteOrigin, CancellationToken>((span, _, _) => written = span)
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        JsonSerializer.Serialize(written!.Metadata!["correctionRange"]).Should().Be("[140,160]");
        JsonSerializer.Serialize(written.Metadata!["remoteAddress"]).Should().Be("\"synthetic-remote\"");
    }

    #endregion

    #region Parse Helpers - Unknown Values

    [Fact]
    public void ParseBolusType_UnknownNonEmpty_ReturnsNull()
    {
        TreatmentDecomposer.ParseBolusType("extended").Should().BeNull();
    }

    [Fact]
    public void ParseGlucoseType_UnknownNonEmpty_ReturnsNull()
    {
        TreatmentDecomposer.ParseGlucoseType("Interstitial").Should().BeNull();
    }

    [Fact]
    public void ParseGlucoseType_EmptyString_ReturnsNull()
    {
        TreatmentDecomposer.ParseGlucoseType("").Should().BeNull();
    }

    #endregion

    #region Bolus Default Values

    [Fact]
    public void MapToBolus_NullInsulin_DefaultsToZero()
    {
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment { Id = "null-insulin-bolus", Mills = 1700000000000 };

        var bolus = TreatmentDecomposer.MapToBolus(treatment, correlationId);
        bolus.Insulin.Should().Be(0);
    }

    [Fact]
    public void MapToBolus_NullAutomatic_DefaultsToFalse()
    {
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment { Id = "null-auto-bolus", Mills = 1700000000000, Insulin = 3.0 };

        var bolus = TreatmentDecomposer.MapToBolus(treatment, correlationId);
        bolus.Automatic.Should().BeFalse();
    }

    [Fact]
    public void MapToBolus_NullPumpId_DefaultsToNull()
    {
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment { Id = "null-pump", Mills = 1700000000000, Insulin = 3.0 };

        var bolus = TreatmentDecomposer.MapToBolus(treatment, correlationId);
        bolus.PumpRecordId.Should().BeNull();
    }

    [Fact]
    public void MapToCarbIntake_NullCarbs_DefaultsToZero()
    {
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment { Id = "null-carbs", Mills = 1700000000000 };

        var carbIntake = TreatmentDecomposer.MapToCarbIntake(treatment, correlationId);
        carbIntake.Carbs.Should().Be(0);
    }

    [Fact]
    public void MapToBGCheck_NullGlucoseAndMgdl_DefaultsToZero()
    {
        var correlationId = Guid.CreateVersion7();
        var treatment = new Treatment { Id = "null-glucose", Mills = 1700000000000 };

        var bgCheck = TreatmentDecomposer.MapToBGCheck(treatment, correlationId);
        bgCheck.Glucose.Should().Be(0);
        bgCheck.Mgdl.Should().Be(0);
    }

    #endregion

    #region Device Event Case Insensitivity

    [Theory]
    [InlineData("site change")]
    [InlineData("SITE CHANGE")]
    [InlineData("Site Change")]
    public async Task DecomposeAsync_DeviceEventCaseInsensitive_CreatesDeviceEvent(string eventType)
    {
        // DeviceEventTypeMap uses StringComparer.OrdinalIgnoreCase
        var treatment = new Treatment
        {
            Id = $"device-case-{eventType.GetHashCode()}",
            EventType = eventType,
            Mills = 1700000000000
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.Should().HaveCount(1);
        var de = result.CreatedRecords[0].Should().BeOfType<V4Models.DeviceEvent>().Subject;
        de.EventType.Should().Be(DeviceEventType.SiteChange);
    }

    #endregion

    #region Correlation ID Consistency

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithInsulinAndCarbs_AllShareCorrelationId()
    {
        var treatment = new Treatment
        {
            Id = "corr-all-three",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Insulin = 5.0,
            Carbs = 30,
            BloodGlucoseInput = 200
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var calc = result.CreatedRecords.OfType<V4Models.BolusCalculation>().Single();
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        var carb = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();

        calc.CorrelationId.Should().Be(result.CorrelationId);
        bolus.CorrelationId.Should().Be(result.CorrelationId);
        carb.CorrelationId.Should().Be(result.CorrelationId);
    }

    #endregion

    #region FK Linking: Bolus -> BolusCalculation, CarbIntake -> Bolus

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithInsulin_SetsBolusCalculationIdOnBolus()
    {
        // Arrange - Bolus Wizard with insulin should produce a BolusCalculation and a Bolus,
        // and the Bolus should have its BolusCalculationId set to the BolusCalculation's ID
        var treatment = new Treatment
        {
            Id = "wizard-fk-link-1",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Insulin = 4.0,
            BloodGlucoseInput = 180,
            BloodGlucoseInputSource = "Sensor",
            InsulinOnBoard = 1.5
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolusCalc = result.CreatedRecords.OfType<V4Models.BolusCalculation>().Single();
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();

        bolus.BolusCalculationId.Should().Be(bolusCalc.Id,
            "the Bolus should be linked to the BolusCalculation that produced it");
        bolusCalc.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task DecomposeAsync_MealBolus_SharesCorrelationId()
    {
        // Arrange - Meal Bolus with insulin and carbs should produce a Bolus and a CarbIntake,
        // and both should share the same CorrelationId so the pair can be rejoined downstream.
        var treatment = new Treatment
        {
            Id = "meal-fk-link-1",
            EventType = "Meal Bolus",
            Mills = 1700000000000,
            Insulin = 5.5,
            Carbs = 45,
            EnteredBy = "xDrip+",
            DataSource = "manual"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        var carbIntake = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();

        carbIntake.CorrelationId.Should().Be(bolus.CorrelationId,
            "the CarbIntake and Bolus should share a CorrelationId so they can be paired downstream");
        carbIntake.CorrelationId.Should().NotBe(Guid.Empty);
        bolus.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task DecomposeAsync_BolusWizardWithInsulinAndCarbs_SetsAllFKs()
    {
        // Arrange - Bolus Wizard with insulin AND carbs triggers the override rule,
        // producing BolusCalculation + Bolus + CarbIntake. All FKs should be set.
        var treatment = new Treatment
        {
            Id = "wizard-all-fks",
            EventType = "Bolus Wizard",
            Mills = 1700000000000,
            Insulin = 4.0,
            Carbs = 30,
            BloodGlucoseInput = 180
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolusCalc = result.CreatedRecords.OfType<V4Models.BolusCalculation>().Single();
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        var carbIntake = result.CreatedRecords.OfType<V4Models.CarbIntake>().Single();

        bolus.BolusCalculationId.Should().Be(bolusCalc.Id,
            "Bolus should link to its BolusCalculation");
        carbIntake.CorrelationId.Should().Be(bolus.CorrelationId,
            "CarbIntake should share a CorrelationId with its Bolus");
        carbIntake.CorrelationId.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task DecomposeAsync_CorrectionBolusOnly_DoesNotSetBolusCalculationId()
    {
        // Arrange - Correction Bolus produces only a Bolus, no BolusCalculation
        var treatment = new Treatment
        {
            Id = "correction-no-calc-fk",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        bolus.BolusCalculationId.Should().BeNull(
            "no BolusCalculation was produced, so Bolus.BolusCalculationId should remain null");
    }

    #endregion

    #region Announcement with IsAnnouncement property

    [Fact]
    public async Task DecomposeAsync_NoteWithIsAnnouncementTrue_SetsIsAnnouncementTrue()
    {
        // Arrange - a Note event type but with IsAnnouncement=true on the treatment
        var treatment = new Treatment
        {
            Id = "note-with-flag",
            EventType = "Note",
            Mills = 1700000000000,
            Notes = "Important message",
            IsAnnouncement = true
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var note = result.CreatedRecords[0].Should().BeOfType<V4Models.Note>().Subject;
        note.IsAnnouncement.Should().BeTrue("the treatment's IsAnnouncement flag should be respected");
    }

    #endregion

    #region Device Events → DeviceEvent

    [Theory]
    [InlineData("Site Change", DeviceEventType.SiteChange)]
    [InlineData("Sensor Start", DeviceEventType.SensorStart)]
    [InlineData("Sensor Change", DeviceEventType.SensorChange)]
    [InlineData("Sensor Stop", DeviceEventType.SensorStop)]
    [InlineData("Insulin Change", DeviceEventType.InsulinChange)]
    [InlineData("Pump Battery Change", DeviceEventType.PumpBatteryChange)]
    [InlineData("Pod Change", DeviceEventType.PodChange)]
    [InlineData("Reservoir Change", DeviceEventType.ReservoirChange)]
    [InlineData("Cannula Change", DeviceEventType.CannulaChange)]
    [InlineData("Transmitter Sensor Insert", DeviceEventType.TransmitterSensorInsert)]
    [InlineData("Pump Suspend", DeviceEventType.PumpSuspend)]
    [InlineData("Pump Resume", DeviceEventType.PumpResume)]
    public async Task DecomposeAsync_DeviceEventTypes_CreatesDeviceEvent(string eventType, DeviceEventType expectedType)
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = $"device-event-{eventType.GetHashCode()}",
            EventType = eventType,
            Mills = 1700000000000,
            Notes = "Test device event",
            EnteredBy = "xDrip+",
            DataSource = "manual",
            UtcOffset = -300
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — the device event keeps its notes itself, with no Note beside it
        result.CreatedRecords.OfType<V4Models.DeviceEvent>().Should().HaveCount(1);
        result.CreatedRecords.OfType<V4Models.Note>().Should().BeEmpty();
        var deviceEvent = result.CreatedRecords.OfType<V4Models.DeviceEvent>().Single();
        deviceEvent.LegacyId.Should().Be(treatment.Id);
        deviceEvent.Mills.Should().Be(1700000000000);
        deviceEvent.EventType.Should().Be(expectedType);
        deviceEvent.Notes.Should().Be("Test device event");
        deviceEvent.Device.Should().Be("xDrip+");
        deviceEvent.DataSource.Should().Be("manual");
        deviceEvent.UtcOffset.Should().Be(-300);
        deviceEvent.CorrelationId.Should().Be(result.CorrelationId);
    }

    [Fact]
    public async Task DecomposeAsync_SiteChangeTwice_UpdatesInsteadOfCreatingDuplicate()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "idempotent-site-change",
            EventType = "Site Change",
            Mills = 1700000000000,
            Notes = "Right arm"
        };

        // Act - first call creates the DeviceEvent, which keeps its notes itself
        var firstResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        firstResult.CreatedRecords.Should().ContainSingle().Which.Should().BeOfType<V4Models.DeviceEvent>();
        firstResult.UpdatedRecords.Should().BeEmpty();

        // Modify notes
        treatment.Notes = "Left arm";

        // Act - second call should update both
        var secondResult = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — the DeviceEvent updated
        secondResult.CreatedRecords.Should().BeEmpty();
        secondResult.UpdatedRecords.Should().ContainSingle();

        var updated = secondResult.UpdatedRecords.OfType<V4Models.DeviceEvent>().Single();
        updated.LegacyId.Should().Be("idempotent-site-change");
        updated.Notes.Should().Be("Left arm");
    }

    [Fact]
    public async Task DecomposeAsync_DeviceEventWithNullNotes_MapsNullNotes()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "sensor-start-no-notes",
            EventType = "Sensor Start",
            Mills = 1700000000000,
            Notes = null
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var deviceEvent = result.CreatedRecords[0].Should().BeOfType<V4Models.DeviceEvent>().Subject;
        deviceEvent.Notes.Should().BeNull();
    }

    #endregion

    #region Pump Suspend/Resume → DeviceEvent + PumpMode StateSpan

    [Fact]
    public async Task DecomposeAsync_PumpSuspend_CreatesDeviceEventAndOpensSuspendedStateSpan()
    {
        // Arrange
        var expectedStateSpan = new StateSpan
        {
            Id = "ss-pump-suspend",
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime,
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        var treatment = new Treatment
        {
            Id = "pump-suspend-1",
            EventType = "Pump Suspend",
            Mills = 1700000000000,
            Notes = "User suspended pump",
            EnteredBy = "AAPS",
            DataSource = "nightscout",
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — DeviceEvent + StateSpan; the device event keeps its notes itself
        var deviceEvent = result.CreatedRecords.OfType<V4Models.DeviceEvent>().Single();
        deviceEvent.EventType.Should().Be(DeviceEventType.PumpSuspend);
        deviceEvent.LegacyId.Should().Be("pump-suspend-1");

        result.CreatedRecords.OfType<V4Models.Note>().Should().BeEmpty();

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.Category == StateSpanCategory.PumpMode
                    && ss.State == "Suspended"
                    && ss.EndTimestamp == null
                    && ss.OriginalId == "pump-suspended-tx:pump-suspend-1"),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecomposeAsync_PumpResume_ClosesOpenSuspendedStateSpan()
    {
        // Arrange — an open Suspended state span exists
        var openSpan = new StateSpan
        {
            Id = "ss-open-suspend",
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1699999990000).UtcDateTime,
            EndTimestamp = null,
        };

        _stateSpanServiceMock
            .Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(),
                null, null, null, true,
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { openSpan });

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan ss, WriteOrigin _, CancellationToken _) => ss);

        var treatment = new Treatment
        {
            Id = "pump-resume-1",
            EventType = "Pump Resume",
            Mills = 1700000000000,
            Notes = "User resumed pump",
            EnteredBy = "AAPS",
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — DeviceEvent created, StateSpan closed
        var deviceEvent = result.CreatedRecords.OfType<V4Models.DeviceEvent>().Single();
        deviceEvent.EventType.Should().Be(DeviceEventType.PumpResume);

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.Id == "ss-open-suspend"
                    && ss.EndTimestamp == DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        result.UpdatedRecords.OfType<StateSpan>().Should().Contain(ss => ss.Id == "ss-open-suspend");
    }

    [Fact]
    public async Task DecomposeAsync_PumpResume_NoOpenSpan_CreatesDeviceEventOnly()
    {
        // Arrange — no open state span
        _stateSpanServiceMock
            .Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(),
                null, null, null, true,
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<StateSpan>());

        var treatment = new Treatment
        {
            Id = "pump-resume-no-span",
            EventType = "Pump Resume",
            Mills = 1700000000000,
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — DeviceEvent created, no StateSpan upserted
        result.CreatedRecords.OfType<V4Models.DeviceEvent>().Should().HaveCount(1);

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region Temporary Target → Delegates to IStateSpanService

    [Fact]
    public async Task DecomposeAsync_TemporaryTarget_DelegatesToStateSpanService()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "temptarget-1",
            EventType = "Temporary Target",
            Mills = 1700000000000,
            Duration = 60,
            TargetTop = 80,
            TargetBottom = 80,
            Reason = "Eating Soon",
            Units = "mg/dl",
            EnteredBy = "AAPS"
        };

        var expectedStateSpan = new StateSpan
        {
            Id = "state-span-tt-1",
            Category = StateSpanCategory.TemporaryTarget,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        result.CreatedRecords[0].Should().BeOfType<StateSpan>();

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.Category == StateSpanCategory.TemporaryTarget
                    && ss.State == "Active"
                    && ss.StartMills == 1700000000000
                    && ss.EndMills == 1700000000000 + (60 * 60 * 1000)
                    && ss.OriginalId == "temptarget-1"
                    && ss.Metadata != null
                    && ss.Metadata.ContainsKey("targetTop")
                    && ss.Metadata.ContainsKey("targetBottom")
                    && ss.Metadata.ContainsKey("reason")
                    && ss.Metadata.ContainsKey("units")
                    && ss.Metadata.ContainsKey("enteredBy")),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(60.0, true)]
    [InlineData(null, false)]
    public async Task DecomposeAsync_TemporaryTarget_KeepsOnlyADurationTheUploadSent(double? sent, bool kept)
    {
        var treatment = new Treatment
        {
            Id = "temptarget-duration",
            EventType = "Temporary Target",
            Mills = 1700000000000,
            DurationOnWire = sent,
            TargetTop = 80,
            TargetBottom = 80,
            EnteredBy = "AAPS"
        };
        StateSpan? written = null;
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<StateSpan, WriteOrigin, CancellationToken>((span, _, _) => written = span)
            .ReturnsAsync(new StateSpan { Id = "state-span-tt-2", Category = StateSpanCategory.TemporaryTarget });

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        written!.Metadata!.ContainsKey(StateSpanMetadataExtensions.UploadedDurationKey).Should().Be(kept);
        if (kept)
            written.Metadata![StateSpanMetadataExtensions.UploadedDurationKey].Should().Be(60.0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30.0)]
    public async Task DecomposeAsync_TemporaryTargetCancel_CreatesSpanWithCancelledState(double? duration)
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "temptarget-cancel-1",
            EventType = "Temporary Target Cancel",
            Mills = 1700000000000,
            Duration = duration,
            EnteredBy = "AAPS"
        };

        var expectedStateSpan = new StateSpan
        {
            Id = "state-span-tt-cancel",
            Category = StateSpanCategory.TemporaryTarget,
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);

        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.Category == StateSpanCategory.TemporaryTarget
                    && ss.State == "Cancelled"
                    && ss.EndTimestamp == null),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecomposeAsync_TemporaryTargetZeroDuration_IsCancelled()
    {
        // Arrange - a temp target with duration=0 is a cancel event
        var treatment = new Treatment
        {
            Id = "temptarget-zero-dur",
            EventType = "Temporary Target",
            Mills = 1700000000000,
            Duration = 0,
            EnteredBy = "AAPS"
        };

        var expectedStateSpan = new StateSpan
        {
            Id = "state-span-tt-zero",
            Category = StateSpanCategory.TemporaryTarget,
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedStateSpan);

        // Act
        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(
                It.Is<StateSpan>(ss =>
                    ss.State == "Cancelled"
                    && ss.EndTimestamp == null),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("Temporary Target", -5.0, null)]
    [InlineData("Temporary Target", null, -300_000L)]
    [InlineData("Temporary Target Cancel ", 30.0, null)]
    public async Task DecomposeAsync_TemporaryTargetThatNeverRuns_IsCancelled(string eventType, double? minutes, long? milliseconds)
    {
        (await DecomposedSpanAsync(eventType, minutes, milliseconds)).State.Should().Be("Cancelled");
    }

    [Theory]
    [InlineData(-5.0, null, 0)]
    [InlineData(null, -300_000L, 0)]
    [InlineData(5.0, -1L, 5)]
    [InlineData(-5.0, 300_000L, 5)]
    [InlineData(0.0, null, null)]
    [InlineData(null, null, null)]
    public async Task DecomposeAsync_TemporaryOverride_EndsByItsLengthAndRunsOnWithNone(double? minutes, long? milliseconds, int? endsAfter)
    {
        var span = await DecomposedSpanAsync("Temporary Override", minutes, milliseconds);

        span.EndTimestamp.Should().Be(endsAfter is { } length ? span.StartTimestamp.AddMinutes(length) : null);
    }

    private async Task<StateSpan> DecomposedSpanAsync(string eventType, double? minutes, long? milliseconds)
    {
        StateSpan? written = null;
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((StateSpan span, WriteOrigin _, CancellationToken _) => written = span)
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        await _decomposer.DecomposeOneAsync(
            new Treatment
            {
                Id = "sent-length",
                EventType = eventType,
                Mills = 1700000000000,
                Duration = minutes,
                DurationInMilliseconds = milliseconds,
            },
            WriteOrigin.Live);

        return written!;
    }

    #endregion

    #region LoopOverridePreset Duration Conversion

    [Fact]
    public void LoopOverridePreset_DurationMinutes_ConvertsSecondsToMinutes()
    {
        var preset = new LoopOverridePreset { Duration = 3600 }; // 1 hour in seconds
        preset.DurationMinutes.Should().Be(60); // 60 minutes
    }

    [Fact]
    public void LoopOverridePreset_DurationMinutes_NullWhenDurationNull()
    {
        var preset = new LoopOverridePreset { Duration = null };
        preset.DurationMinutes.Should().BeNull();
    }

    #endregion

    #region AAPS Correction Bolus Classification

    [Fact]
    public async Task DecomposeAsync_AapsCorrectionBolus_CreatesAlgorithmBolus()
    {
        // Arrange — AAPS "Correction Bolus" with app = "AAPS" is always an algorithm-delivered SMB
        var treatment = new Treatment
        {
            Id = "aaps-smb-bolus-1",
            EventType = "Correction Bolus",
            Mills = 1775994909183,
            Insulin = 0.2,
            UtcOffset = 0,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["app"] = "AAPS"
            }
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var bolus = result.CreatedRecords[0].Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Insulin.Should().Be(0.2);
        bolus.Kind.Should().Be(V4Models.BolusKind.Algorithm);
        bolus.Automatic.Should().BeTrue();
    }

    [Fact]
    public async Task DecomposeAsync_NonAapsCorrectionBolus_CreatesManualBolus()
    {
        // Arrange — "Correction Bolus" without app = "AAPS" stays manual (could be xDrip+, Spike, etc.)
        var treatment = new Treatment
        {
            Id = "other-correction-1",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 1.5,
            UtcOffset = 0,
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        result.CreatedRecords.Should().HaveCount(1);
        var bolus = result.CreatedRecords[0].Should().BeOfType<V4Models.Bolus>().Subject;
        bolus.Kind.Should().Be(V4Models.BolusKind.Manual);
        bolus.Automatic.Should().BeFalse();
    }

    [Fact]
    public async Task DecomposeAsync_DeviceEvent_GetsDeviceIdFromPumpInfo()
    {
        // Arrange
        var expectedDeviceId = Guid.CreateVersion7();
        _deviceServiceMock
            .Setup(s => s.ResolveAsync(
                V4Models.DeviceCategory.InsulinPump,
                "Insulet",
                "Omnipod 5",
                1700000000000,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedDeviceId);

        var treatment = new Treatment
        {
            Id = "device-event-fk-1",
            EventType = "Site Change",
            Mills = 1700000000000,
            PumpType = "Insulet",
            PumpSerial = "Omnipod 5"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var deviceEvent = result.CreatedRecords.OfType<V4Models.DeviceEvent>().Single();
        deviceEvent.DeviceId.Should().Be(expectedDeviceId);
    }

    [Fact]
    public async Task DecomposeAsync_Bolus_GetsPatientDeviceId()
    {
        // Arrange
        var expectedDeviceId = Guid.CreateVersion7();
        var expectedPatientDeviceId = Guid.CreateVersion7();

        _deviceServiceMock
            .Setup(s => s.ResolveAsync(
                V4Models.DeviceCategory.InsulinPump,
                "Insulet",
                "Omnipod 5",
                1700000000000,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedDeviceId);

        _deviceServiceMock.Links()
            .Setup(l => l.Resolve(expectedDeviceId, 1700000000000))
            .Returns(expectedPatientDeviceId);

        var treatment = new Treatment
        {
            Id = "bolus-patient-device-1",
            EventType = "Correction Bolus",
            Mills = 1700000000000,
            Insulin = 3.0,
            PumpType = "Insulet",
            PumpSerial = "Omnipod 5"
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        bolus.PatientDeviceId.Should().Be(expectedPatientDeviceId);
    }

    /// <summary>
    /// A re-resolution that has since become ambiguous returns no patient device; the stored link is
    /// carried onto the re-send before the category fallback stamps what is still unattributed.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_ReDecomposedBolusResolvingNone_KeepsTheStoredPatientDeviceOverTheFallback()
    {
        var stored = Guid.CreateVersion7();
        var fallback = Guid.CreateVersion7();
        _deviceServiceMock.Links()
            .SetupSequence(l => l.Resolve(It.IsAny<Guid?>(), It.IsAny<long>()))
            .Returns(stored)
            .Returns((Guid?)null);
        _stamperMock
            .Setup(s => s.StampAsync(It.IsAny<IReadOnlyList<V4Models.IDeviceAttributed>>(), It.IsAny<IReadOnlyList<V4Models.DeviceCategory>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<V4Models.IDeviceAttributed> records, IReadOnlyList<V4Models.DeviceCategory> _, string? _, CancellationToken _) =>
            {
                foreach (var record in records.Where(r => r.PatientDeviceId is null))
                    record.PatientDeviceId = fallback;
            })
            .Returns(Task.CompletedTask);
        var treatment = new Treatment { Id = "bolus-kept-attribution", EventType = "Correction Bolus", Mills = 1700000000000, Insulin = 3.0 };

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.StoredRecords.OfType<V4Models.Bolus>().Single().PatientDeviceId.Should().Be(stored);
    }

    [Fact]
    public async Task DecomposeAsync_ReDecomposedBolus_TakesAFreshResolutionOverTheStoredOne()
    {
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        _deviceServiceMock.Links()
            .SetupSequence(l => l.Resolve(It.IsAny<Guid?>(), It.IsAny<long>()))
            .Returns(first)
            .Returns(second);
        var treatment = new Treatment { Id = "bolus-reattribution", EventType = "Correction Bolus", Mills = 1700000000000, Insulin = 3.0 };

        await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.UpdatedRecords.OfType<V4Models.Bolus>().Single().PatientDeviceId.Should().Be(second);
    }

    #endregion

    #region ReadAapsInsulin

    [Fact]
    public void ReadAapsInsulin_ValidIcfg_ReturnsContext()
    {
        // Arrange — Lyumjev U200 with 8.8h DIA, 45min peak
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "Lyumjev 45m 8.8h U200",
            insulinEndTime = 31680000L,   // 8.8 hours in ms
            insulinPeakTime = 2700000L,   // 45 minutes in ms
            concentration = 2.0
        });

        var treatment = new Treatment
        {
            Id = "icfg-valid",
            Mills = 1700000000000,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgJson
            }
        };

        // Act
        var ctx = AapsInsulin.Read(treatment);

        // Assert
        ctx.Should().NotBeNull();
        ctx!.InsulinName.Should().Be("Lyumjev 45m 8.8h U200");
        ctx.Dia.Should().BeApproximately(8.8, 0.01);
        ctx.Peak.Should().Be(45);
        ctx.Concentration.Should().Be(200);
        ctx.Curve.Should().BeNull("AAPS sends no curve");
        ctx.PatientInsulinId.Should().Be(Guid.Empty);
    }

    [Fact]
    public void ReadAapsInsulin_NoAdditionalProperties_ReturnsNull()
    {
        var treatment = new Treatment
        {
            Id = "icfg-no-props",
            Mills = 1700000000000,
            AdditionalProperties = null
        };

        AapsInsulin.Read(treatment).Should().BeNull();
    }

    [Fact]
    public void ReadAapsInsulin_MalformedIcfg_ReturnsNull()
    {
        // icfg is a string instead of an object
        var icfgElement = JsonSerializer.SerializeToElement("not-json");

        var treatment = new Treatment
        {
            Id = "icfg-malformed",
            Mills = 1700000000000,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgElement
            }
        };

        AapsInsulin.Read(treatment).Should().BeNull();
    }

    [Fact]
    public void ReadAapsInsulin_NoConcentration_LeavesItUnset()
    {
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "NovoRapid",
            insulinEndTime = 12600000L,
            insulinPeakTime = 3300000L
        });

        var treatment = new Treatment
        {
            Id = "icfg-no-concentration",
            Mills = 1700000000000,
            AdditionalProperties = new Dictionary<string, object> { ["icfg"] = icfgJson }
        };

        AapsInsulin.Read(treatment)!.Concentration.Should().BeNull();
    }

    [Fact]
    public void ReadAapsInsulin_NullConcentration_KeepsTheCurveAndLeavesItUnset()
    {
        var icfgJson = JsonSerializer.Deserialize<JsonElement>(
            """{"insulinLabel":"NovoRapid","insulinEndTime":12600000,"insulinPeakTime":3300000,"concentration":null}""");

        var treatment = new Treatment
        {
            Id = "icfg-null-concentration",
            Mills = 1700000000000,
            AdditionalProperties = new Dictionary<string, object> { ["icfg"] = icfgJson }
        };

        var ctx = AapsInsulin.Read(treatment);

        ctx.Should().NotBeNull();
        (ctx!.Dia, ctx.Peak, ctx.Concentration).Should().Be((3.5, 55, (int?)null));
    }

    [Fact]
    public void ReadAapsInsulin_U40Concentration_ConvertsCorrectly()
    {
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "Insulin U40",
            insulinEndTime = 12600000L,   // 3.5 hours
            insulinPeakTime = 3300000L,   // 55 minutes
            concentration = 0.4
        });

        var treatment = new Treatment
        {
            Id = "icfg-u40",
            Mills = 1700000000000,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgJson
            }
        };

        var ctx = AapsInsulin.Read(treatment);

        ctx.Should().NotBeNull();
        ctx!.Concentration.Should().Be(40);
        ctx.Dia.Should().BeApproximately(3.5, 0.01);
        ctx.Peak.Should().Be(55);
    }

    [Fact]
    public async Task DecomposeProfileSwitch_WithAapsIcfg_KeepsTheInsulinOnTheSnapshot()
    {
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "NovoRapid",
            insulinEndTime = 12600000L,   // 3.5 hours
            insulinPeakTime = 3300000L,   // 55 minutes
            concentration = 1.0
        });

        var treatment = new Treatment
        {
            Id = "profile-switch-icfg",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Default",
            EnteredBy = "AAPS",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgJson
            }
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var insulin = result.CreatedRecords.OfType<V4Models.ProfileActivation>().Single().Snapshot!.Insulin!;
        insulin.InsulinName.Should().Be("NovoRapid");
        insulin.Dia.Should().Be(3.5);
        insulin.Peak.Should().Be(55);
        insulin.Concentration.Should().Be(100);
        insulin.Curve.Should().BeNull("AAPS sends no curve");
    }

    [Fact]
    public async Task DecomposeProfileSwitch_WithAapsIcfgSendingNoConcentration_KeepsNoConcentrationOnTheSnapshot()
    {
        var treatment = new Treatment
        {
            Id = "profile-switch-icfg-no-concentration",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Default",
            EnteredBy = "AAPS",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = JsonSerializer.SerializeToElement(new
                {
                    insulinLabel = "NovoRapid",
                    insulinEndTime = 12600000L,
                    insulinPeakTime = 3300000L
                })
            }
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.ProfileActivation>().Single().Snapshot!.Insulin!
            .Concentration.Should().BeNull();
    }

    #endregion

    #region Profile Switch with Inline ProfileJson

    [Fact]
    public async Task DecomposeAsync_ProfileSwitchWithProfileJson_KeepsItAsTheSnapshotAndWritesNoProfileRows()
    {
        var treatment = new Treatment
        {
            Id = "profile-switch-json-1",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Day Profile",
            ProfileJson = """{"dia":4,"carbs_hr":20,"delay":20,"basal":[{"time":"00:00","value":0.8}],"carbratio":[{"time":"00:00","value":10}],"sens":[{"time":"00:00","value":40}],"target_low":[{"time":"00:00","value":80}],"target_high":[{"time":"00:00","value":120}]}""",
            EnteredBy = "AAPS"
        };

        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        var activation = result.CreatedRecords.Should().ContainSingle()
            .Which.Should().BeOfType<V4Models.ProfileActivation>().Subject;
        activation.SnapshotIsCustomized.Should().BeFalse();
        activation.Snapshot!.Basal!.Single().Value.Should().Be(0.8);
        activation.Snapshot.Targets!.Single().Should().BeEquivalentTo(new { Low = 80.0, High = 120.0 });
        activation.Snapshot.Dia.Should().Be(4);
    }

    #endregion

    #region MapToBolus InsulinContext

    private static Treatment AapsBolus(string id, string label) => new()
    {
        Id = id,
        EventType = "Correction Bolus",
        Mills = 1700000000000,
        Insulin = 1.5,
        EnteredBy = "openaps://AndroidAPS",
        AdditionalProperties = new Dictionary<string, object>
        {
            ["app"] = "AAPS",
            ["icfg"] = JsonSerializer.SerializeToElement(new
            {
                insulinLabel = label,
                insulinEndTime = 18000000L,
                insulinPeakTime = 3000000L,
                concentration = 1.0,
            }),
        },
    };

    [Fact]
    public async Task DecomposeAsync_AnAapsBolusWhoseIcfgNamesAnInsulinThePersonHasIsStoredLinkedToIt()
    {
        var insulinId = Guid.NewGuid();
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = insulinId, Name = "Fiasp", Role = V4Models.InsulinRole.Bolus, Dia = 5, Peak = 55 }]);

        var result = await _decomposer.DecomposeOneAsync(AapsBolus("aaps-linked", "Fiasp"), WriteOrigin.Live);

        var context = result.CreatedRecords.OfType<V4Models.Bolus>().Single().InsulinContext!;
        context.PatientInsulinId.Should().Be(insulinId);
        context.InsulinName.Should().Be("Fiasp");
        context.Dia.Should().Be(5.0);
        context.Peak.Should().Be(50);
        context.Curve.Should().BeNull();
        _insulinRepoMock.Verify(r => r.GetAllAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DecomposeAsync_AnAapsBolusWhoseIcfgNamesNoInsulinThePersonHasStaysUnlinkedAndCreatesNone()
    {
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = Guid.NewGuid(), Name = "Lantus", Role = V4Models.InsulinRole.Basal }]);

        var result = await _decomposer.DecomposeOneAsync(AapsBolus("aaps-unlinked", "Fiasp"), WriteOrigin.Live);

        var context = result.CreatedRecords.OfType<V4Models.Bolus>().Single().InsulinContext!;
        context.PatientInsulinId.Should().Be(Guid.Empty);
        context.InsulinName.Should().Be("Fiasp");
        _insulinRepoMock.Verify(
            r => r.CreateAsync(It.IsAny<V4Models.PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecomposeBatch_ReadsThePersonsInsulinsOnceForEveryAapsBolus()
    {
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = Guid.NewGuid(), Name = "Fiasp", Role = V4Models.InsulinRole.Bolus }]);

        await _decomposer.DecomposeBatchAsync(
            [AapsBolus("aaps-batch-1", "Fiasp"), AapsBolus("aaps-batch-2", "Fiasp")], WriteOrigin.Live);

        _insulinRepoMock.Verify(r => r.GetAllAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DecomposeAsync_ABolusWithNoIcfgReadsNoInsulins()
    {
        await _decomposer.DecomposeOneAsync(
            new Treatment { Id = "plain-bolus", EventType = "Correction Bolus", Mills = 1700000000000, Insulin = 1 }, WriteOrigin.Live);

        _insulinRepoMock.Verify(r => r.GetAllAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Treatment AapsProfileSwitch(string id, string label, long mills = 1700000000000) => new()
    {
        Id = id,
        EventType = "Profile Switch",
        Mills = mills,
        Profile = "Default",
        EnteredBy = "openaps://AndroidAPS",
        AdditionalProperties = new Dictionary<string, object>
        {
            ["app"] = "AAPS",
            ["icfg"] = JsonSerializer.SerializeToElement(new
            {
                insulinLabel = label,
                insulinEndTime = 18000000L,
                insulinPeakTime = 3000000L,
                concentration = 1.0,
            }),
        },
    };

    [Fact]
    public async Task DecomposeAsync_AnAapsProfileSwitchWhoseIcfgNamesABasalInsulinThePersonHasIsStoredLinkedToIt()
    {
        var insulinId = Guid.NewGuid();
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = insulinId, Name = "Fiasp", Role = V4Models.InsulinRole.Both, Dia = 5, Peak = 55 }]);

        var result = await _decomposer.DecomposeOneAsync(AapsProfileSwitch("aaps-ps-linked", "Fiasp"), WriteOrigin.Live);

        var context = result.CreatedRecords.OfType<V4Models.ProfileActivation>().Single().Snapshot!.Insulin!;
        context.PatientInsulinId.Should().Be(insulinId);
        context.InsulinName.Should().Be("Fiasp");
        context.Curve.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_AnAapsProfileSwitchWhoseIcfgNamesNoBasalInsulinThePersonHasStaysUnlinkedAndCreatesNone()
    {
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new V4Models.PatientInsulin { Id = Guid.NewGuid(), Name = "Lantus", Role = V4Models.InsulinRole.Basal },
                new V4Models.PatientInsulin { Id = Guid.NewGuid(), Name = "Fiasp", Role = V4Models.InsulinRole.Bolus },
            ]);

        var result = await _decomposer.DecomposeOneAsync(AapsProfileSwitch("aaps-ps-unlinked", "Fiasp"), WriteOrigin.Live);

        var context = result.CreatedRecords.OfType<V4Models.ProfileActivation>().Single().Snapshot!.Insulin!;
        context.PatientInsulinId.Should().Be(Guid.Empty);
        context.InsulinName.Should().Be("Fiasp");
        _insulinRepoMock.Verify(
            r => r.CreateAsync(It.IsAny<V4Models.PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecomposeBatch_ReadsThePersonsInsulinsOnceForAnAapsBolusAndAnAapsProfileSwitch()
    {
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = Guid.NewGuid(), Name = "Fiasp", Role = V4Models.InsulinRole.Both }]);

        await _decomposer.DecomposeBatchAsync(
            [AapsBolus("aaps-mixed-bolus", "Fiasp"), AapsProfileSwitch("aaps-mixed-ps", "Fiasp")], WriteOrigin.Live);

        _insulinRepoMock.Verify(r => r.GetAllAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void MapToBolus_WithAapsIcfg_ExtractsInsulinContext()
    {
        // Arrange
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "Lyumjev 45m 8.8h U200",
            insulinEndTime = 31680000L,
            insulinPeakTime = 2700000L,
            concentration = 2.0
        });

        var treatment = new Treatment
        {
            Id = "bolus-icfg-1",
            Mills = 1700000000000,
            Insulin = 2.0,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgJson
            }
        };

        // Act
        var bolus = TreatmentDecomposer.MapToBolus(treatment, null);

        // Assert
        bolus.InsulinContext.Should().NotBeNull();
        bolus.InsulinContext!.InsulinName.Should().Be("Lyumjev 45m 8.8h U200");
        bolus.InsulinContext.Dia.Should().BeApproximately(8.8, 0.01);
        bolus.InsulinContext.Peak.Should().Be(45);
        bolus.InsulinContext.Concentration.Should().Be(200);
        bolus.InsulinContext.Curve.Should().BeNull("AAPS sends no curve");
    }

    [Fact]
    public void MapToBolus_WithoutIcfg_InsulinContextRemainsNull()
    {
        // Arrange
        var treatment = new Treatment
        {
            Id = "bolus-no-icfg",
            Mills = 1700000000000,
            Insulin = 2.0,
        };

        // Act
        var bolus = TreatmentDecomposer.MapToBolus(treatment, null);

        // Assert
        bolus.InsulinContext.Should().BeNull();
    }

    #endregion

    #region TempBasal InsulinContext Resolution

    [Fact]
    public async Task DecomposeTempBasal_Single_ResolvesFromActiveProfileSwitch()
    {
        // Arrange
        var expectedContext = new V4Models.TreatmentInsulinContext
        {
            PatientInsulinId = Guid.Empty,
            InsulinName = "Lyumjev U200",
            Dia = 8.8,
            Peak = 45,
            Curve = "rapid-acting",
            Concentration = 200,
        };

        _activeProfileResolverMock.AnswersInsulinContexts(t => t == 1700000000000 ? expectedContext : null);

        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("tb-ps-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);
        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal tb, WriteOrigin origin, CancellationToken _) => tb);

        var treatment = new Treatment
        {
            Id = "tb-ps-1",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Rate = 1.2,
            Duration = 30,
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var tempBasal = result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
        tempBasal.InsulinContext.Should().NotBeNull();
        tempBasal.InsulinContext!.InsulinName.Should().Be("Lyumjev U200");
        tempBasal.InsulinContext.Dia.Should().BeApproximately(8.8, 0.01);
        tempBasal.InsulinContext.Peak.Should().Be(45);
        tempBasal.InsulinContext.Concentration.Should().Be(200);
    }

    [Fact]
    public async Task DecomposeTempBasal_Single_FallsBackToPrimaryInsulin()
    {
        // Arrange — resolver returns null, primary insulin is configured
        _activeProfileResolverMock.AnswersInsulinContexts(_ => null);

        var primaryInsulinId = Guid.NewGuid();
        _insulinRepoMock
            .Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V4Models.PatientInsulin
            {
                Id = primaryInsulinId,
                Name = "Fiasp",
                Dia = 5.0,
                Peak = 55,
                Curve = "ultra-rapid",
                Concentration = 100,
            });

        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("tb-fallback-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);
        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal tb, WriteOrigin origin, CancellationToken _) => tb);

        var treatment = new Treatment
        {
            Id = "tb-fallback-1",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Rate = 0.8,
            Duration = 60,
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert
        var tempBasal = result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
        tempBasal.InsulinContext.Should().NotBeNull();
        tempBasal.InsulinContext!.PatientInsulinId.Should().Be(primaryInsulinId);
        tempBasal.InsulinContext.InsulinName.Should().Be("Fiasp");
        tempBasal.InsulinContext.Dia.Should().BeApproximately(5.0, 0.01);
        tempBasal.InsulinContext.Peak.Should().Be(55);
        tempBasal.InsulinContext.Curve.Should().Be("ultra-rapid");
        tempBasal.InsulinContext.Concentration.Should().Be(100);
    }

    [Fact]
    public async Task DecomposeTempBasal_Single_AllTiersReturnNull_InsulinContextIsNull()
    {
        // Arrange — no active profile switch, no primary insulin configured
        _activeProfileResolverMock.AnswersInsulinContexts(_ => null);

        _insulinRepoMock
            .Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.PatientInsulin?)null);

        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdAsync("tb-notiers-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal?)null);
        _tempBasalRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<V4Models.TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4Models.TempBasal tb, WriteOrigin origin, CancellationToken _) => tb);

        var treatment = new Treatment
        {
            Id = "tb-notiers-1",
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Rate = 0.5,
            Duration = 30,
        };

        // Act
        var result = await _decomposer.DecomposeOneAsync(treatment, WriteOrigin.Live);

        // Assert — record is created but InsulinContext is null; IOB falls back to profile DIA
        var tempBasal = result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
        tempBasal.InsulinContext.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeBatch_TempBasalAfterProfileSwitch_UsesProfileSwitchIcfg()
    {
        // Arrange — a batch with a profile switch at T=0 and a temp basal at T+5min
        var icfgJson = JsonSerializer.SerializeToElement(new
        {
            insulinLabel = "Lyumjev 45m 8.8h U200",
            insulinEndTime = 31680000L,
            insulinPeakTime = 2700000L,
            concentration = 2.0
        });

        var profileSwitchTreatment = new Treatment
        {
            Id = "ps-batch-1",
            EventType = "Profile Switch",
            Mills = 1700000000000,
            Profile = "Day Profile",
            Duration = 60,
            EnteredBy = "AAPS",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["icfg"] = icfgJson
            }
        };

        var tempBasalTreatment = new Treatment
        {
            Id = "tb-batch-1",
            EventType = "Temp Basal",
            Mills = 1700000000000 + (5 * 60 * 1000), // T+5min
            Rate = 1.5,
            Duration = 30,
        };

        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan ss, WriteOrigin _, CancellationToken _) => ss);

        _tempBasalRepoMock
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.TempBasal> list, WriteOrigin origin, CancellationToken _) => [.. list]);

        // The resolver reads the activations the batch wrote before its temp basals.
        var activations = ProfileActivationTestDeps.Repository(_context);
        _activeProfileResolverMock.AnswersInsulinContexts(mills =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;
            return activations.GetOverlappingAsync(at, at, 10).GetAwaiter().GetResult().LastOrDefault()?.Snapshot?.Insulin;
        });

        // Act
        var result = await _decomposer.DecomposeBatchAsync(
            new List<Treatment> { profileSwitchTreatment, tempBasalTreatment }, WriteOrigin.Live);

        // Assert
        var tempBasal = result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
        tempBasal.InsulinContext.Should().NotBeNull();
        tempBasal.InsulinContext!.InsulinName.Should().Be("Lyumjev 45m 8.8h U200");
        tempBasal.InsulinContext.Dia.Should().BeApproximately(8.8, 0.01);
        tempBasal.InsulinContext.Peak.Should().Be(45);
        tempBasal.InsulinContext.Concentration.Should().Be(200);
        tempBasal.InsulinContext.Curve.Should().BeNull("AAPS sends no curve");
    }

    [Fact]
    public async Task DecomposeBatch_TempBasalAfterAnAapsProfileSwitchWhoseIcfgMatchesAnInsulin_CarriesThatInsulinsId()
    {
        var insulinId = Guid.NewGuid();
        _insulinRepoMock
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.PatientInsulin { Id = insulinId, Name = "Fiasp", Role = V4Models.InsulinRole.Both, Dia = 5, Peak = 55 }]);
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan ss, WriteOrigin _, CancellationToken _) => ss);
        _tempBasalRepoMock
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.TempBasal> list, WriteOrigin origin, CancellationToken _) => [.. list]);
        var activations = ProfileActivationTestDeps.Repository(_context);
        _activeProfileResolverMock.AnswersInsulinContexts(mills =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;
            return activations.GetOverlappingAsync(at, at, 10).GetAwaiter().GetResult().LastOrDefault()?.Snapshot?.Insulin;
        });
        var tempBasal = new Treatment
        {
            Id = "tb-linked-1",
            EventType = "Temp Basal",
            Mills = 1700000000000 + (5 * 60 * 1000),
            Rate = 1.5,
            Duration = 30,
        };

        var result = await _decomposer.DecomposeBatchAsync(
            [AapsProfileSwitch("ps-linked-1", "Fiasp"), tempBasal], WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.TempBasal>().Single().InsulinContext!.PatientInsulinId.Should().Be(insulinId);
    }

    #endregion

    #region Upstream fingerprint of a treatment that is not a profile switch

    public static TheoryData<string, Treatment, string> FingerprintsStoredBeforeProfileSwitchFields => new()
    {
        {
            "bolus",
            new Treatment
            {
                EventType = "Correction Bolus", Created_at = "2026-03-01T12:00:00.000Z", EnteredBy = "AndroidAPS",
                Insulin = 1.5, Notes = "correction",
            },
            "3934385349a924b83ae00cfa7164c90dd13c3a50125b0b04a880eb7f618f0849"
        },
        {
            "carbs",
            new Treatment
            {
                EventType = "Carb Correction", Created_at = "2026-03-01T12:00:00.000Z", EnteredBy = "xDrip",
                Carbs = 30, AbsorptionTime = 180,
            },
            "4e6dee4a6d4d3adbfc6ede69afb72618b8dcb606deefdc43ed1698463270043e"
        },
        {
            "temp basal",
            new Treatment
            {
                EventType = "Temp Basal", Created_at = "2026-03-01T12:00:00.000Z", EnteredBy = "AndroidAPS",
                Duration = 30, Rate = 0.8, Absolute = 0.8,
            },
            "f03b4df3308fc5fbbba6d751504feb732918dca59794328afa4695fac8b983c9"
        },
    };

    [Theory]
    [MemberData(nameof(FingerprintsStoredBeforeProfileSwitchFields))]
    public void UpstreamFingerprint_OfATreatmentThatIsNotAProfileSwitch_IsThatItWasStoredUnder(
        string kind, Treatment treatment, string stored)
    {
        KeptFieldsFingerprint.Without(TreatmentDecomposer.UpstreamFingerprint(treatment)).Should().Be(stored, kind);
    }

    [Theory]
    [InlineData("Temp Basal")]
    [InlineData("Note")]
    [InlineData("Correction Bolus")]
    public void UpstreamFingerprint_OfATreatmentThatIsNotAProfileSwitch_IgnoresTheProfileSwitchFields(
        string eventType)
    {
        Treatment Of(double? percentage, double? timeshift, string? profileJson) => new()
        {
            EventType = eventType,
            Created_at = "2026-03-01T12:00:00.000Z",
            EnteredBy = "AndroidAPS",
            Duration = 30,
            Rate = 0.8,
            Absolute = 0.8,
            Percentage = percentage,
            Timeshift = timeshift,
            ProfileJson = profileJson,
        };

        TreatmentDecomposer.UpstreamFingerprint(Of(120, 2, "{\"dia\":5}"))
            .Should().Be(TreatmentDecomposer.UpstreamFingerprint(Of(null, null, null)));
    }

    [Fact]
    public void UpstreamFingerprint_OfAnEffectiveProfileSwitch_HashesItsPercentage()
    {
        Treatment Of(double? percentage) => new()
        {
            EventType = "Note",
            Created_at = "2026-03-01T12:00:00.000Z",
            EnteredBy = "AndroidAPS",
            OriginalProfileName = "Day",
            Percentage = percentage,
        };

        TreatmentDecomposer.UpstreamFingerprint(Of(120))
            .Should().NotBe(TreatmentDecomposer.UpstreamFingerprint(Of(100)));
    }

    #endregion
}
