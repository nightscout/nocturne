using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Who may change a profile, what an edit and a copy store, and when a copy may become the default.
/// </summary>
[Trait("Category", "Unit")]
public class HandEnteredProfilesTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly FakeTimeProvider _time = new(Now);
    private readonly NocturneDbContext _db;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly Mock<IRawMmolProfileDetector> _rawMmol = new();

    public HandEnteredProfilesTests()
    {
        _db = _database.CreateContext();
        _factory = new TestNocturneDbContextFactory(_db);
        _rawMmol.Setup(d => d.DetectAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    public void Dispose()
    {
        _db.Dispose();
        _database.Dispose();
        GC.SuppressFinalize(this);
    }

    private HandEnteredProfiles Service() => HandEnteredProfileTestDeps.Writer(
        _factory,
        new TherapySettingsRepository(_factory, new SystemAuditContext(), NullLogger<TherapySettingsRepository>.Instance),
        _time, _rawMmol.Object);

    private ProfileOrigins Origins() => new(_factory, _time);

    private static DateTime DaysAgo(double days) => Now.UtcDateTime.AddDays(-days);

    /// <summary>
    /// A stored profile with all four schedules, <paramref name="daysOld"/> days old, whose rows arrived
    /// <paramref name="arrivedDaysAgo"/> days ago.
    /// </summary>
    private async Task<TherapySettings> StoreAsync(
        string name = "Default", string? dataSource = DataSources.ManualEntry, double daysOld = 60,
        double? arrivedDaysAgo = null, bool isDefault = false, bool managed = false, double carbRatio = 10,
        double isf = 50, string time = "00:00", double low = 100, double dia = 5)
    {
        var at = DaysAgo(daysOld);
        var correlation = Guid.CreateVersion7();
        T Stamp<T>(T record) where T : V4RecordBase
        {
            record.Timestamp = at;
            record.DataSource = dataSource;
            record.CorrelationId = correlation;
            return record;
        }

        var uploaded = dataSource != DataSources.ManualEntry;
        var settings = TherapySettingsMapper.ToEntity(Stamp(new TherapySettings
        {
            ProfileName = name,
            Units = uploaded ? "mmol" : "mg/dL",
            Dia = dia,
            CarbsHr = 25,
            Timezone = "Australia/Sydney",
            IsDefault = isDefault,
            IsExternallyManaged = managed,
            EnteredBy = uploaded ? "Loop" : null,
            LoopSettings = uploaded ? new LoopProfileSettings { DeviceToken = "token" } : null,
            AdditionalProperties = uploaded ? new() { [ProfileUploaderFields.DeviceTokenKey] = "token" } : null,
        }));
        V4TimeSeriesEntityBase[] rows =
        [
            settings,
            BasalScheduleMapper.ToEntity(Stamp(new BasalSchedule { ProfileName = name, Entries = [new() { Time = time, Value = 0.8 }] })),
            CarbRatioScheduleMapper.ToEntity(Stamp(new CarbRatioSchedule { ProfileName = name, Entries = [new() { Time = time, Value = carbRatio }] })),
            SensitivityScheduleMapper.ToEntity(Stamp(new SensitivitySchedule { ProfileName = name, Entries = [new() { Time = time, Value = isf }] })),
            TargetRangeScheduleMapper.ToEntity(Stamp(new TargetRangeSchedule { ProfileName = name, Entries = [new() { Time = time, Low = low, High = 120, VeryHigh = 300 }] })),
        ];
        _db.AddRange(rows);
        await _db.SaveChangesAsync();

        var arrived = DaysAgo(arrivedDaysAgo ?? daysOld);
        await ArrivedAsync<TherapySettingsEntity>(correlation, arrived);
        await ArrivedAsync<BasalScheduleEntity>(correlation, arrived);
        await ArrivedAsync<CarbRatioScheduleEntity>(correlation, arrived);
        await ArrivedAsync<SensitivityScheduleEntity>(correlation, arrived);
        await ArrivedAsync<TargetRangeScheduleEntity>(correlation, arrived);
        _db.ChangeTracker.Clear();
        return TherapySettingsMapper.ToDomainModel(settings);
    }

    private Task<int> ArrivedAsync<T>(Guid correlation, DateTime at) where T : V4TimeSeriesEntityBase =>
        _db.Set<T>().Where(r => r.CorrelationId == correlation)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.SysCreatedAt, at).SetProperty(r => r.SysUpdatedAt, at));

    private static ProfileEdit Edit(
        TherapySettings version, string units = "mg/dl", List<TherapyEntryInput>? basal = null,
        List<TherapyEntryInput>? carbRatio = null, List<TherapyEntryInput>? sensitivity = null,
        List<TargetEntryInput>? targets = null, double? dia = null) =>
        new(version.Id, units, basal, carbRatio, sensitivity, targets, dia);

    private static List<TherapyEntryInput> One(double value) => [new("00:00", value)];

    private Task<List<T>> RowsAsync<T>(string name = "Default") where T : V4TimeSeriesEntityBase, IProfileScopedEntity =>
        _db.Set<T>().AsNoTracking().Where(r => r.ProfileName == name).OrderBy(r => r.Timestamp).ToListAsync();

    [Fact]
    public async Task AnEdit_StoresACompleteVersionFromNow_AndLeavesThePastAsItWas()
    {
        var stored = await StoreAsync(isDefault: true);

        var written = await Service().EditAsync("Default", Edit(stored, carbRatio: One(12)), default);

        written!.Timestamp.Should().Be(Now.UtcDateTime);
        written.DataSource.Should().Be(DataSources.ManualEntry);
        written.Dia.Should().Be(5);
        written.CarbsHr.Should().Be(25);
        written.Timezone.Should().Be("Australia/Sydney");

        var basal = await RowsAsync<BasalScheduleEntity>();
        var carbRatio = (await RowsAsync<CarbRatioScheduleEntity>()).Select(CarbRatioScheduleMapper.ToDomainModel).ToList();
        var sensitivity = await RowsAsync<SensitivityScheduleEntity>();
        var targets = (await RowsAsync<TargetRangeScheduleEntity>()).Select(TargetRangeScheduleMapper.ToDomainModel).ToList();
        carbRatio.Select(c => c.Entries.Single().Value).Should().Equal(10, 12);
        new V4TimeSeriesEntityBase[] { basal[1], sensitivity[1] }.Select(r => r.CorrelationId)
            .Concat([carbRatio[1].CorrelationId, targets[1].CorrelationId])
            .Should().AllBeEquivalentTo(written.CorrelationId);
        new[] { basal[1].Timestamp, sensitivity[1].Timestamp, carbRatio[1].Timestamp, targets[1].Timestamp }
            .Should().AllBeEquivalentTo(Now.UtcDateTime);
        BasalScheduleMapper.ToDomainModel(basal[1]).Entries.Single().Value.Should().Be(0.8);
        targets[1].Entries.Single().VeryHigh.Should().Be(300);

        (await _db.TherapySettings.AsNoTracking().SingleAsync(t => t.IsDefault)).Id.Should().Be(
            stored.Id, "moving the flag would change which profile the versions before this one read");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    public async Task AnEditOfTheActionTimeAlone_StoresACompleteVersion_AndTheOneBeforeKeepsItsOwn(double before)
    {
        var stored = await StoreAsync(dia: before);

        var written = await Service().EditAsync("Default", Edit(stored, dia: 3.5), default);

        written!.Dia.Should().Be(3.5);
        written.CarbsHr.Should().Be(25);
        (await RowsAsync<TherapySettingsEntity>()).Select(t => t.Dia).Should().Equal(before, 3.5);
        var basal = await RowsAsync<BasalScheduleEntity>();
        var carbRatio = await RowsAsync<CarbRatioScheduleEntity>();
        var sensitivity = await RowsAsync<SensitivityScheduleEntity>();
        var targets = await RowsAsync<TargetRangeScheduleEntity>();
        new V4TimeSeriesEntityBase[] { basal[1], carbRatio[1], sensitivity[1], targets[1] }
            .Should().OnlyContain(r => r.CorrelationId == written.CorrelationId && r.Timestamp == Now.UtcDateTime);
        BasalScheduleMapper.ToDomainModel(basal[1]).Entries.Single().Value.Should().Be(0.8);
        CarbRatioScheduleMapper.ToDomainModel(carbRatio[1]).Entries.Single().Value.Should().Be(10);
        SensitivityScheduleMapper.ToDomainModel(sensitivity[1]).Entries.Single().Value.Should().Be(50);
        TargetRangeScheduleMapper.ToDomainModel(targets[1]).Entries.Single().Low.Should().Be(100);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(48.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task AnActionTimeNoInsulinHas_IsRefused_AlsoBesideAGoodSchedule(double dia)
    {
        var stored = await StoreAsync();

        await Service().Awaiting(s => s.EditAsync("Default", Edit(stored, carbRatio: One(12), dia: dia), default))
            .Should().ThrowAsync<InputRefusedException>();

        (await _db.TherapySettings.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ACopyOfAProfileWithANegativeActionTime_HasNone()
    {
        await StoreAsync("Loop", dataSource: null, dia: -1);

        (await Service().CopyAsync("Loop", "Mine", makeDefault: false, default))!.Dia.Should().Be(0);
    }

    [Theory]
    [InlineData(DataSources.ManualEntry, 10, 12)]
    // Nightscout reads its newest document for a time before every document.
    [InlineData(null, 12, 12)]
    public void ATimeBeforeAProfile_ReadsTheFirstVersionOfAHandEnteredOne_AndTheNewestOfAnUploadedOne(
        string? dataSource, double before, double now)
    {
        CarbRatioSchedule Version(int daysOld, double value) => new()
        {
            Timestamp = DaysAgo(daysOld),
            DataSource = dataSource,
            Entries = [new() { Time = "00:00", Value = value }],
        };
        CarbRatioSchedule[] newestFirst = [Version(0, 12), Version(3, 10)];

        ProfileVersionCache.ActiveAt(newestFirst, DaysAgo(7))!.Entries.Single().Value.Should().Be(before);
        ProfileVersionCache.ActiveAt(newestFirst, DaysAgo(0))!.Entries.Single().Value.Should().Be(now);
        ProfileVersionCache.Slice(newestFirst, DaysAgo(7).ToMills(), DaysAgo(-1).ToMills())
            .Select(s => s.Version.Entries.Single().Value).Should().Equal(before, 10, 12);
    }

    [Fact]
    public async Task AnEdit_CanAddAScheduleTheProfileNeverHad()
    {
        var stored = await StoreAsync();
        await _db.CarbRatioSchedules.ExecuteDeleteAsync();

        await Service().EditAsync("Default", Edit(stored, carbRatio: One(9)), default);

        CarbRatioScheduleMapper.ToDomainModel((await RowsAsync<CarbRatioScheduleEntity>()).Single())
            .Entries.Single().Value.Should().Be(9);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("glooko-connector", true)]
    public async Task AnEdit_OfAnUploadedProfile_IsRefused_ForEverySchedule(string? dataSource, bool managed)
    {
        var stored = await StoreAsync(dataSource: dataSource, managed: managed);
        ProfileEdit[] edits =
        [
            Edit(stored, basal: One(1)), Edit(stored, carbRatio: One(1)), Edit(stored, sensitivity: One(40)),
            Edit(stored, targets: [new("00:00", 90, 110)]), Edit(stored, dia: 4),
        ];

        foreach (var edit in edits)
            await Service().Awaiting(s => s.EditAsync("Default", edit, default)).Should().ThrowAsync<ConflictRefusedException>();

        (await _db.TherapySettings.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task AnUploadOverAHandEnteredProfile_MakesItReadOnly()
    {
        await StoreAsync();
        var uploaded = await StoreAsync(dataSource: null, daysOld: 1);

        await Service().Awaiting(s => s.EditAsync("Default", Edit(uploaded, carbRatio: One(12)), default))
            .Should().ThrowAsync<ConflictRefusedException>();
    }

    [Fact]
    public async Task AnEdit_MadeFromAnOlderVersion_IsRefused_AndLosesNothing()
    {
        var stored = await StoreAsync();
        await Service().EditAsync("Default", Edit(stored, carbRatio: One(12)), default);

        await Service().Awaiting(s => s.EditAsync("Default", Edit(stored, basal: One(1)), default))
            .Should().ThrowAsync<ConflictRefusedException>();

        (await RowsAsync<BasalScheduleEntity>()).Should().HaveCount(2);
    }

    [Fact]
    public async Task TwoEdits_InOneMillisecond_AreTwoVersionsInOrder()
    {
        var stored = await StoreAsync();
        var first = await Service().EditAsync("Default", Edit(stored, carbRatio: One(12)), default);
        var second = await Service().EditAsync("Default", Edit(first!, basal: One(1.5)), default);

        second!.Timestamp.Should().BeAfter(first!.Timestamp);
        CarbRatioScheduleMapper.ToDomainModel((await RowsAsync<CarbRatioScheduleEntity>())[^1])
            .Entries.Single().Value.Should().Be(12);
    }

    public static TheoryData<List<TherapyEntryInput>?, List<TherapyEntryInput>?, List<TherapyEntryInput>?, List<TargetEntryInput>?> Refused => new()
    {
        { null, One(0), null, null },
        { null, One(-1), null, null },
        { null, null, One(0), null },
        { null, null, One(-3), null },
        { null, null, One(0.01), null },
        { One(-0.1), null, null, null },
        { null, null, null, [new("00:00", 0, 7)] },
        { null, null, null, [new("00:00", 8, 7)] },
        { null, [new("06:00", 10)], null, null },
        { null, [], null, null },
        { null, null, null, null },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task AValueNoCalculationCanUse_IsRefused_AndWritesNothing(
        List<TherapyEntryInput>? basal, List<TherapyEntryInput>? carbRatio, List<TherapyEntryInput>? sensitivity,
        List<TargetEntryInput>? targets)
    {
        var stored = await StoreAsync();

        await Service().Awaiting(s => s.EditAsync(
                "Default", Edit(stored, "mmol", basal, carbRatio, sensitivity, targets), default))
            .Should().ThrowAsync<InputRefusedException>();

        (await _db.TherapySettings.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ABasalRateOfZero_IsStored()
    {
        var stored = await StoreAsync();

        await Service().EditAsync("Default", Edit(stored, basal: [new("00:00", 0), new("06:00", 1)]), default);

        BasalScheduleMapper.ToDomainModel((await RowsAsync<BasalScheduleEntity>())[^1])
            .Entries.Select(e => e.Value).Should().Equal(0, 1);
    }

    [Fact]
    public async Task InMmol_ABlockLeftAsShown_KeepsItsStoredValue_AndAChangedOneIsConverted()
    {
        var stored = await StoreAsync(isf: 50);

        await Service().EditAsync("Default", Edit(
            stored, "mmol", sensitivity: [new("00:00", 2.8), new("06:00", 3)], targets: [new("00:00", 5.5, 6.7)]), default);

        SensitivityScheduleMapper.ToDomainModel((await RowsAsync<SensitivityScheduleEntity>())[^1])
            .Entries.Select(e => e.Value).Should().Equal(50, 54);
        var target = TargetRangeScheduleMapper.ToDomainModel((await RowsAsync<TargetRangeScheduleEntity>())[^1]).Entries.Single();
        (target.Low, target.High).Should().Be((100, 120));
    }

    [Fact]
    public async Task AnEditOfAStoredBlock_ReplacesItsValue_AndKeepsWhatTheFormDoesNotShow()
    {
        var stored = await StoreAsync(isf: 50);

        await Service().EditAsync("Default", Edit(stored, sensitivity: One(40), targets: [new("00:00", 90, 110)]), default);

        SensitivityScheduleMapper.ToDomainModel((await RowsAsync<SensitivityScheduleEntity>())[^1]).Entries.Single().Value.Should().Be(40);
        CarbRatioScheduleMapper.ToDomainModel((await RowsAsync<CarbRatioScheduleEntity>())[^1]).Entries.Single().Value.Should().Be(10);
        var target = TargetRangeScheduleMapper.ToDomainModel((await RowsAsync<TargetRangeScheduleEntity>())[^1]).Entries.Single();
        (target.Low, target.High, target.VeryHigh).Should().Be((90, 110, 300));
    }

    [Fact]
    public async Task AnEdit_OfANameNoProfileHas_IsNotFound() =>
        (await Service().EditAsync("Nobody", new ProfileEdit(Guid.NewGuid(), "mg/dl", null, One(10), null, null), default))
            .Should().BeNull();

    [Fact]
    public async Task ACopy_IsEditable_HoldsTheValues_AndNothingOfTheUploader()
    {
        await StoreAsync("Loop", dataSource: null, isDefault: true, time: "00:00:00");

        var copy = await Service().CopyAsync("Loop", " Mine ", makeDefault: true, default);

        copy!.ProfileName.Should().Be("Mine");
        copy.Units.Should().Be("mg/dL");
        copy.Dia.Should().Be(5);
        copy.LoopSettings.Should().BeNull();
        copy.AdditionalProperties.Should().BeNull();
        copy.EnteredBy.Should().BeNull();
        (await Origins().OfAsync("Mine", default)).IsEditable.Should().BeTrue();
        (await Origins().OfAsync("Loop", default)).IsEditable.Should().BeFalse();
        var sensitivity = SensitivityScheduleMapper.ToDomainModel((await RowsAsync<SensitivityScheduleEntity>("Mine")).Single());
        sensitivity.CorrelationId.Should().Be(copy.CorrelationId);
        sensitivity.Entries.Single().Should().BeEquivalentTo(new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 50 });
        (await _db.TherapySettings.AsNoTracking().Where(t => t.IsDefault).Select(t => t.ProfileName).ToListAsync())
            .Should().Equal("Mine");

        (await Service().EditAsync("Mine", Edit(copy, carbRatio: One(12)), default)).Should().NotBeNull();
    }

    [Fact]
    public async Task ACopy_StaysOutOfTheDefault_WhenThePersonSaysNo()
    {
        await StoreAsync("Loop", dataSource: null, isDefault: true);

        (await Service().CopyAsync("Loop", "Mine", makeDefault: false, default))!.IsDefault.Should().BeFalse();

        (await _db.TherapySettings.AsNoTracking().Where(t => t.IsDefault).Select(t => t.ProfileName).ToListAsync())
            .Should().Equal("Loop");
    }

    [Fact]
    public async Task ACopy_LeavesOutARatioOfZero_AndStartsItsFirstBlockAtMidnight()
    {
        await StoreAsync("Pump", dataSource: "glooko-connector", carbRatio: 0, isf: 0, time: "06:00", low: 0);

        await Service().CopyAsync("Pump", "Mine", makeDefault: false, default);

        (await RowsAsync<CarbRatioScheduleEntity>("Mine")).Should().BeEmpty();
        (await RowsAsync<SensitivityScheduleEntity>("Mine")).Should().BeEmpty();
        (await RowsAsync<TargetRangeScheduleEntity>("Mine")).Should().BeEmpty();
        BasalScheduleMapper.ToDomainModel((await RowsAsync<BasalScheduleEntity>("Mine")).Single())
            .Entries.Single().Time.Should().Be("00:00");
    }

    [Theory]
    [InlineData(29.9, true)]
    [InlineData(30.1, false)]
    public async Task ACopy_BecomesTheDefault_OnlyOnceTheUploadedProfileHadNoUpdateFor30Days(double daysOld, bool refused)
    {
        await StoreAsync("Loop", dataSource: null, daysOld: daysOld, isDefault: true);

        var copy = () => Service().CopyAsync("Loop", "Mine", makeDefault: true, default);

        if (refused)
        {
            (await copy.Should().ThrowAsync<ConflictRefusedException>()).WithMessage("*last 30 days*");
            (await RowsAsync<TherapySettingsEntity>("Mine")).Should().BeEmpty();
            (await Service().CopyAsync("Loop", "Mine", makeDefault: false, default)).Should().NotBeNull();
        }
        else
        {
            (await copy())!.IsDefault.Should().BeTrue();
        }
    }

    [Fact]
    public async Task ACopyOfAnOldProfile_IsNotTheDefault_WhileTheDefaultIsAnUploadedOneInUse()
    {
        await StoreAsync("Old", dataSource: null, daysOld: 400);
        await StoreAsync("Loop", dataSource: null, daysOld: 2, isDefault: true);

        await Service().Awaiting(s => s.CopyAsync("Old", "Mine", makeDefault: true, default))
            .Should().ThrowAsync<ConflictRefusedException>();
    }

    [Fact]
    public async Task ARefusalNamesTheUploadedProfile_AsThePageShowsIt()
    {
        await StoreAsync("Base@@@@@1700000000000 (90%)", dataSource: null, daysOld: 2, isDefault: true);
        await StoreAsync("Mine", daysOld: 1);

        (await Service().Awaiting(s => s.CheckMayBecomeDefaultAsync("Mine", default)).Should().ThrowAsync<ConflictRefusedException>())
            .Which.Message.Should().StartWith("The profile Base had an update");
    }

    [Fact]
    public async Task MakingACopyTheDefaultLater_FollowsTheSameRule_AndAnUploadedProfileIsFree()
    {
        await StoreAsync("Loop", dataSource: null, daysOld: 2, isDefault: true);
        await StoreAsync("Mine", daysOld: 1);

        await Service().Awaiting(s => s.CheckMayBecomeDefaultAsync("Mine", default)).Should().ThrowAsync<ConflictRefusedException>();
        await Service().Awaiting(s => s.CheckMayBecomeDefaultAsync("Loop", default)).Should().NotThrowAsync();
        _time.Advance(TimeSpan.FromDays(30));
        await Service().Awaiting(s => s.CheckMayBecomeDefaultAsync("Mine", default)).Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("Loop")]
    [InlineData("loop")]
    [InlineData("  ")]
    [InlineData("A name of more than one hundred characters, which is all that the profile name columns of the tables hold")]
    public async Task ACopy_NeedsANameOfItsOwn(string name)
    {
        await StoreAsync("Loop", dataSource: null);

        var copy = () => Service().CopyAsync("Loop", name, makeDefault: false, default);

        (await copy.Should().ThrowAsync<Exception>()).Which.Should()
            .Match(e => e is ConflictRefusedException || e is InputRefusedException);
        (await _db.TherapySettings.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ACopy_OfAHandEnteredProfile_OrOfValuesInDoubt_IsRefused()
    {
        await StoreAsync();
        await StoreAsync("Loop", dataSource: null);
        _rawMmol.Setup(d => d.DetectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RawMmolSchedule { ProfileName = "Loop" }]);

        await Service().Awaiting(s => s.CopyAsync("Default", "Mine", makeDefault: false, default))
            .Should().ThrowAsync<ConflictRefusedException>();
        await Service().Awaiting(s => s.CopyAsync("Loop", "Mine", makeDefault: false, default))
            .Should().ThrowAsync<ConflictRefusedException>().WithMessage("*wrong unit*");
    }

    [Theory]
    // An app may send a profile dated when it was made, so its arrival counts.
    [InlineData(null, 90, 1, true)]
    // A connector's first sync brings old profiles.
    [InlineData("glooko-connector", 90, 1, false)]
    [InlineData("glooko-connector", 5, 5, true)]
    public async Task TheLastUpdate_CountsAnArrival_OnlyOfADirectUpload(
        string? dataSource, double daysOld, double arrivedDaysAgo, bool recent)
    {
        await StoreAsync(dataSource: dataSource, daysOld: daysOld, arrivedDaysAgo: arrivedDaysAgo);

        (await Origins().OfAsync("Default", default)).UpdatedRecently.Should().Be(recent);
    }

    [Fact]
    public async Task AConnectorsChangeOfAStoredSchedule_IsAnUpdate_AndAMovedDefaultFlagIsNot()
    {
        await StoreAsync(dataSource: "glooko-connector", daysOld: 90);
        await _db.TherapySettings.ExecuteUpdateAsync(u => u.SetProperty(t => t.SysUpdatedAt, DaysAgo(1)));
        (await Origins().OfAsync("Default", default)).UpdatedRecently.Should().BeFalse();

        await _db.BasalSchedules.ExecuteUpdateAsync(u => u.SetProperty(t => t.SysUpdatedAt, DaysAgo(1)));
        (await Origins().OfAsync("Default", default)).UpdatedRecently.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("glooko-connector")]
    public async Task APersonsCorrectionOfWrongUnits_IsNoUpdateOfTheApp(string? dataSource)
    {
        await StoreAsync(dataSource: dataSource, daysOld: 90);
        await _db.SensitivitySchedules.ExecuteUpdateAsync(u => u
            .SetProperty(t => t.SysUpdatedAt, DaysAgo(1))
            .SetProperty(t => t.AdditionalPropertiesJson, $$"""{"{{ProfileOrigins.CorrectedHereKey}}":true}"""));

        (await Origins().OfAsync("Default", default)).UpdatedRecently.Should().BeFalse();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(10, true)]
    public async Task AnUploadDatedBeforeAHandEnteredProfile_MakesItTheApps_OnlyWhenItArrivedLater(
        double arrivedDaysAgo, bool editable)
    {
        await StoreAsync(daysOld: 5);
        await StoreAsync(dataSource: null, daysOld: 40, arrivedDaysAgo: arrivedDaysAgo);

        var origin = await Origins().OfAsync("Default", default);
        origin.IsEditable.Should().Be(editable);
        origin.ValuesEnteredHere.Should().BeTrue("the hand-entered version is dated later, so it is the one read");
    }

    [Theory]
    [InlineData("tconnectsync-connector", "tconnectsync-connector", "Tandem")]
    [InlineData("nightscout-connector", "Loop", "Loop")]
    [InlineData("nocturne-remote-connector", "Trio", "Trio")]
    [InlineData(null, "Trio", "Trio")]
    public async Task TheApp_IsNamedByItsBrand_AndByItsOwnNameBehindNightscout(
        string? dataSource, string enteredBy, string expected)
    {
        await StoreAsync(dataSource: dataSource);
        await _db.TherapySettings.ExecuteUpdateAsync(u => u.SetProperty(t => t.EnteredBy, enteredBy));

        (await Origins().OfAsync("Default", default)).SourceName.Should().StartWith(expected).And.NotContain("connector");
    }

    [Fact]
    public async Task AnImportedProfile_IsReadOnly_AndItsArrivalIsNoUpdate()
    {
        var source = new MigrationSourceEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, SourceIdentifier = "https://ns.example" };
        _db.MigrationSources.Add(source);
        _db.MigrationRuns.Add(new MigrationRunEntity
        {
            Id = Guid.CreateVersion7(),
            SourceId = source.Id,
            TenantId = TenantId,
            State = "Completed",
            CreatedAt = DaysAgo(2),
            StartedAt = DaysAgo(2),
            CompletedAt = DaysAgo(0.5),
        });
        await _db.SaveChangesAsync();
        await StoreAsync(dataSource: null, daysOld: 400, arrivedDaysAgo: 1);

        var origin = await Origins().OfAsync("Default", default);

        origin.Source.Should().Be(TherapySource.Imported);
        origin.IsEditable.Should().BeFalse();
        origin.UpdatedRecently.Should().BeFalse();
        origin.LastUpdate.Should().Be(DaysAgo(400));
    }
}
