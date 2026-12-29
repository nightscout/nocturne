using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Services.SetupHub.Items;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.SetupHub;

[Trait("Category", "Unit")]
public class TherapySetupServiceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _database;
    private readonly NocturneDbContext _db;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly IAuditContext _audit = new SystemAuditContext();

    public TherapySetupServiceTests()
    {
        _database = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _db = _database.CreateContext();
        _factory = new TestNocturneDbContextFactory(_db);
        _db.PatientRecords.Add(new PatientRecordEntity { Id = Guid.CreateVersion7(), Timezone = "Australia/Melbourne" });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _database.Dispose();
        GC.SuppressFinalize(this);
    }

    private TherapySettingsRepository SettingsRepo => new(_factory, _audit, NullLogger<TherapySettingsRepository>.Instance);

    private PatientRecordRepository Patients => new(_factory, NullLogger<PatientRecordRepository>.Instance);

    internal TherapySetupService Service()
    {
        var stores = new ProfileStoreTimelineSource(SettingsRepo);
        var activations = ProfileActivationTestDeps.Repository(_factory);
        return new TherapySetupService(
            _factory,
            new ActiveProfileResolver(
                new ProfileActivationResolver(activations, stores, TestTenantCache.Create(partition: null), new ScheduleConvention()),
                activations, stores),
            SettingsRepo,
            new BasalScheduleRepository(_factory, _audit, NullLogger<BasalScheduleRepository>.Instance),
            new CarbRatioScheduleRepository(_factory, _audit, NullLogger<CarbRatioScheduleRepository>.Instance),
            new SensitivityScheduleRepository(_factory, _audit, NullLogger<SensitivityScheduleRepository>.Instance),
            new TargetRangeScheduleRepository(_factory, _audit, NullLogger<TargetRangeScheduleRepository>.Instance),
            Patients,
            new ProfileOrigins(_factory, TimeProvider.System),
            HandEnteredProfileTestDeps.Writer(_factory, SettingsRepo, TimeProvider.System),
            TimeProvider.System);
    }

    private async Task<TherapyReview> ConfirmShownAsync() =>
        await Service().ConfirmAsync(
            (await Service().GetReviewAsync(CancellationToken.None)).Revision!, CancellationToken.None);

    private SetupHubService Hub() => new(
        _factory, new TenantRepository(_factory), new TenantMembershipRepository(_factory, AccountLinkRoutes.Off),
        [new TherapyItem(_factory)], SetupHubServiceTests.NoGaps());

    private ProfileDecomposer Decomposer() => new(
        SettingsRepo,
        new BasalScheduleRepository(_factory, _audit, NullLogger<BasalScheduleRepository>.Instance),
        new CarbRatioScheduleRepository(_factory, _audit, NullLogger<CarbRatioScheduleRepository>.Instance),
        new SensitivityScheduleRepository(_factory, _audit, NullLogger<SensitivityScheduleRepository>.Instance),
        new TargetRangeScheduleRepository(_factory, _audit, NullLogger<TargetRangeScheduleRepository>.Instance),
        TempBasalTestDeps.NoReresolution(),
        Moq.Mock.Of<ILoopClosedLoopStamper>(),
        MoveStamperTestDeps.Inert().Object,
        Moq.Mock.Of<IProfileProjectionService>(),
        _audit,
        NullLogger<ProfileDecomposer>.Instance,
        Moq.Mock.Of<IRemoteControlRegistrationRepository>(),
        TimeProvider.System);

    private static readonly DateTime ProfileMadeAt = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private static Profile UploadedProfile(
        string documentId, string enteredBy = "Loop", string units = "mg/dL", DateTime? madeAt = null) => new()
        {
            Id = documentId,
            DefaultProfile = "Default",
            Units = units,
            EnteredBy = enteredBy,
            Mills = new DateTimeOffset(madeAt ?? ProfileMadeAt).ToUnixTimeMilliseconds(),
            Store = new Dictionary<string, ProfileData>
            {
                ["Default"] = new()
                {
                    Units = units,
                    Basal = [new TimeValue { Time = "00:00", Value = 0.8 }],
                    CarbRatio = [new TimeValue { Time = "00:00", Value = 10 }],
                    Sens = [new TimeValue { Time = "00:00", Value = units == "mmol" ? 3 : 50 }],
                    TargetLow = [new TimeValue { Time = "00:00", Value = units == "mmol" ? 5.5 : 100 }],
                    TargetHigh = [new TimeValue { Time = "00:00", Value = units == "mmol" ? 7 : 120 }],
                },
            },
        };

    private async Task MigrationRunning(DateTime startedAt, DateTime? completedAt = null)
    {
        var source = new MigrationSourceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            SourceIdentifier = $"https://ns-{Guid.NewGuid()}.example",
        };
        _db.MigrationSources.Add(source);
        _db.MigrationRuns.Add(new MigrationRunEntity
        {
            Id = Guid.CreateVersion7(),
            SourceId = source.Id,
            TenantId = TenantId,
            CreatedAt = startedAt,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            State = completedAt is null ? "Running" : "Completed",
        });
        await _db.SaveChangesAsync();
    }

    private static List<TherapyEntryInput> One(double? value) => [new("00:00", value)];

    [Fact]
    public async Task ATenantWithNoProfile_HasNothingToReview()
    {
        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Source.Should().Be(TherapySource.None);
        review.Settings.Should().BeNull();
        review.Basal.Should().BeNull();
        review.WrongUnitRules.Should().BeEquivalentTo(TherapyUnitPlausibility.Rules);
    }

    [Fact]
    public async Task AProfileAnAppUploaded_IsSyncedFromThatApp_AndReadsFromTheV4Store()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001", units: "mmol")], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Source.Should().Be(TherapySource.Synced);
        review.SourceName.Should().Be("Loop");
        review.LastUpdated.Should().Be(ProfileMadeAt);
        review.Basal!.Entries.Single().Value.Should().Be(0.8);
        review.Sensitivity!.Entries.Single().Value.Should().Be(54, "3 mmol/L per unit is stored as mg/dL");
        review.TargetRange!.Entries.Single().Low.Should().Be(99);
        review.TargetRange.Entries.Single().High.Should().Be(126);
        review.Confirmed.Should().BeFalse();
    }

    [Fact]
    public async Task AProfileWrittenWhileANightscoutImportRan_IsImported()
    {
        await MigrationRunning(DateTime.UtcNow.AddMinutes(-5));
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Backfill);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Source.Should().Be(TherapySource.Imported);
        review.SourceName.Should().BeNull();
        review.LastUpdated.Should().Be(ProfileMadeAt);
    }

    [Fact]
    public async Task AProfileAnAppSentAfterTheImportFinished_IsSynced()
    {
        await MigrationRunning(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-1));
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000002", enteredBy: "Trio")], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Source.Should().Be(TherapySource.Synced);
        review.SourceName.Should().Be("Trio");
    }

    [Fact]
    public async Task AnExternallyManagedProfile_IsSynced_EvenDuringAnImport()
    {
        await MigrationRunning(DateTime.UtcNow.AddMinutes(-5));
        var profile = UploadedProfile("5f0000000000000000000003", enteredBy: "Glooko");
        profile.IsExternallyManaged = true;
        await Decomposer().DecomposeBatchAsync([profile], WriteOrigin.Live);

        (await Service().GetReviewAsync(CancellationToken.None)).Source.Should().Be(TherapySource.Synced);
    }

    [Fact]
    public async Task ASyncedProfile_LeavesTheItemOpen_UntilTheOwnerConfirmsIt()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);

        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Open,
            "a profile arriving is not the owner having checked it");

        var confirmed = await ConfirmShownAsync();

        confirmed.Confirmed.Should().BeTrue();
        (await Service().GetReviewAsync(CancellationToken.None)).Confirmed.Should().BeTrue();
        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Done);
    }

    [Fact]
    public async Task ConfirmingTwice_RecordsOneConfirmation()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);

        await ConfirmShownAsync();
        await ConfirmShownAsync();

        (await _db.SetupHubItems.CountAsync(i => i.ConfirmedRecordId != null)).Should().Be(1);
        (await _db.Settings.AnyAsync()).Should().BeFalse("the Nightscout settings collection is readable over v3");
    }

    [Fact]
    public async Task AConfirmation_HoldsForTheConfirmedProfileOnly()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);
        await ConfirmShownAsync();

        await Decomposer().DecomposeBatchAsync([
            UploadedProfile("5f0000000000000000000002", enteredBy: "Trio", madeAt: ProfileMadeAt.AddDays(1))],
            WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);
        review.SourceName.Should().Be("Trio");
        review.Confirmed.Should().BeFalse("the owner confirmed Loop's profile, not this one");
        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Done,
            "done never reverts");
    }

    [Theory]
    [InlineData("basal")]
    [InlineData("carbRatio")]
    [InlineData("sensitivity")]
    [InlineData("target")]
    [InlineData("dia")]
    [InlineData("nothing")]
    public async Task AConfirmation_EndsWhenTheAppChangesTheSameDocument(string changed)
    {
        const string DocumentId = "5f0000000000000000000001";
        await Decomposer().DecomposeBatchAsync([UploadedProfile(DocumentId)], WriteOrigin.Live);
        var confirmed = await ConfirmShownAsync();

        var again = UploadedProfile(DocumentId);
        var store = again.Store["Default"];
        List<TimeValue> Now(double value) => [new TimeValue { Time = "00:00", Value = value }];
        switch (changed)
        {
            case "basal": store.Basal = Now(0.9); break;
            case "carbRatio": store.CarbRatio = Now(12); break;
            case "sensitivity": store.Sens = Now(60); break;
            case "target": store.TargetHigh = Now(130); break;
            case "dia": store.Dia = 7; break;
        }
        await Decomposer().DecomposeBatchAsync([again], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);
        review.Settings!.Id.Should().Be(confirmed.Settings!.Id);
        review.Confirmed.Should().Be(changed == "nothing");
        (await ConfirmShownAsync()).Confirmed.Should().BeTrue();
        (await Service().GetReviewAsync(CancellationToken.None)).Confirmed.Should().BeTrue();
    }

    [Fact]
    public async Task AConfirmationStoredWithoutARevision_HoldsForNoValues_AndTheItemStaysDone()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);
        await ConfirmShownAsync();
        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Done);
        await _db.SetupHubItems.ExecuteUpdateAsync(s => s.SetProperty(i => i.ConfirmedRevision, (string?)null));

        (await Service().GetReviewAsync(CancellationToken.None)).Confirmed.Should().BeFalse();
        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Done);
    }

    private static Profile TwoStores(string documentId, string? defaultProfile, DateTime? madeAt = null, double nightBasal = 0.4)
    {
        var profile = UploadedProfile(documentId, madeAt: madeAt);
        profile.DefaultProfile = defaultProfile!;
        var night = UploadedProfile(documentId).Store["Default"];
        night.Basal = [new TimeValue { Time = "00:00", Value = nightBasal }];
        profile.Store = new Dictionary<string, ProfileData>
        {
            ["Alpha"] = UploadedProfile(documentId).Store["Default"],
            ["Default"] = night,
        };
        return profile;
    }

    [Fact]
    public async Task ADocumentWithNoUsableDefault_ShowsTheProfileTheResolversRead()
    {
        await Decomposer().DecomposeBatchAsync([TwoStores("5f0000000000000000000001", "Missing")], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Settings!.ProfileName.Should().Be("Default");
        review.Basal!.Entries.Single().Value.Should().Be(0.4);
        review.ProfileInUse.Should().BeNull();
    }

    [Fact]
    public async Task ADocumentThatStartsLater_IsNotReviewedYet()
    {
        await Decomposer().DecomposeBatchAsync([
            TwoStores("5f0000000000000000000001", "Default"),
            TwoStores("5f0000000000000000000002", "Alpha", DateTime.UtcNow.AddDays(2)),
        ], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Settings!.ProfileName.Should().Be("Default");
        review.LastUpdated.Should().Be(ProfileMadeAt);
    }

    [Fact]
    public async Task AProfileThatOnlyStartsLater_IsReviewedWithItsSchedules_AsTheResolversReadIt()
    {
        await Decomposer().DecomposeBatchAsync(
            [UploadedProfile("5f0000000000000000000001", madeAt: DateTime.UtcNow.AddDays(1))], WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Basal!.Entries.Single().Value.Should().Be(0.8);
        review.Sensitivity!.Entries.Single().Value.Should().Be(50);
    }

    [Fact]
    public async Task DuringAProfileSwitch_TheDefaultIsReviewed_AndTheProfileInUseIsNamed()
    {
        const string saved = "Alpha@@@@@1700000000000 (90%)";
        const string byDefault = "Night@@@@@1700000000000 (80%)";
        var profile = UploadedProfile("5f0000000000000000000001");
        profile.Store = new Dictionary<string, ProfileData> { [saved] = profile.Store["Default"], [byDefault] = profile.Store["Default"] };
        profile.DefaultProfile = byDefault;
        await Decomposer().DecomposeBatchAsync([profile], WriteOrigin.Live);
        await ProfileActivationTestDeps.Repository(_factory).CreateAsync(
            new ProfileActivation { BaseProfileName = saved, StartTimestamp = DateTime.UtcNow.AddHours(-1) },
            WriteOrigin.Live);

        var review = await Service().GetReviewAsync(CancellationToken.None);

        review.Settings!.ProfileName.Should().Be(byDefault);
        review.DisplayName.Should().Be("Night");
        review.ProfileInUse.Should().Be("Alpha");
    }

    [Fact]
    public async Task ADefaultWithNoStoredSettings_ShowsNoValues_AndCannotBeConfirmedOrEntered()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);
        var service = new TherapySetupService(
            _factory, ActiveProfileResolverMock.WithDefault("Gone").Object, SettingsRepo,
            Mock.Of<IBasalScheduleRepository>(), Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(), Mock.Of<ITargetRangeScheduleRepository>(),
            Patients, new ProfileOrigins(_factory, TimeProvider.System), Mock.Of<IHandEnteredProfiles>(), TimeProvider.System);

        var review = await service.GetReviewAsync(CancellationToken.None);

        review.Source.Should().Be(TherapySource.Unresolved);
        review.Settings.Should().BeNull();
        review.Basal.Should().BeNull();
        review.Revision.Should().BeNull();
        var confirm = () => service.ConfirmAsync("", CancellationToken.None);
        await confirm.Should().ThrowAsync<ConflictRefusedException>();
        var enter = () => service.EnterAsync("mg/dl", One(0.8), [], [], [], null, CancellationToken.None);
        await enter.Should().ThrowAsync<ConflictRefusedException>();
    }

    [Theory]
    [InlineData("5f0000000000000000000001", "Default", 0.5)]
    [InlineData("5f0000000000000000000002", "Alpha", 0.4)]
    public async Task ASyncBetweenTheReviewAndTheConfirmation_RefusesTheConfirmation(
        string documentId, string defaultProfile, double nightBasal)
    {
        await Decomposer().DecomposeBatchAsync([TwoStores("5f0000000000000000000001", "Default")], WriteOrigin.Live);
        var shown = await Service().GetReviewAsync(CancellationToken.None);

        await Decomposer().DecomposeBatchAsync(
            [TwoStores(documentId, defaultProfile, ProfileMadeAt.AddMinutes(1), nightBasal)], WriteOrigin.Live);

        var confirm = () => Service().ConfirmAsync(shown.Revision!, CancellationToken.None);
        (await confirm.Should().ThrowAsync<ConflictRefusedException>())
            .WithMessage("These settings changed after they were shown. Check them again.");
        (await Service().GetReviewAsync(CancellationToken.None)).Confirmed.Should().BeFalse();
    }

    [Fact]
    public async Task Confirming_WithNothingToReview_IsRefused()
    {
        var confirm = () => Service().ConfirmAsync("", CancellationToken.None);

        (await confirm.Should().ThrowAsync<ConflictRefusedException>()).WithMessage("There is no synced or imported profile to confirm.");
    }

    [Fact]
    public async Task EnteringInMmol_StoresMgdl_LabelledMgdl_AsTheDefaultProfile_AndFinishesTheItem()
    {
        var review = await Service().EnterAsync(
            "mmol", One(0.8), One(10), One(3), [new("00:00", 5.5, 7)], 25, CancellationToken.None);

        review.Source.Should().Be(TherapySource.Entered);
        review.Settings!.Units.Should().Be("mg/dL");
        review.Settings.IsDefault.Should().BeTrue();
        review.Settings.Timezone.Should().Be("Australia/Melbourne");
        review.Basal!.Entries.Single().Value.Should().Be(0.8);
        review.CarbRatio!.Entries.Single().Value.Should().Be(10);
        review.Sensitivity!.Entries.Single().Value.Should().Be(54);
        review.TargetRange!.Entries.Single().Low.Should().Be(99);
        review.TargetRange.Entries.Single().High.Should().Be(126);

        (await Hub().GetAsync(null, CancellationToken.None)).Items.Single().State.Should().Be(SetupHubItemState.Done);
    }

    [Fact]
    public async Task EnteringInMgdl_StoresTheValuesAsTyped_InTimeOrder()
    {
        var review = await Service().EnterAsync(
            "mg/dl", [], [],
            [new("06:00", 45), new("00:00", 50)],
            [], null, CancellationToken.None);

        review.Sensitivity!.Entries.Select(e => (e.Time, e.Value)).Should().Equal(("00:00", 50d), ("06:00", 45d));
        review.Basal.Should().BeNull("a schedule left blank is not written");
        review.TargetRange.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(IncompleteEntries))]
    public async Task AnIncompleteEntry_IsRefused_AndWritesNothing(
        List<TherapyEntryInput> basal, List<TargetEntryInput> target, string text)
    {
        var enter = () => Service().EnterAsync("mg/dl", basal, [], [], target, null, CancellationToken.None);

        (await enter.Should().ThrowAsync<InputRefusedException>()).WithMessage(text);
        (await _db.TherapySettings.AnyAsync()).Should().BeFalse();
    }

    public static TheoryData<List<TherapyEntryInput>, List<TargetEntryInput>, string> IncompleteEntries => new()
    {
        { [], [], "Enter at least one schedule or the carbs absorbed per hour." },
        { [new("00:00", null), new("00:00", null)], [], "Enter at least one schedule or the carbs absorbed per hour." },
        { [new("00:00", 0.8), new("06:00", null)], [], "Every time block of the basal rates needs a value above zero." },
        { [new("06:00", 0.8)], [], "The basal rates needs a time block starting at midnight (00:00)." },
        { [new("00:00", 0.8), new("00:00", 0.9)], [], "The basal rates has two time blocks starting at the same time." },
        { [new("6am", 0.8)], [], "Every time block of the basal rates needs a start time." },
        { [new("00:00", 0)], [], "Every time block of the basal rates needs a value above zero." },
        { [], [new("00:00", 100, null)], "Every time block of the target range needs a low and a high above zero." },
        { [], [new("00:00", 140, 100)], "Each low target must not be above its high target." },
    };

    [Fact]
    public async Task EnteredCarbsHr_GoesToTheTenantsOwnRate_NeverTheProfile()
    {
        var review = await Service().EnterAsync("mg/dl", One(0.8), [], [], [], 25, CancellationToken.None);

        (await Patients.GetCarbAbsorptionRateAsync()).Should().Be(25);
        review.Settings!.CarbsHr.Should().BeNull("a synced profile read must never carry it");
    }

    [Fact]
    public async Task EnteringOnlyCarbsHr_StoresTheRate_AndWritesNoProfile()
    {
        var review = await Service().EnterAsync("mg/dl", [], [], [], [], 30, CancellationToken.None);

        (await Patients.GetCarbAbsorptionRateAsync()).Should().Be(30);
        review.Source.Should().Be(TherapySource.None);
        (await _db.TherapySettings.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task EnteringNoCarbsHr_LeavesItUnset()
    {
        await Service().EnterAsync("mg/dl", One(0.8), [], [], [], null, CancellationToken.None);

        (await Patients.GetCarbAbsorptionRateAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ACarbsHrAtOrBelowZero_IsRefused_AndWritesNothing(int carbsHr)
    {
        var enter = () => Service().EnterAsync("mg/dl", One(0.8), [], [], [], carbsHr, CancellationToken.None);

        await enter.Should().ThrowAsync<InputRefusedException>();
        (await _db.TherapySettings.AnyAsync()).Should().BeFalse();
        (await Patients.GetCarbAbsorptionRateAsync()).Should().BeNull();
    }

    [Fact]
    public async Task AZeroCarbsHr_IsRefusedAsAnInvalidValue_EvenOverAnExistingProfile()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);

        var enter = () => Service().EnterAsync("mg/dl", [], [], [], [], 0, CancellationToken.None);

        await enter.Should().ThrowExactlyAsync<InputRefusedException>()
            .WithMessage("Carbs absorbed per hour needs a value above zero.");
    }

    [Fact]
    public async Task AnEntryWithNoScheduleAndNoCarbsHr_SaysWhatToEnter()
    {
        var enter = () => Service().EnterAsync("mg/dl", [], [], [], [], null, CancellationToken.None);

        await enter.Should().ThrowExactlyAsync<InputRefusedException>()
            .WithMessage("Enter at least one schedule or the carbs absorbed per hour.");
    }

    [Fact]
    public async Task Entering_OverAnExistingProfile_IsRefused()
    {
        await Decomposer().DecomposeBatchAsync([UploadedProfile("5f0000000000000000000001")], WriteOrigin.Live);

        var enter = () => Service().EnterAsync("mg/dl", One(0.8), [], [], [], null, CancellationToken.None);

        (await enter.Should().ThrowAsync<ConflictRefusedException>()).WithMessage("A therapy profile already exists.");
    }

    [Fact]
    public async Task NotForMe_ResolvesTheItemWithoutAProfile()
    {
        await Hub().GetAsync(null, CancellationToken.None);

        var hub = await Hub().SetStateAsync(null, SetupHubItemKey.Therapy, SetupHubItemState.NotForMe, CancellationToken.None);

        hub.Items.Single().State.Should().Be(SetupHubItemState.NotForMe);
        hub.ResolvedCount.Should().Be(1);
    }

    [Theory]
    [InlineData(TherapyGlucoseField.Sensitivity, "mmol", 50, true)]
    [InlineData(TherapyGlucoseField.Sensitivity, "mmol", 3, false)]
    [InlineData(TherapyGlucoseField.Sensitivity, "mmol", 22, false)]
    [InlineData(TherapyGlucoseField.Sensitivity, "mg/dl", 2, true)]
    [InlineData(TherapyGlucoseField.Sensitivity, "mg/dl", 50, false)]
    [InlineData(TherapyGlucoseField.Sensitivity, "mg/dl", 400, false)]
    [InlineData(TherapyGlucoseField.Target, "mmol", 100, true)]
    [InlineData(TherapyGlucoseField.Target, "mmol", 5.5, false)]
    [InlineData(TherapyGlucoseField.Target, "mg/dl", 5.5, true)]
    [InlineData(TherapyGlucoseField.Target, "mg/dl", 100, false)]
    public void TheUnitCheck_FlagsValuesThatReadAsTheOtherUnit(
        TherapyGlucoseField field, string units, double value, bool flagged)
    {
        TherapyUnitPlausibility.LooksLikeTheOtherUnit(field, units, value).Should().Be(flagged);
    }

    private SetupTherapyController Controller(params string[] grantedScopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(grantedScopes);
        return new SetupTherapyController(Service())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Theory]
    [InlineData(nameof(SetupTherapyController.GetTherapyReview))]
    [InlineData(nameof(SetupTherapyController.ConfirmTherapySettings))]
    [InlineData(nameof(SetupTherapyController.EnterTherapySettings))]
    public void TheController_RefusesAMemberWhoIsNotAnOwner(string action)
    {
        var refusal = ActionGate.Evaluate(
                typeof(SetupTherapyController),
                action,
                new HashSet<string>([Scope.TherapyReadWrite]),
                new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() })
            .Should().BeOfType<ScopeForbiddenResult>().Subject;

        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refusal.Scopes.Should().Contain(Scope.FullAccess);
    }

    [Fact]
    public async Task TheController_EntersOnce_ThenLeavesTheRefusalsToTheSetupFilter()
    {
        var controller = Controller(Scope.FullAccess);
        var request = new EnterTherapySettingsRequest { GlucoseUnits = "mg/dl", Basal = One(0.8) };

        var empty = () => controller.EnterTherapySettings(new EnterTherapySettingsRequest { GlucoseUnits = "mg/dl" }, CancellationToken.None);
        await empty.Should().ThrowAsync<InputRefusedException>();
        var noCarbs = () => controller.EnterTherapySettings(request with { CarbsHr = 0 }, CancellationToken.None);
        await noCarbs.Should().ThrowAsync<InputRefusedException>();
        (await controller.EnterTherapySettings(request, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TherapyReview>()
            .Which.Source.Should().Be(TherapySource.Entered);
        var again = () => controller.EnterTherapySettings(request, CancellationToken.None);
        await again.Should().ThrowAsync<ConflictRefusedException>();
        var confirm = () => controller.ConfirmTherapySettings(new ConfirmTherapySettingsRequest(), CancellationToken.None);
        await confirm.Should().ThrowAsync<ConflictRefusedException>("an entered profile needs no confirming");
    }

    [Fact]
    public async Task CarbsHrBesideAProfile_IsRefused_AndLeavesTheRateAsItWas()
    {
        await Service().EnterAsync("mg/dl", One(0.8), [], [], [], 25, CancellationToken.None);

        var enter = () => Service().EnterAsync("mg/dl", [], [], [], [], 30, CancellationToken.None);

        await enter.Should().ThrowAsync<ConflictRefusedException>();
        (await Patients.GetCarbAbsorptionRateAsync()).Should().Be(25);
    }

    [Fact]
    public async Task ATargetOfOneValue_IsAccepted()
    {
        var review = await Service().EnterAsync("mg/dl", [], [], [], [new("00:00", 100, 100)], null, CancellationToken.None);

        review.TargetRange!.Entries.Select(e => (e.Low, e.High)).Should().Equal((100, 100));
    }
}
