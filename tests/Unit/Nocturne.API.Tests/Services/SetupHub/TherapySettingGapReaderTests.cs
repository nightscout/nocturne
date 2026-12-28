using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.SetupHub;

[Trait("Category", "Unit")]
public class TherapySettingGapReaderTests : IDisposable
{
    private static readonly Guid TenantId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly NocturneDbContext _db;
    private readonly Mock<ITherapySettingsResolver> _settings = new();
    private readonly Mock<ICarbRatioResolver> _carbRatios = new();
    private readonly Mock<ISensitivityResolver> _sensitivities = new();
    private readonly Mock<ITargetRangeResolver> _targets = new();

    public TherapySettingGapReaderTests()
    {
        _db = TestDbContextFactory.CreateInMemoryContext($"gaps_{Guid.NewGuid()}");
        _db.TenantId = TenantId;
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<IReadOnlyList<TherapySettingGap>> ReadAsync(string? forecastSource = "OrefWasm") =>
        new TherapySettingGapReader(
                new TestNocturneDbContextFactory(_db), _settings.Object, _carbRatios.Object, _sensitivities.Object, _targets.Object,
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["Predictions:Source"] = forecastSource }).Build(),
                new FakeTimeProvider(Now))
            .ReadAsync(CancellationToken.None);

    private void Set(double? dia = null, double? carbRatio = null, double? carbsHr = null, double? sensitivity = 50, bool targets = true)
    {
        var now = Now.ToUnixTimeMilliseconds();
        _settings.Setup(s => s.GetDIAAsync(now, null, It.IsAny<CancellationToken>())).ReturnsAsync(dia);
        _settings.Setup(s => s.GetCarbAbsorptionRateAsync(now, null, It.IsAny<CancellationToken>())).ReturnsAsync(carbsHr);
        _carbRatios.Setup(c => c.GetCarbRatioAsync(now, null, It.IsAny<CancellationToken>())).ReturnsAsync(carbRatio);
        _sensitivities.Setup(r => r.FindSensitivityAsync(now, null, It.IsAny<CancellationToken>())).ReturnsAsync(sensitivity);
        _targets.Setup(r => r.FindBGTargetEntryAsync(now, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targets ? new TargetRangeEntry { Low = 110, High = 110 } : null);
    }

    private static DateTime DaysAgo(int days) => Now.AddDays(-days).UtcDateTime;

    private void AddBolus(int daysAgo = 0) =>
        _db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DaysAgo(daysAgo), Insulin = 2 });

    private void AddTempBasal(int daysAgo = 0) =>
        _db.TempBasals.Add(new TempBasalEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DaysAgo(daysAgo), Origin = "Algorithm" });

    private void AddCarbs(int daysAgo = 0) =>
        _db.CarbIntakes.Add(new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DaysAgo(daysAgo), Carbs = 30 });

    private void AddApsSnapshot(double? iob, double? cob, int daysAgo = 0) =>
        _db.ApsSnapshots.Add(new ApsSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DaysAgo(daysAgo), AidAlgorithm = "Trio", Iob = iob, Cob = cob });

    private void AddPumpSnapshot(double? iob, int daysAgo = 0) =>
        _db.PumpSnapshots.Add(new PumpSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = DaysAgo(daysAgo), Iob = iob });

    private static readonly TherapyCalculation[] InsulinOnBoardEverywhere =
        [TherapyCalculation.InsulinOnBoardChart, TherapyCalculation.InsulinOnBoardRetrospective, TherapyCalculation.InsulinOnBoardWidget];

    private static readonly TherapyCalculation[] CarbsOnBoardEverywhere =
        [TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective, TherapyCalculation.CarbsOnBoardWidget];

    [Fact]
    public async Task ATenantWithNoInsulinOrCarbsOnRecord_HasNoGap_WhateverIsUnset()
    {
        Set();

        (await ReadAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task EveryUnsetSetting_ThatTurnsSomethingOff_IsListed_InOrder_WithWhatItTurnsOff()
    {
        Set(sensitivity: null, targets: false);
        AddBolus();
        AddCarbs();
        await _db.SaveChangesAsync();

        (await ReadAsync()).Should().BeEquivalentTo(
            [
                new TherapySettingGap(MissingTherapySetting.InsulinActionTime, [.. InsulinOnBoardEverywhere, .. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.CarbRatio, [.. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.AbsorptionRate, [.. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.Sensitivity, [TherapyCalculation.Forecast, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.Targets, [TherapyCalculation.Forecast]),
            ],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task InsulinOnRecordWithNoSensitivity_ListsAGapThatTurnsOffTheForecastAndCompressionLowDetection()
    {
        Set(dia: 4, sensitivity: null);
        AddBolus();
        await _db.SaveChangesAsync();

        var gap = (await ReadAsync()).Should().ContainSingle().Subject;
        gap.Setting.Should().Be(MissingTherapySetting.Sensitivity);
        gap.TurnsOff.Should().Equal(TherapyCalculation.Forecast, TherapyCalculation.CompressionLowDetection);

        Set(dia: 4, sensitivity: 40);
        (await ReadAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task InsulinOnRecordWithNoTargets_ListsAGapThatTurnsOffTheForecast()
    {
        Set(dia: 4, targets: false);
        AddBolus();
        await _db.SaveChangesAsync();

        var gap = (await ReadAsync()).Should().ContainSingle().Subject;
        gap.Setting.Should().Be(MissingTherapySetting.Targets);
        gap.TurnsOff.Should().Equal(TherapyCalculation.Forecast);

        Set(dia: 4);
        (await ReadAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DeviceStatus")]
    [InlineData("None")]
    public async Task NoTargets_IsNoGap_WhereTheServerMakesNoForecast(string? forecastSource)
    {
        Set(dia: 4, targets: false);
        AddBolus();
        await _db.SaveChangesAsync();

        (await ReadAsync(forecastSource)).Should().BeEmpty();
    }

    [Fact]
    public async Task NoInsulinOnRecord_HasNoSensitivityOrTargetsGap()
    {
        Set(sensitivity: null, targets: false);
        AddCarbs();
        await _db.SaveChangesAsync();

        (await ReadAsync()).Select(g => g.Setting).Should().NotContain([MissingTherapySetting.Sensitivity, MissingTherapySetting.Targets]);
    }

    [Fact]
    public async Task CarbsWithNoRate_AreAsked_AndAFilledRateLeavesNoGap()
    {
        AddCarbs();
        await _db.SaveChangesAsync();

        Set(carbRatio: 10);
        (await ReadAsync()).Select(g => g.Setting).Should().Equal(MissingTherapySetting.AbsorptionRate);

        Set(carbRatio: 10, carbsHr: 30);
        (await ReadAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task APersonWhoTakesNoInsulin_IsNotAskedForACarbRatio()
    {
        Set();
        _settings.Setup(s => s.TakesNoInsulinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        AddCarbs();
        await _db.SaveChangesAsync();

        (await ReadAsync()).Select(g => g.Setting).Should().Equal(MissingTherapySetting.AbsorptionRate);
    }

    [Fact]
    public async Task ALoopThatUploadsOnlyItsInsulinOnBoard_LeavesCompressionLowDetectionOffForCarbSettings()
    {
        Set();
        AddTempBasal();
        AddApsSnapshot(iob: 1.2, cob: null);
        await _db.SaveChangesAsync();
        (await ReadAsync()).Single().TurnsOff.Should().NotContain(TherapyCalculation.CompressionLowDetection);

        AddCarbs();
        await _db.SaveChangesAsync();
        (await ReadAsync()).Should().AllSatisfy(gap =>
            gap.TurnsOff.Should().Contain(TherapyCalculation.CompressionLowDetection));
    }

    [Fact]
    public async Task OnlyInsulinOnRecord_AsksOnlyForTheInsulinActionTime()
    {
        Set();
        AddTempBasal();
        await _db.SaveChangesAsync();

        var gap = (await ReadAsync()).Should().ContainSingle().Subject;
        gap.Setting.Should().Be(MissingTherapySetting.InsulinActionTime);
        gap.TurnsOff.Should().Equal([.. InsulinOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]);

        Set(dia: 4);
        (await ReadAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task InsulinAndCarbsOnRecord_TheInsulinActionTimeAlsoTurnsOffCarbsOnBoard()
    {
        Set(carbRatio: 10, carbsHr: 30);
        AddTempBasal();
        AddCarbs();
        await _db.SaveChangesAsync();

        var gap = (await ReadAsync()).Should().ContainSingle().Subject;
        gap.Setting.Should().Be(MissingTherapySetting.InsulinActionTime);
        gap.TurnsOff.Should().Equal([.. InsulinOnBoardEverywhere, .. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task OnlyRecordsFromTheLast30Days_Count(int daysAgo, bool counts)
    {
        Set();
        AddBolus(daysAgo);
        AddCarbs(daysAgo);
        await _db.SaveChangesAsync();

        var gaps = (await ReadAsync()).Select(g => g.Setting);

        if (counts)
            gaps.Should().Equal(MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate);
        else
            gaps.Should().BeEmpty();
    }

    [Fact]
    public async Task ALoopThatUploadsItsOwnValues_StillHasTheGap_ButTheWidgetIsNotNamed()
    {
        Set();
        AddBolus();
        AddCarbs();
        AddApsSnapshot(iob: 1.2, cob: 0);
        await _db.SaveChangesAsync();

        (await ReadAsync()).Should().BeEquivalentTo(
            [
                new TherapySettingGap(MissingTherapySetting.InsulinActionTime,
                [
                    TherapyCalculation.InsulinOnBoardChart, TherapyCalculation.InsulinOnBoardRetrospective,
                    TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective,
                ]),
                new TherapySettingGap(MissingTherapySetting.CarbRatio, [TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective]),
                new TherapySettingGap(MissingTherapySetting.AbsorptionRate, [TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective]),
            ],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task APumpThatUploadsInsulinOnBoard_DropsOnlyTheInsulinWidget()
    {
        Set(carbRatio: 10, carbsHr: 30);
        AddBolus();
        AddCarbs();
        AddPumpSnapshot(iob: 2.5);
        AddApsSnapshot(iob: null, cob: null);
        await _db.SaveChangesAsync();

        (await ReadAsync()).Single().TurnsOff.Should().Equal(
            TherapyCalculation.InsulinOnBoardChart, TherapyCalculation.InsulinOnBoardRetrospective,
            TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective, TherapyCalculation.CarbsOnBoardWidget,
            TherapyCalculation.CompressionLowDetection);
    }

    [Fact]
    public async Task AnUploadOlderThan30Days_StillNamesTheWidget()
    {
        Set();
        AddBolus();
        AddCarbs();
        AddApsSnapshot(iob: 1, cob: 20, daysAgo: 31);
        AddPumpSnapshot(iob: 2, daysAgo: 31);
        await _db.SaveChangesAsync();

        (await ReadAsync()).Should().BeEquivalentTo(
            [
                new TherapySettingGap(MissingTherapySetting.InsulinActionTime, [.. InsulinOnBoardEverywhere, .. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.CarbRatio, [.. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
                new TherapySettingGap(MissingTherapySetting.AbsorptionRate, [.. CarbsOnBoardEverywhere, TherapyCalculation.CompressionLowDetection]),
            ],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task ATempBasalExactly30DaysOld_Counts()
    {
        Set();
        AddTempBasal(daysAgo: 30);
        await _db.SaveChangesAsync();

        (await ReadAsync()).Select(g => g.Setting).Should().Equal(MissingTherapySetting.InsulinActionTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadExactly30DaysOld_StillDropsTheWidget(bool fromPump)
    {
        Set();
        AddBolus();
        AddCarbs();
        if (fromPump)
            AddPumpSnapshot(iob: 1, daysAgo: 30);
        else
            AddApsSnapshot(iob: 1, cob: 5, daysAgo: 30);
        await _db.SaveChangesAsync();

        var gaps = await ReadAsync();

        gaps.First().TurnsOff.Should().NotContain(TherapyCalculation.InsulinOnBoardWidget);
        if (fromPump)
            gaps.Last().TurnsOff.Should().Contain(TherapyCalculation.CarbsOnBoardWidget);
        else
            gaps.Last().TurnsOff.Should().NotContain(TherapyCalculation.CarbsOnBoardWidget);
    }
}
