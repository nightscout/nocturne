using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

public class TherapySettingsResolverTests : IDisposable
{
    private readonly Mock<ITherapySettingsRepository> _repo = new();
    private readonly Mock<IPatientInsulinRepository> _insulinRepo = new();
    private readonly Mock<IPatientRecordRepository> _patientRecordRepo = new();
    private readonly Mock<IActiveProfileResolver> _activeProfileResolver = ActiveProfileResolverMock.WithDefault();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly TherapySettingsResolver _sut;

    private const long NoonMills = 1705320000000;

    public TherapySettingsResolverTests()
    {

        _sut = new TherapySettingsResolver(
            _repo.Object,
            _insulinRepo.Object,
            _patientRecordRepo.Object,
            _activeProfileResolver.Object,
            new ProfileVersionCache(TestTenantCache.Create(_cache)),
            TimeProvider.System,
            NullLogger<TherapySettingsResolver>.Instance);
    }

    public void Dispose() => _cache.Dispose();

    private static TherapySettings MakeSettings(
        double dia = 5.0,
        int? carbsHr = 25,
        string? timezone = "America/New_York",
        string? units = "mg/dL",
        bool isExternallyManaged = false) => new()
        {
            Id = Guid.NewGuid(),
            ProfileName = "Default",
            Dia = dia,
            CarbsHr = carbsHr,
            Timezone = timezone,
            Units = units,
            IsExternallyManaged = isExternallyManaged,
        };

    [Fact]
    public async Task GetTimezone_ReadsThePatientRecordThroughTheCache()
    {
        _patientRecordRepo.Setup(r => r.GetAsync(default)).ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });

        (await _sut.GetTimezoneAsync()).Should().Be("Australia/Sydney");
        (await _sut.GetTimezoneAsync()).Should().Be("Australia/Sydney");

        _patientRecordRepo.Verify(r => r.GetAsync(default), Times.Once);
    }

    [Fact]
    public async Task GetDIA_ReturnsPatientInsulinDia_WhenNotExternallyManaged()
    {
        var settings = MakeSettings(dia: 5.0);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 4.5, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(4.5);
    }

    [Fact]
    public async Task GetDIA_ReturnsTherapySettingsDia_WhenExternallyManaged()
    {
        var settings = MakeSettings(dia: 6.0, isExternallyManaged: true);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(6.0);
        _insulinRepo.Verify(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDIA_FallsBackToTherapySettings_WhenNoPatientInsulin()
    {
        var settings = MakeSettings(dia: 5.0);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync((PatientInsulin?)null);

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(5.0);
    }

    [Fact]
    public async Task GetDIA_IsUnset_WhenNothingSetsIt()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(null);
    }

    [Fact]
    public async Task GetDIA_IsUnset_WhenThePrimaryInsulinIsWrittenWithoutOne()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Name = "Unnamed", IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(null);
    }

    [Fact]
    public async Task GetDIA_IsUnset_WhenSettingsAreWrittenWithoutOne()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { new TherapySettings { Id = Guid.NewGuid(), ProfileName = "Default", CarbsHr = 25 } });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(null);
    }

    [Theory]
    [InlineData(false, 5.0, 4.5, InsulinActionTimeSource.PrimaryInsulin, 4.5)]
    [InlineData(true, 6.0, 4.5, InsulinActionTimeSource.ExternalProfile, 6.0)]
    [InlineData(false, 5.0, null, InsulinActionTimeSource.Profile, 5.0)]
    [InlineData(false, 0.0, null, InsulinActionTimeSource.Unset, null)]
    public async Task GetActionTime_NamesTheSourceGetDIAUses(
        bool external, double profileDia, double? insulinDia, InsulinActionTimeSource source, double? hours)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(dia: profileDia, isExternallyManaged: external) });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(insulinDia is { } dia ? new PatientInsulin { Name = "Fiasp", Dia = dia, IsPrimary = true } : null);

        var actionTime = await _sut.GetActionTimeAsync(NoonMills);

        actionTime.Should().Be(new InsulinActionTime(source, hours, insulinDia is null ? null : "Fiasp"));
        (await _sut.GetDIAAsync(NoonMills)).Should().Be(hours);
    }

    [Fact]
    public async Task GetActionTime_WithNoProfile_IsThePickedInsulins()
    {
        _repo.Setup(r => r.GetActiveAtAsync("Default", It.IsAny<DateTime>(), default))
            .ReturnsAsync((TherapySettings?)null);
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Name = "Fiasp", Dia = 3.5, IsPrimary = true });

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.PrimaryInsulin, 3.5, "Fiasp"));
    }

    [Theory]
    [InlineData(InsulinRole.Bolus, 0.0, "Insulin Lispro")]
    [InlineData(InsulinRole.Both, 0.0, "Insulin Lispro")]
    [InlineData(InsulinRole.Basal, 0.0, null)]
    public async Task GetActionTime_WithNoPrimaryAndNothingSet_NamesACurrentBolusInsulinWithNoActionTime(
        InsulinRole role, double dia, string? expectedName)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetCurrentAsync(default))
            .ReturnsAsync([
                new PatientInsulin { Name = "Lantus", Role = InsulinRole.Basal, Dia = 24, IsCurrent = true },
                new PatientInsulin { Name = "Insulin Lispro", Role = role, Dia = dia, IsCurrent = true },
            ]);

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.Unset, null, expectedName));
    }

    [Theory]
    [InlineData(InsulinRole.Bolus)]
    [InlineData(InsulinRole.Both)]
    public async Task GetActionTime_WithNoPrimaryAndNothingSet_NamesABolusInsulinWithAnActionTimeAsNotPrimary(
        InsulinRole role)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetCurrentAsync(default))
            .ReturnsAsync([
                new PatientInsulin { Name = "Lantus", Role = InsulinRole.Basal, Dia = 24, IsCurrent = true },
                new PatientInsulin { Name = "Insulin Aspart", Role = InsulinRole.Bolus, Dia = 0, IsCurrent = true },
                new PatientInsulin { Name = "Fiasp", Role = role, Dia = 3.5, IsCurrent = true },
            ]);

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.Unset, null, "Fiasp", InsulinNotPrimary: true));
    }

    [Fact]
    public async Task GetActionTime_WithAPrimaryThatHasNoActionTime_NamesThePrimaryOverABolusInsulinWithOne()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Name = "Insulin Aspart", Role = InsulinRole.Bolus, IsPrimary = true, IsCurrent = true });
        _insulinRepo.Setup(r => r.GetCurrentAsync(default))
            .ReturnsAsync([new PatientInsulin { Name = "Fiasp", Role = InsulinRole.Bolus, Dia = 3.5, IsCurrent = true }]);

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.Unset, null, "Insulin Aspart"));
    }

    [Fact]
    public async Task GetActionTime_FromTheProfile_DoesNotNameAnInsulinThatIsNotPrimary()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(dia: 5.0) });
        _insulinRepo.Setup(r => r.GetCurrentAsync(default))
            .ReturnsAsync([new PatientInsulin { Name = "Insulin Lispro", Role = InsulinRole.Bolus, IsCurrent = true }]);

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.Profile, 5.0, null));
    }

    [Fact]
    public void SnapshotDia_IsUnset_WhenTheActivationWasUploadedWithoutOne()
    {
        TherapySettingsResolver.SnapshotDia(new ProfileActivationSnapshot { Dia = null, Insulin = null })
            .Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void SnapshotDia_IsUnset_WhenTheActivationsDiaIsNotPositive(double dia)
    {
        TherapySettingsResolver.SnapshotDia(new ProfileActivationSnapshot { Dia = dia }).Should().BeNull();
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(0, 6)]
    public void SnapshotDia_IsItsInsulins_ElseItsOwn(double insulinDia, double expected)
    {
        TherapySettingsResolver.SnapshotDia(new ProfileActivationSnapshot
        {
            Dia = 6,
            Insulin = new TreatmentInsulinContext { InsulinName = "Fiasp", Dia = insulinDia, Peak = 55 },
        }).Should().Be(expected);
    }

    [Fact]
    public async Task GetActionTime_AnActivationWithoutADia_FallsThroughToThePrimaryInsulin()
    {
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot
        {
            Dia = null,
            CarbRatio = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 9 }],
        });
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(dia: 6.0) });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Name = "Fiasp", Dia = 4.5, IsPrimary = true });

        (await _sut.GetActionTimeAsync(NoonMills))
            .Should().Be(new InsulinActionTime(InsulinActionTimeSource.PrimaryInsulin, 4.5, "Fiasp"));
    }

    [Fact]
    public async Task GetDIA_AnActivationsOwnDia_WinsOverThePrimaryInsulin()
    {
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Dia = 3.5 });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 4.5, IsPrimary = true });

        (await _sut.GetDIAAsync(NoonMills)).Should().Be(3.5);
    }

    [Fact]
    public async Task GetDIA_ReturnsPrimaryInsulinDia_WhenNoSettingsExist()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 4.5, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(4.5);
    }

    [Fact]
    public async Task GetDIA_ExternallyManagedSettingsWin_OverPrimaryInsulin()
    {
        var settings = MakeSettings(dia: 6.0, isExternallyManaged: true);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 4.5, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(6.0);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public async Task GetDIA_FallsThroughToTherapySettings_WhenPrimaryInsulinDiaNotPositive(double insulinDia)
    {
        var settings = MakeSettings(dia: 5.0);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = insulinDia, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(5.0);
    }

    [Fact]
    public async Task GetDIA_ExternallyManagedSettingsWithNoDia_FallThroughToPrimaryInsulin()
    {
        var settings = MakeSettings(dia: 0, isExternallyManaged: true);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 4.5, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(4.5);
    }

    [Fact]
    public async Task GetDIA_IsUnset_WhenNoSettingsAndPrimaryInsulinDiaNotPositive()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(new PatientInsulin { Dia = 0, IsPrimary = true });

        var result = await _sut.GetDIAAsync(NoonMills);

        result.Should().Be(null);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_ReturnsValue()
    {
        var settings = MakeSettings(carbsHr: 30);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });

        var result = await _sut.GetCarbAbsorptionRateAsync(NoonMills);

        result.Should().Be(30.0);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_IsUnknown_WhenNoSettings()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());

        var result = await _sut.GetCarbAbsorptionRateAsync(NoonMills);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-20)]
    public async Task GetCarbAbsorptionRate_IsUnknown_WhenTheSettingsSetNoneAboveZero(int? carbsHr)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(carbsHr: carbsHr) });

        var result = await _sut.GetCarbAbsorptionRateAsync(NoonMills);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task TakesNoInsulin_OnlyForAPersonWithNoPumpAndNoCurrentInsulin(
        bool answered, bool pump, bool insulin, bool expected)
    {
        _patientRecordRepo.Setup(r => r.GetFactsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(new PatientFacts(
            null, answered, pump ? [new PatientDevice { DeviceCategory = DeviceCategory.InsulinPump }] : [], insulin));

        (await _sut.TakesNoInsulinAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_ThePatientsOwnRate_StandsWhenTheProfileSetsNone()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(carbsHr: null) });
        _patientRecordRepo.Setup(r => r.GetCarbAbsorptionRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(25);

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().Be(25.0);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_AnActivationsOwnRate_WinsOverTheStoredOne_UnlessAProfileIsNamed()
    {
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { CarbsHr = 40 });
        _repo.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeSettings(carbsHr: 20)]);
        _repo.Setup(r => r.GetByProfileNameAsync("Weekend", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeSettings(carbsHr: 25)]);

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().Be(40);
        (await _sut.GetCarbAbsorptionRateAsync(NoonMills, "Weekend")).Should().Be(25);
    }

    [Fact]
    public async Task GetDIAAndGetTimezone_OfANamedProfile_ReadThatProfileAndNotTheActivation()
    {
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Dia = 7, Timezone = "America/New_York" });
        _repo.Setup(r => r.GetByProfileNameAsync("Weekend", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TherapySettings { ProfileName = "Weekend", Dia = 4, Timezone = "Europe/Berlin" }]);

        (await _sut.GetDIAAsync(NoonMills, "Weekend")).Should().Be(4);
        (await _sut.GetTimezoneAsync("Weekend")).Should().Be("Europe/Berlin");
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_AnActivationThatSetsNone_FallsThroughToTheStoredRate()
    {
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot
        {
            CarbsHr = null,
            CarbRatio = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 9 }],
        });
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(carbsHr: 25) });

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().Be(25.0);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_TheProfilesOwnRate_WinsOverThePatientsOwn()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(carbsHr: 30) });
        _patientRecordRepo.Setup(r => r.GetCarbAbsorptionRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(25);

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().Be(30.0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task GetCarbAbsorptionRate_IsUnknown_WhenNeitherSetsOneAboveZero(int? ownRate)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _patientRecordRepo.Setup(r => r.GetCarbAbsorptionRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ownRate);

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().BeNull();
    }

    [Fact]
    public async Task GetTimezone_PrefersPatientRecord_OverTherapySettings()
    {
        // PatientRecord is the canonical source. When set, the resolver must use it
        // regardless of any legacy value living on the active TherapySettings record.
        _patientRecordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });
        _repo.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new[] { MakeSettings(timezone: "Europe/London") });

        var result = await _sut.GetTimezoneAsync();

        result.Should().Be("Australia/Sydney");
    }

    [Fact]
    public async Task GetTimezone_FallsBackToTherapySettings_WhenPatientRecordHasNoTimezone()
    {
        // Legacy / connector-imported tenants may still have therapy_settings.timezone set
        // but no patient_records.timezone backfilled. Treat the per-profile value as a
        // fallback so existing data keeps working until backfill / next save.
        _patientRecordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = null });
        _activeProfileResolver.SetupActive("A");
        _repo.Setup(r => r.GetByProfileNameAsync("A", default))
            .ReturnsAsync(new[] { MakeSettings(timezone: "Europe/London") });

        var result = await _sut.GetTimezoneAsync();

        result.Should().Be("Europe/London");
    }

    [Theory]
    [InlineData("America/New_York", "America/New_York")]
    [InlineData(null, "Europe/London")]
    public async Task GetTimezone_ReadsTheSwitchesOwnBeforeTheProfiles_WhenThePatientsIsEmpty(string? switchTimezone, string expected)
    {
        _patientRecordRepo.Setup(r => r.GetAsync(default)).ReturnsAsync(new PatientRecord { Timezone = "" });
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Timezone = switchTimezone });
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default)).ReturnsAsync([MakeSettings(timezone: "Europe/London")]);

        (await _sut.GetTimezoneAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task GetTimezone_UsesActiveProfileForLegacyFallback_NotHardcodedDefault()
    {
        // Bug regression: previous implementation hardcoded the profile lookup to "Default",
        // so a tenant whose only profiles are e.g. "A" and "B" got null even when "A" had a
        // timezone. The fallback path must consult the active profile.
        _patientRecordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = null });
        _activeProfileResolver.SetupActive("A");
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TherapySettings>());
        _repo.Setup(r => r.GetByProfileNameAsync("A", default))
            .ReturnsAsync(new[] { MakeSettings(timezone: "Pacific/Auckland") });

        var result = await _sut.GetTimezoneAsync();

        result.Should().Be("Pacific/Auckland");
    }

    [Fact]
    public async Task GetTimezone_ReturnsNull_WhenNeitherSourceHasTimezone()
    {
        _patientRecordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientRecord?)null);
        _repo.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), default))
            .ReturnsAsync(Array.Empty<TherapySettings>());

        var result = await _sut.GetTimezoneAsync();

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetUnits_ReturnsUnits()
    {
        var settings = MakeSettings(units: "mmol/L");
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { settings });

        var result = await _sut.GetUnitsAsync();

        result.Should().Be("mmol/L");
    }

    [Fact]
    public async Task HasData_ReturnsTrue_WhenRecordsExist()
    {
        _repo.Setup(r => r.CountAsync(null, null, null, null, default)).ReturnsAsync(5);

        var result = await _sut.HasDataAsync();

        result.Should().BeTrue();
    }

    [Fact]
    public async Task HasData_ReturnsFalse_WhenNoRecords()
    {
        _repo.Setup(r => r.CountAsync(null, null, null, null, default)).ReturnsAsync(0);

        var result = await _sut.HasDataAsync();

        result.Should().BeFalse();
    }

    [Fact]
    public async Task HasData_CountsOncePerScope()
    {
        _repo.Setup(r => r.CountAsync(null, null, null, null, default)).ReturnsAsync(0);

        await _sut.HasDataAsync();
        await _sut.HasDataAsync();
        await _sut.HasDataAsync();

        _repo.Verify(r => r.CountAsync(null, null, null, null, default), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookupsAcrossASettingsEditEachGetTheirOwnVersion(bool earlyLookupFirst)
    {
        var olderVersion = MakeSettings(dia: 4.0);
        olderVersion.Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(NoonMills).UtcDateTime.AddDays(-1);
        var editedVersion = MakeSettings(dia: 6.0);
        editedVersion.Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(NoonMills).UtcDateTime.AddHours(-1);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { editedVersion, olderVersion });
        _repo.Setup(r => r.GetActiveAtAsync("Default", It.IsAny<DateTime>(), default))
            .ReturnsAsync((string _, DateTime at, CancellationToken _) =>
                at < editedVersion.Timestamp ? olderVersion : editedVersion);
        var beforeEdit = NoonMills - 2 * 3_600_000;

        double? early;
        double? late;
        if (earlyLookupFirst)
        {
            early = await _sut.GetDIAAsync(beforeEdit);
            late = await _sut.GetDIAAsync(NoonMills);
        }
        else
        {
            late = await _sut.GetDIAAsync(NoonMills);
            early = await _sut.GetDIAAsync(beforeEdit);
        }

        early.Should().Be(4.0);
        late.Should().Be(6.0);
    }

    [Theory]
    [InlineData(1e300, 5.0, 5.0)]
    [InlineData(double.PositiveInfinity, 5.0, 5.0)]
    [InlineData(1e300, null, null)]
    [InlineData(1e300, 1e300, null)]
    [InlineData(720.0, 5.0, 720.0)]
    public async Task GetDIA_ReadsAnActionTimeNoInsulinHasAsUnset(double profileDia, double? insulinDia, double? expected)
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(dia: profileDia, isExternallyManaged: true) });
        _insulinRepo.Setup(r => r.GetPrimaryBolusInsulinAsync(default))
            .ReturnsAsync(insulinDia is { } dia ? new PatientInsulin { Dia = dia, IsPrimary = true } : null);

        (await _sut.GetDIAAsync(NoonMills)).Should().Be(expected);
    }

    [Fact]
    public async Task GetCarbAbsorptionRate_ReadsARateNobodyHasAsUnset()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSettings(carbsHr: int.MaxValue) });

        (await _sut.GetCarbAbsorptionRateAsync(NoonMills)).Should().BeNull();
    }
}
