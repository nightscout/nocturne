using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.Core.Models.Queries;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

public class ProfileProjectionServiceTests
{
    private readonly Mock<ITherapySettingsRepository> _therapyRepo = new();
    private readonly Mock<IBasalScheduleRepository> _basalRepo = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbRatioRepo = new();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivityRepo = new();
    private readonly Mock<ITargetRangeScheduleRepository> _targetRangeRepo = new();
    private readonly Mock<IRemoteControlRegistrationRepository> _registrations = new();
    private readonly List<BasalSchedule> _basals = [];
    private readonly List<CarbRatioSchedule> _carbRatios = [];
    private readonly List<SensitivitySchedule> _sensitivities = [];
    private readonly List<TargetRangeSchedule> _targetRanges = [];
    private readonly Mock<ITenantAccessor> _tenant = new();
    private readonly ProfileProjectionService _sut;

    public ProfileProjectionServiceTests()
    {
        _basalRepo.Serve(_basals);
        _carbRatioRepo.Serve(_carbRatios);
        _sensitivityRepo.Serve(_sensitivities);
        _targetRangeRepo.Serve(_targetRanges);
        _therapyRepo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>());
        _therapyRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetNamedRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>());
        _therapyRepo.Setup(r => r.GetByGuidRangesAsync(It.IsAny<IReadOnlyCollection<(string Id, Guid Low, Guid High)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, TherapySettings>());
        _therapyRepo.Setup(r => r.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _sut = new ProfileProjectionService(
            _therapyRepo.Object,
            _basalRepo.Object,
            _carbRatioRepo.Object,
            _sensitivityRepo.Object,
            _targetRangeRepo.Object,
            _registrations.Object,
            _tenant.Object);
    }

    #region GetCurrentProfileAsync

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task GetCurrentProfileAsync_ReturnsTheStoredApnsEnvironmentAndNothingWhenAbsent(bool? stored)
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);
        settings.IsAPNSProduction = stored;

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetCurrentProfileAsync();

        result!.IsAPNSProduction.Should().Be(stored);
        System.Text.Json.JsonSerializer.Serialize(result).Contains("isAPNSProduction")
            .Should().Be(stored.HasValue, "an upload that never said stays without the field on a legacy read");
    }

    [Fact]
    public async Task GetCurrentProfileAsync_NoSettings_ReturnsNull()
    {
        _therapyRepo.Setup(r => r.GetDocumentsAsync(1, 0, true, default)).ReturnsAsync([]);

        var result = await _sut.GetCurrentProfileAsync();

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentProfileAsync_ReturnsLatestProfile()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, profileName: "Default");
        var basal = CreateBasalSchedule(correlationId, "Default");
        var carbRatio = CreateCarbRatioSchedule(correlationId, "Default");
        var sensitivity = CreateSensitivitySchedule(correlationId, "Default");
        var targetRange = CreateTargetRangeSchedule(correlationId, "Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId, [basal], [carbRatio], [sensitivity], [targetRange]);

        var result = await _sut.GetCurrentProfileAsync();

        result.Should().NotBeNull();
        result!.DefaultProfile.Should().Be("Default");
        result.Mills.Should().Be(settings.Mills);
        result.Store.Should().ContainKey("Default");

        var data = result.Store["Default"];
        data.Basal.Should().HaveCount(1);
        data.CarbRatio.Should().HaveCount(1);
        data.Sens.Should().HaveCount(1);
        data.TargetLow.Should().HaveCount(1);
        data.TargetHigh.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(0.0, null)]
    [InlineData(4.0, 4.0)]
    public async Task GetCurrentProfileAsync_ADiaOfZeroIsNotSet_SoTheProfileHasNoDia(double stored, double? expected)
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(CreateTherapySettings(correlationId: correlationId, dia: stored));
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetCurrentProfileAsync();

        result!.Store["Default"].Dia.Should().Be(expected);
    }

    [Fact]
    public async Task GetCurrentProfileAsync_SettingsWithNoAbsorptionRate_ProjectAProfileWithNoCarbsHr()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(CreateTherapySettings(correlationId: correlationId, carbsHr: null));
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetCurrentProfileAsync();

        result!.Store["Default"].CarbsHr.Should().BeNull();
    }

    #endregion

    #region GetProfileByIdAsync

    [Fact]
    public async Task GetProfileByIdAsync_ByLegacyId_ReturnsProfile()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "abc123");

        _therapyRepo.Setup(r => r.GetByLegacyIdsAsync(It.Is<IEnumerable<string>>(ids => ids.Contains("abc123")), default))
            .ReturnsAsync([settings]);
        SetupDocumentRows(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetProfileByIdAsync("abc123");

        result.Should().NotBeNull();
        result!.Id.Should().Be("abc123");
    }

    [Fact]
    public async Task GetProfileByIdAsync_ByGuid_ReturnsProfile()
    {
        var id = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(id: id, correlationId: correlationId);

        _therapyRepo.Setup(r => r.GetByIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == id), default))
            .ReturnsAsync([settings]);
        SetupDocumentRows(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetProfileByIdAsync(id.ToString());

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetProfileByIdAsync_NotFound_ReturnsNull()
    {
        var result = await _sut.GetProfileByIdAsync("missing");

        result.Should().BeNull();
    }

    #endregion

    #region GetProfilesAsync

    [Fact]
    public async Task GetProfilesAsync_ReturnsPaginatedProfiles()
    {
        var corr1 = Guid.NewGuid();
        var corr2 = Guid.NewGuid();
        var settings1 = CreateTherapySettings(correlationId: corr1, profileName: "Default");
        var settings2 = CreateTherapySettings(correlationId: corr2, profileName: "Weekday");

        _therapyRepo.Setup(r => r.GetDocumentsAsync(5, 0, true, default))
            .ReturnsAsync([[settings1], [settings2]]);
        SetupCorrelationLookups(corr1);
        SetupCorrelationLookups(corr2);

        var result = (await _sut.GetProfilesAsync(count: 5, skip: 0)).ToList();

        result.Should().HaveCount(2);
        result[0].DefaultProfile.Should().Be("Default");
        result[1].DefaultProfile.Should().Be("Weekday");
    }

    [Fact]
    public async Task GetProfilesAsync_Ascending_PagesFromTheOldestProfile()
    {
        var corr = Guid.NewGuid();
        _therapyRepo.Setup(r => r.GetDocumentsAsync(1, 0, false, default))
            .ReturnsAsync([[CreateTherapySettings(correlationId: corr, profileName: "Oldest")]]);
        SetupCorrelationLookups(corr);

        var result = (await _sut.GetProfilesAsync(count: 1, skip: 0, descending: false)).ToList();

        result.Should().ContainSingle().Which.DefaultProfile.Should().Be("Oldest");
        _therapyRepo.Verify(r => r.GetDocumentsAsync(1, 0, true, default), Times.Never);
    }

    [Fact]
    public async Task GetProfilesAsync_EmptyRepo_ReturnsEmpty()
    {
        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default)).ReturnsAsync([]);

        var result = await _sut.GetProfilesAsync();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetProfilesAsync_DocumentWithSeveralStores_IsOneProfileCarryingEveryStore_NamedByItsDefault()
    {
        var correlationId = Guid.NewGuid();
        var day = CreateTherapySettings(correlationId: correlationId, profileName: "Day", legacyId: "doc1:Day");
        var night = CreateTherapySettings(correlationId: correlationId, profileName: "Night", legacyId: "doc1:Night");
        night.IsDefault = true;

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default)).ReturnsAsync([[day, night]]);
        SetupCorrelationLookups(
            correlationId,
            basals: [CreateBasalSchedule(correlationId, "Day"), CreateBasalSchedule(correlationId, "Night")]);

        var result = (await _sut.GetProfilesAsync()).ToList();

        var profile = result.Should().ContainSingle().Subject;
        profile.Id.Should().Be("doc1");
        profile.DefaultProfile.Should().Be("Night");
        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night");
        profile.Store["Day"].Basal.Should().ContainSingle();
        profile.Store["Night"].Basal.Should().ContainSingle();
    }

    private async Task<Profile> ServeDocumentAsync(string? storedDefault, string? chosen)
    {
        var correlationId = Guid.NewGuid();
        var alpha = CreateTherapySettings(correlationId: correlationId, profileName: "Alpha", legacyId: "doc1:Alpha");
        var beta = CreateTherapySettings(correlationId: correlationId, profileName: "Beta", legacyId: "doc1:Beta");
        alpha.DocumentDefaultProfile = storedDefault;
        beta.DocumentDefaultProfile = storedDefault;
        alpha.IsDefault = chosen == "Alpha";
        beta.IsDefault = chosen == "Beta";

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default)).ReturnsAsync([[alpha, beta]]);
        SetupCorrelationLookups(
            correlationId,
            basals: [CreateBasalSchedule(correlationId, "Alpha"), CreateBasalSchedule(correlationId, "Beta")]);

        return (await _sut.GetProfilesAsync()).Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task GetProfilesAsync_StoredDefaultNamingNoStore_IsServedAsStored()
    {
        var profile = await ServeDocumentAsync("Missing", chosen: null);

        profile.DefaultProfile.Should().Be("Missing");
        profile.Store.Keys.Should().BeEquivalentTo("Alpha", "Beta");
    }

    [Fact]
    public async Task GetProfilesAsync_StoredDefaultNamingAHeldStore_IsServedAsBefore()
    {
        var profile = await ServeDocumentAsync("Beta", chosen: null);

        profile.DefaultProfile.Should().Be("Beta");
    }

    [Fact]
    public async Task GetProfilesAsync_StoredDefaultNamingNoStore_YieldsToTheTenantsChosenDefault()
    {
        var profile = await ServeDocumentAsync("Missing", chosen: "Beta");

        profile.DefaultProfile.Should().Be("Beta");
    }

    [Fact]
    public async Task GetProfilesAsync_StoredDefaultNamingNoStore_YieldsToAChosenDefaultTheStoreIndexHolds()
    {
        _therapyRepo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProfileStoreRow("doc1", true, "Alpha", new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc), false, "Missing"),
                new ProfileStoreRow("doc1", true, "Beta", new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc), true, "Missing"),
            ]);

        var profile = await ServeDocumentAsync("Missing", chosen: null);

        profile.DefaultProfile.Should().Be("Beta");
    }

    [Fact]
    public async Task GetProfilesAsync_NoStoredDefault_IsServedTheStoreInForce()
    {
        var profile = await ServeDocumentAsync(null, chosen: null);

        profile.DefaultProfile.Should().Be("Alpha");
    }

    [Fact]
    public async Task GetProfilesAsync_DefaultStoreOlderThanItsSibling_StillNamesTheDocument()
    {
        var correlationId = Guid.NewGuid();
        var night = CreateTherapySettings(correlationId: correlationId, profileName: "Night", legacyId: "doc1:Night");
        night.IsDefault = true;
        var day = CreateTherapySettings(correlationId: correlationId, profileName: "Day", legacyId: "doc1:Day");
        day.Timestamp = night.Timestamp.AddDays(1);
        day.StartDate = "2025-06-02T12:00:00.000Z";

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default)).ReturnsAsync([[day, night]]);
        SetupCorrelationLookups(correlationId);

        var profile = (await _sut.GetProfilesAsync()).Should().ContainSingle().Subject;

        profile.DefaultProfile.Should().Be("Night");
        profile.Mills.Should().Be(night.Mills);
        profile.Store.Keys.Should().BeEquivalentTo("Day", "Night");
    }

    #endregion

    #region CountProfilesAsync

    [Fact]
    public async Task CountProfilesAsync_CountsDocuments()
    {
        _therapyRepo.Setup(r => r.CountDocumentsAsync(default)).ReturnsAsync(2);

        var result = await _sut.CountProfilesAsync();

        result.Should().Be(2);
    }

    #endregion

    #region Profile Assembly

    /// <summary>
    /// A row decomposed before <c>startDate</c> led may record one its versions do not start at; the
    /// document serves their start, so a client saving it back does not move them.
    /// </summary>
    [Fact]
    public async Task ServesTheVersionsStart_WhenTheRecordedStartDateDisagrees()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, startDate: "2025-01-15T00:00:00.000Z");

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetCurrentProfileAsync();

        result!.StartDate.Should().Be("2025-06-01T12:00:00.000Z");
    }

    [Fact]
    public async Task AssemblesScalarFieldsFromTherapySettings()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(
            correlationId: correlationId,
            profileName: "NightMode",
            timezone: "America/New_York",
            units: "mmol/L",
            dia: 4.5,
            carbsHr: 30,
            delay: 15,
            enteredBy: "Loop",
            isExternallyManaged: true,
            startDate: "2025-01-15T00:00:00.000Z");
        settings.Timestamp = new DateTime(2025, 1, 15, 0, 0, 0, DateTimeKind.Utc);

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetCurrentProfileAsync();

        result.Should().NotBeNull();
        result!.DefaultProfile.Should().Be("NightMode");
        result.Units.Should().Be("mmol/L");
        result.EnteredBy.Should().Be("Loop");
        result.IsExternallyManaged.Should().BeTrue();
        result.StartDate.Should().Be("2025-01-15T00:00:00.000Z");

        var data = result.Store["NightMode"];
        data.Dia.Should().Be(4.5);
        data.CarbsHr.Should().Be(30);
        data.Delay.Should().Be(15);
        data.Timezone.Should().Be("America/New_York");
        data.Units.Should().Be("mmol/L");
    }

    [Fact]
    public async Task TargetRange_SplitsIntoTargetLowAndTargetHigh()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);
        var targetRange = new TargetRangeSchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = "Default",
            Entries =
            [
                new TargetRangeEntry { Time = "00:00", Low = 80, High = 120, TimeAsSeconds = 0 },
                new TargetRangeEntry { Time = "06:00", Low = 90, High = 130, TimeAsSeconds = 21600 },
                new TargetRangeEntry { Time = "22:00", Low = 70, High = 110, TimeAsSeconds = 79200 },
            ]
        };

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId, targetRanges: [targetRange]);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];

        data.TargetLow.Should().HaveCount(3);
        data.TargetLow[0].Time.Should().Be("00:00");
        data.TargetLow[0].Value.Should().Be(80);
        data.TargetLow[0].TimeAsSeconds.Should().Be(0);
        data.TargetLow[1].Value.Should().Be(90);
        data.TargetLow[2].Value.Should().Be(70);

        data.TargetHigh.Should().HaveCount(3);
        data.TargetHigh[0].Value.Should().Be(120);
        data.TargetHigh[1].Value.Should().Be(130);
        data.TargetHigh[2].Value.Should().Be(110);
    }

    [Fact]
    public async Task ScheduleEntries_MapToTimeValues()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);
        var basal = new BasalSchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = "Default",
            Entries =
            [
                new ScheduleEntry { Time = "00:00", Value = 0.8, TimeAsSeconds = 0 },
                new ScheduleEntry { Time = "08:00", Value = 1.2, TimeAsSeconds = 28800 },
            ]
        };

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId, basals: [basal]);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().HaveCount(2);
        data.Basal[0].Time.Should().Be("00:00");
        data.Basal[0].Value.Should().Be(0.8);
        data.Basal[0].TimeAsSeconds.Should().Be(0);
        data.Basal[1].Time.Should().Be("08:00");
        data.Basal[1].Value.Should().Be(1.2);
        data.Basal[1].TimeAsSeconds.Should().Be(28800);
    }

    [Fact]
    public async Task MultipleNamedProfiles_EachGetOwnStoreKey()
    {
        var corr1 = Guid.NewGuid();
        var corr2 = Guid.NewGuid();
        var settings1 = CreateTherapySettings(correlationId: corr1, profileName: "Default");
        var settings2 = CreateTherapySettings(correlationId: corr2, profileName: "Exercise");

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default))
            .ReturnsAsync([[settings1], [settings2]]);
        SetupCorrelationLookups(corr1);
        SetupCorrelationLookups(corr2);

        var result = (await _sut.GetProfilesAsync()).ToList();

        result[0].Store.Should().ContainKey("Default");
        result[0].Store.Should().NotContainKey("Exercise");
        result[1].Store.Should().ContainKey("Exercise");
        result[1].Store.Should().NotContainKey("Default");
    }

    [Fact]
    public async Task MissingSchedules_ProducesEmptyLists()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);

        SetupGetLatest(settings);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().BeEmpty();
        data.CarbRatio.Should().BeEmpty();
        data.Sens.Should().BeEmpty();
        data.TargetLow.Should().BeEmpty();
        data.TargetHigh.Should().BeEmpty();
    }

    [Fact]
    public async Task NoCorrelationId_FallsBackToProfileNameLookup()
    {
        var settings = CreateTherapySettings(correlationId: null, profileName: "Default");
        var basal = CreateBasalSchedule(null, "Default");

        SetupGetLatest(settings);
        _basals.Add(basal);

        var result = await _sut.GetCurrentProfileAsync();

        result.Should().NotBeNull();
        result!.Store["Default"].Basal.Should().HaveCount(1);
    }

    [Fact]
    public async Task NoCorrelationId_ServesTheNewestScheduleFiledUnderTheProfileName()
    {
        var settings = CreateTherapySettings(correlationId: null, profileName: "Default");
        var older = CreateBasalSchedule(null, "Default", value: 0.5);
        older.Timestamp = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var newer = CreateBasalSchedule(null, "Default", value: 0.8);
        newer.Timestamp = new DateTime(2025, 5, 2, 0, 0, 0, DateTimeKind.Utc);

        SetupGetLatest(settings);
        _basals.AddRange([older, newer]);

        var result = await _sut.GetCurrentProfileAsync();

        result!.Store["Default"].Basal.Should().ContainSingle().Which.Value.Should().Be(0.8);
    }

    /// <summary>
    /// A correlated row is served from its correlation group only; a newer row filed under the same
    /// store name belongs to another upload.
    /// </summary>
    [Fact]
    public async Task CorrelatedRow_IsNotServedTheNewestScheduleFiledUnderItsName()
    {
        var correlationId = Guid.NewGuid();
        var correlated = CreateTherapySettings(correlationId: correlationId, profileName: "Default");
        var uncorrelated = CreateTherapySettings(correlationId: null, profileName: "Default");
        var nameRow = CreateBasalSchedule(null, "Default", value: 2.5);
        nameRow.Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default))
            .ReturnsAsync([[correlated], [uncorrelated]]);
        SetupCorrelationLookups(correlationId, basals: [CreateBasalSchedule(correlationId, "Default", value: 1.0)]);
        _basals.Add(nameRow);

        var result = (await _sut.GetProfilesAsync()).ToList();

        result[0].Store["Default"].Basal.Should().ContainSingle().Which.Value.Should().Be(1.0);
        result[1].Store["Default"].Basal.Should().ContainSingle().Which.Value.Should().Be(2.5);
    }

    /// <summary>
    /// A page reads each schedule kind with one query per rule, whatever its number of documents and
    /// stores. Every row here takes a different rule, and correlation groups span several stores.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 3)]
    public async Task GetProfilesAsync_ReadsEachScheduleKindWithAFixedNumberOfQueries(int documentCount, int storeCount)
    {
        var documents = new List<IReadOnlyList<TherapySettings>>();
        for (var d = 0; d < documentCount; d++)
        {
            var correlationId = Guid.NewGuid();
            var rows = new List<TherapySettings>();
            for (var s = 0; s < storeCount; s++)
            {
                var store = $"Store {s}";
                var value = d * 10 + s + 1;
                switch (s % 3)
                {
                    case 0:
                        rows.Add(CreateTherapySettings(correlationId: correlationId, profileName: store));
                        SetupCorrelationLookups(correlationId, basals: [CreateBasalSchedule(correlationId, store, value)]);
                        break;
                    case 1:
                        rows.Add(CreateTherapySettings(profileName: $"{store} of {d}"));
                        _basals.Add(CreateBasalSchedule(null, $"{store} of {d}", value));
                        break;
                    default:
                        var legacyId = $"profile{d}:{store}";
                        rows.Add(CreateTherapySettings(correlationId: correlationId, profileName: store, legacyId: legacyId));
                        SetupLegacyIdLookups(legacyId, store, value);
                        break;
                }
            }

            documents.Add(rows);
        }

        _therapyRepo.Setup(r => r.GetDocumentsAsync(10, 0, true, default)).ReturnsAsync(documents);

        var result = (await _sut.GetProfilesAsync()).ToList();

        for (var d = 0; d < documentCount; d++)
        {
            for (var s = 0; s < storeCount; s++)
            {
                var store = s % 3 == 1 ? $"Store {s} of {d}" : $"Store {s}";
                result[d].Store[store].Basal.Should().ContainSingle()
                    .Which.Value.Should().Be(d * 10 + s + 1, $"document {d} store {s} reads its own schedule");
            }
        }

        _basalRepo.Verify(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), default), Times.Once);
        _basalRepo.Verify(r => r.GetNewestByProfileNamesAsync(It.IsAny<IEnumerable<string>>(), default), Times.Once);
        _basalRepo.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), default), Times.AtMostOnce);
        _basalRepo.Verify(r => r.GetByCorrelationIdAsync(It.IsAny<Guid>(), default), Times.Never);
        _basalRepo.Verify(r => r.GetByProfileNameAsync(It.IsAny<string>(), default), Times.Never);
        _basalRepo.Verify(r => r.GetByLegacyIdAsync(It.IsAny<string>(), default), Times.Never);
        _basalRepo.Invocations.Should().HaveCountLessThanOrEqualTo(3);
        _carbRatioRepo.Invocations.Should().HaveCountLessThanOrEqualTo(3);
        _sensitivityRepo.Invocations.Should().HaveCountLessThanOrEqualTo(3);
        _targetRangeRepo.Invocations.Should().HaveCountLessThanOrEqualTo(3);
    }

    /// <summary>
    /// One correlation id spans every store in a profile upload, so the correlated rows carry the
    /// other stores' schedules too. Serving one of those would hand an AID consumer another store's
    /// basal rates, carb ratios and targets.
    /// </summary>
    [Fact]
    public async Task CorrelationLookupReturnsAnotherStore_IsNotServed()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, profileName: "Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(
            correlationId,
            basals: [CreateBasalSchedule(correlationId, "Night")],
            carbRatios: [CreateCarbRatioSchedule(correlationId, "Night")],
            sensitivities: [CreateSensitivitySchedule(correlationId, "Night")],
            targetRanges: [CreateTargetRangeSchedule(correlationId, "Night")]);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().BeEmpty("a schedule belonging to another store must not be served here");
        data.CarbRatio.Should().BeEmpty();
        data.Sens.Should().BeEmpty();
        data.TargetLow.Should().BeEmpty();
        data.TargetHigh.Should().BeEmpty();
    }

    /// <summary>
    /// The decoy here is what splitting the <c>"{profileId}:{storeName}"</c> legacy id on its first
    /// colon would yield for this store, so a name-derived match would serve the wrong schedule.
    /// </summary>
    [Fact]
    public async Task CorrelationLookup_MatchesTheStoreNameVerbatimWhenItContainsAColon()
    {
        var correlationId = Guid.NewGuid();
        const string storeName = "u200 sedentary (120%) 4/16/24 08:09";
        var settings = CreateTherapySettings(
            correlationId: correlationId,
            profileName: storeName,
            legacyId: $"profile1:{storeName}");

        SetupGetLatest(settings);
        SetupCorrelationLookups(
            correlationId,
            basals:
            [
                new BasalSchedule
                {
                    ProfileName = "u200 sedentary (120%) 4/16/24 08",
                    Entries = [new ScheduleEntry { Time = "00:00", Value = 0.4, TimeAsSeconds = 0 }],
                },
                new BasalSchedule
                {
                    ProfileName = storeName,
                    Entries = [new ScheduleEntry { Time = "00:00", Value = 1.5, TimeAsSeconds = 0 }],
                },
            ]);

        var result = await _sut.GetCurrentProfileAsync();

        result!.Store[storeName].Basal.Should().ContainSingle().Which.Value.Should().Be(1.5);
    }

    [Fact]
    public async Task LegacyId_ExtractsProfileIdPrefix()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(
            correlationId: correlationId,
            legacyId: "507f1f77bcf86cd799439011:Default");

        SetupDocumentRows(settings);
        SetupCorrelationLookups(correlationId);

        var result = await _sut.GetProfileByIdAsync("507f1f77bcf86cd799439011");

        result.Should().NotBeNull();
        result!.Id.Should().Be("507f1f77bcf86cd799439011");
    }

    #endregion

    #region Glucose units

    [Theory]
    [InlineData("mmol")]
    [InlineData("mmol/L")]
    public async Task GetCurrentProfileAsync_MmolProfile_ReturnsGlucoseValuesInMmol(string units)
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, units: units);
        var sensitivity = CreateSensitivitySchedule(correlationId);
        sensitivity.Entries =
        [
            new ScheduleEntry { Time = "00:00", Value = 63, TimeAsSeconds = 0 },
            new ScheduleEntry { Time = "04:00", Value = 58, TimeAsSeconds = 14400 },
        ];
        var targetRange = CreateTargetRangeSchedule(correlationId);
        targetRange.Entries = [new TargetRangeEntry { Time = "00:00", Low = 90, High = 99, TimeAsSeconds = 0 }];

        SetupGetLatest(settings);
        SetupCorrelationLookups(
            correlationId,
            basals: [CreateBasalSchedule(correlationId)],
            carbRatios: [CreateCarbRatioSchedule(correlationId)],
            sensitivities: [sensitivity],
            targetRanges: [targetRange]);

        var result = await _sut.GetCurrentProfileAsync();

        result!.Units.Should().Be(units);
        var data = result.Store["Default"];
        data.Sens.Select(s => s.Value).Should().Equal(3.5, 3.2);
        data.TargetLow.Single().Value.Should().Be(5.0);
        data.TargetHigh.Single().Value.Should().Be(5.5);
        data.Basal.Single().Value.Should().Be(1.0, "basal is U/h, not glucose-unit-dependent");
        data.CarbRatio.Single().Value.Should().Be(10.0, "carb ratio is g/U, not glucose-unit-dependent");
    }

    [Fact]
    public async Task GetCurrentProfileAsync_MgdlProfile_ReturnsGlucoseValuesUnchanged()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, units: "mg/dL");

        SetupGetLatest(settings);
        SetupCorrelationLookups(
            correlationId,
            sensitivities: [CreateSensitivitySchedule(correlationId)],
            targetRanges: [CreateTargetRangeSchedule(correlationId)]);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Sens.Single().Value.Should().Be(50.0);
        data.TargetLow.Single().Value.Should().Be(80);
        data.TargetHigh.Single().Value.Should().Be(120);
    }

    #endregion

    #region Remote-control registration

    private static readonly DateTime RowWritten = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static RemoteControlRegistration Registration(DateTime modifiedAt, string token = "fake-token-new") => new()
    {
        DataSource = "trio",
        DeviceToken = token,
        BundleIdentifier = "org.example.Trio",
        IsAPNSProduction = true,
        TeamId = "ABCDE12345",
        RemoteCommands = ["bolus"],
        ExtraFields = new() { ["watchDeviceToken"] = JsonSerializer.SerializeToElement("fake-watch-token") },
        ModifiedAt = modifiedAt,
    };

    /// <summary>The registrations as <paramref name="newest"/> leaves them, last changed at <paramref name="changedAt"/> (its own write by default).</summary>
    private void Registered(RemoteControlRegistration? newest, DateTime? changedAt = null)
    {
        _registrations.Setup(r => r.GetNewestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(newest);
        _registrations.Setup(r => r.GetLastChangedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(changedAt ?? newest?.ModifiedAt);
    }

    /// <summary>
    /// A row decomposed from a legacy upload whose fields were written at <paramref name="uploadedAt"/>
    /// (<see cref="RowWritten"/> by default; none, as before the stamp, when <paramref name="stamped"/> is false).
    /// </summary>
    private static TherapySettings UploadedWithTheFields(Guid correlationId, DateTime? uploadedAt = null, bool stamped = true)
    {
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "uploaded:Default");
        settings.IsAPNSProduction = false;
        settings.ModifiedAt = uploadedAt ?? RowWritten;
        settings.AdditionalProperties = ProfileUploaderFields.Keep(null, new Profile
        {
            DeviceToken = "fake-token-old",
            BundleIdentifier = "org.example.Trio",
            ScheduledSwitches = JsonSerializer.SerializeToElement(new[] { new { id = "A1", profile = "Weekend", weekday = 7, time = 0 } }),
            ExtensionData = new() { ["oldField"] = JsonSerializer.SerializeToElement(1) },
        }, stamped ? uploadedAt ?? RowWritten : null);
        return settings;
    }

    [Fact]
    public async Task TheNewestDocument_WithoutTheFields_ServesTheRegistration_HoweverOldItIs()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(CreateTherapySettings(correlationId: correlationId));
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten.AddDays(-30)));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().Be("fake-token-new");
        profile.IsAPNSProduction.Should().BeTrue();
        profile.TeamId.Should().Be("ABCDE12345");
        profile.RemoteCommands!.Value.GetRawText().Should().Be("""["bolus"]""");
        profile.ExtensionData!.Keys.Should().Equal("watchDeviceToken");
        profile.SrvModified.Should().Be(RowWritten.ToMills(), "the row is newer than the registration");
        _therapyRepo.Verify(r => r.GetNewestDocumentIdAsync(It.IsAny<CancellationToken>()), Times.Never,
            "the first document of a first page is the newest");
    }

    [Fact]
    public async Task ARegistrationWrittenAfterTheUpload_ReplacesEveryFieldOfIt_AndStampsTheDocument()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(UploadedWithTheFields(correlationId));
        SetupCorrelationLookups(correlationId);
        var written = RowWritten.AddMinutes(5);
        Registered(Registration(written));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().Be("fake-token-new");
        profile.IsAPNSProduction.Should().BeTrue();
        profile.ScheduledSwitches.Should().BeNull("the registration has none, and the upload's are older");
        profile.ExtensionData!.Keys.Should().Equal("watchDeviceToken");
        profile.SrvModified.Should().Be(written.ToMills());
    }

    [Fact]
    public async Task AnUploadWrittenAfterTheRegistration_IsServedAsUploaded()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(UploadedWithTheFields(correlationId));
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten.AddMinutes(-5)));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().Be("fake-token-old");
        profile.IsAPNSProduction.Should().BeFalse();
        profile.ScheduledSwitches.Should().NotBeNull();
        profile.ExtensionData!.Keys.Should().Equal("oldField");
        profile.SrvModified.Should().Be(RowWritten.ToMills());
    }

    [Fact]
    public async Task OnlyTheNewestDocumentOfAPage_ServesTheRegistration()
    {
        var newer = CreateTherapySettings(legacyId: "newer:Default");
        var older = CreateTherapySettings(legacyId: "older:Default");
        _therapyRepo.Setup(r => r.GetDocumentsAsync(2, 0, true, default)).ReturnsAsync([[newer], [older]]);
        Registered(Registration(RowWritten));

        var profiles = (await _sut.GetProfilesAsync(count: 2)).ToList();

        profiles.Select(p => p.DeviceToken).Should().Equal("fake-token-new", null);
    }

    [Fact]
    public async Task APageThatSkipsTheNewestDocument_ServesNoRegistration()
    {
        var older = CreateTherapySettings(legacyId: "older:Default");
        _therapyRepo.Setup(r => r.GetDocumentsAsync(1, 1, true, default)).ReturnsAsync([[older]]);
        _therapyRepo.Setup(r => r.GetNewestDocumentIdAsync(default)).ReturnsAsync("newer");
        Registered(Registration(RowWritten));

        var profiles = (await _sut.GetProfilesAsync(count: 1, skip: 1)).ToList();

        profiles.Single().DeviceToken.Should().BeNull();
    }

    [Theory]
    [InlineData("doc", "fake-token-new")]
    [InlineData("another", null)]
    public async Task ADocumentReadById_ServesTheRegistrationOnlyWhenItIsTheNewest(string newest, string? served)
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "doc:Default");
        SetupDocumentRows(settings);
        SetupCorrelationLookups(correlationId);
        _therapyRepo.Setup(r => r.GetNewestDocumentIdAsync(default)).ReturnsAsync(newest);
        Registered(Registration(RowWritten));

        var profile = await _sut.GetProfileByIdAsync("doc");

        profile!.DeviceToken.Should().Be(served);
    }

    [Fact]
    public async Task ARowEditedAfterTheRegistration_DoesNotBringBackTheOlderUploadsFields()
    {
        var correlationId = Guid.NewGuid();
        var settings = UploadedWithTheFields(correlationId);
        settings.ModifiedAt = RowWritten.AddHours(1); // a default switch or a V4 settings write, after the registration
        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten.AddMinutes(5)));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().Be("fake-token-new", "the fields were uploaded before the registration, whenever the row last moved");
    }

    [Fact]
    public async Task AnUploadStoredBeforeTheStamp_CountsAsOlderThanAnyRegistration()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(UploadedWithTheFields(correlationId, stamped: false));
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten.AddDays(-30)));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().Be("fake-token-new");
    }

    [Fact]
    public async Task OnceEveryRegistrationIsDeleted_TheNewestDocumentIsStampedByTheDelete()
    {
        var correlationId = Guid.NewGuid();
        SetupGetLatest(CreateTherapySettings(correlationId: correlationId));
        SetupCorrelationLookups(correlationId);
        var deletedAt = RowWritten.AddDays(1);
        Registered(null, changedAt: deletedAt);

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.DeviceToken.Should().BeNull();
        profile.SrvModified.Should().Be(deletedAt.ToMills(), "a follower revalidating must not keep the deleted token");
    }

    [Fact]
    public async Task ALoopDocumentWithATokenInItsLoopSettings_KeepsItsOwnApnsEnvironment()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);
        settings.IsAPNSProduction = false;
        settings.LoopSettings = new LoopProfileSettings { DeviceToken = "fake-loop-token", BundleIdentifier = "org.example.Loop" };
        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten.AddMinutes(5)));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.IsAPNSProduction.Should().BeFalse("Loop's push sends to the loopSettings token, so the environment is that build's");
        profile.LoopSettings!.DeviceToken.Should().Be("fake-loop-token");
    }

    [Fact]
    public async Task ADocumentThatNeverCarriedTheFields_KeepsItsUploadersOwnExtras()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId);
        settings.AdditionalProperties = ProfileUploaderFields.Keep(null, new Profile
        {
            ExtensionData = new() { ["uploaderField"] = JsonSerializer.SerializeToElement("kept") },
        });
        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        Registered(Registration(RowWritten));

        var profile = (await _sut.GetCurrentProfileAsync())!;

        profile.ExtensionData!.Keys.Should().BeEquivalentTo("uploaderField", "watchDeviceToken");
    }

    [Fact]
    public async Task AStoredRead_ServesNoRegistration_AndReadsNone()
    {
        var settings = CreateTherapySettings(legacyId: "doc:Default");
        SetupDocumentRows(settings);
        Registered(Registration(RowWritten));

        var profile = await _sut.GetStoredProfileByIdAsync("doc");

        profile!.DeviceToken.Should().BeNull();
        _registrations.Verify(r => r.GetNewestAsync(It.IsAny<CancellationToken>()), Times.Never);
        _registrations.Verify(r => r.GetLastChangedAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithoutARegistration_TheDocumentsAreNotRanked()
    {
        var settings = CreateTherapySettings(legacyId: "doc:Default");
        SetupDocumentRows(settings);

        await _sut.GetProfileByIdAsync("doc");

        _therapyRepo.Verify(r => r.GetNewestDocumentIdAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// The five siblings are written in separate transactions, so a group can be mid-convergence when
    /// a read arrives. The correlation lookup then finds nothing and, without this fallback, an AID
    /// consumer reading v1/v3 profile is served an empty basal schedule rather than an error.
    /// </summary>
    [Fact]
    public async Task CorrelationLookupMisses_ServesScheduleFromTheSharedLegacyId()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "profile1:Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        SetupLegacyIdLookups("profile1:Default", profileName: "Default");

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().ContainSingle().Which.Value.Should().Be(1.5);
        data.CarbRatio.Should().ContainSingle();
        data.Sens.Should().ContainSingle();
        data.TargetLow.Should().ContainSingle();
    }

    [Fact]
    public async Task CorrelationLookupMisses_AndNoRowUnderTheLegacyId_StaysEmpty()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "profile1:Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        SetupLegacyIdLookups("profile1:Default", profileName: null);

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().BeEmpty();
        data.CarbRatio.Should().BeEmpty();
        data.Sens.Should().BeEmpty();
        data.TargetLow.Should().BeEmpty();
    }

    /// <summary>
    /// The correlation path guards on <c>ProfileName</c>; the fallback must too. A profile name may
    /// contain a colon, so the <c>"{profileId}:{storeName}"</c> legacy id cannot be parsed to recover
    /// the store name, and a renamed row would otherwise serve one store's schedule under another's.
    /// </summary>
    [Fact]
    public async Task CorrelationLookupMisses_AndTheLegacyIdRowIsADifferentStore_StaysEmpty()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "profile1:Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(correlationId);
        SetupLegacyIdLookups("profile1:Default", profileName: "Night");

        var result = await _sut.GetCurrentProfileAsync();

        var data = result!.Store["Default"];
        data.Basal.Should().BeEmpty("a schedule belonging to another store must not be served here");
        data.CarbRatio.Should().BeEmpty();
        data.Sens.Should().BeEmpty();
        data.TargetLow.Should().BeEmpty();
    }

    [Fact]
    public async Task CorrelationHit_IsServedWithoutConsultingTheLegacyIdRow()
    {
        var correlationId = Guid.NewGuid();
        var settings = CreateTherapySettings(correlationId: correlationId, legacyId: "profile1:Default");

        SetupGetLatest(settings);
        SetupCorrelationLookups(
            correlationId,
            basals: [CreateBasalSchedule(correlationId)],
            carbRatios: [CreateCarbRatioSchedule(correlationId)],
            sensitivities: [CreateSensitivitySchedule(correlationId)],
            targetRanges: [CreateTargetRangeSchedule(correlationId)]);
        SetupLegacyIdLookups("profile1:Default", "Default");

        var result = await _sut.GetCurrentProfileAsync();

        result!.Store["Default"].Basal.Should().ContainSingle().Which.Value.Should().Be(1.0);
        _basalRepo.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), default), Times.Never);
        _carbRatioRepo.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), default), Times.Never);
        _sensitivityRepo.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), default), Times.Never);
        _targetRangeRepo.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), default), Times.Never);
    }

    /// <summary>
    /// Schedules stored under <paramref name="legacyId"/> carrying <paramref name="profileName"/>, or
    /// no row at all when it is null.
    /// </summary>
    private void SetupLegacyIdLookups(string legacyId, string? profileName, double basalValue = 1.5)
    {
        if (profileName is null)
            return;

        _basals.Add(new BasalSchedule
        {
            LegacyId = legacyId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = basalValue, TimeAsSeconds = 0 }],
        });
        _carbRatios.Add(new CarbRatioSchedule
        {
            LegacyId = legacyId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = 10.0, TimeAsSeconds = 0 }],
        });
        _sensitivities.Add(new SensitivitySchedule
        {
            LegacyId = legacyId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = 50.0, TimeAsSeconds = 0 }],
        });
        _targetRanges.Add(new TargetRangeSchedule
        {
            LegacyId = legacyId,
            ProfileName = profileName,
            Entries = [new TargetRangeEntry { Time = "00:00", Low = 80, High = 120, TimeAsSeconds = 0 }],
        });
    }

    #region GetProjectedProfileAsync

    private static readonly Guid TenantOne = Guid.Parse("0190aaaa-0000-7000-8000-000000000001");
    private static readonly Guid TenantTwo = Guid.Parse("0190aaaa-0000-7000-8000-000000000002");

    private void SeedSchedulesWithNoSettingsRow(Guid tenant)
    {
        _tenant.SetupGet(t => t.TenantId).Returns(tenant);
        var basal = CreateBasalSchedule(null, value: 0.9);
        basal.Timestamp = new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        basal.ModifiedAt = new DateTime(2025, 7, 2, 0, 0, 0, DateTimeKind.Utc);
        var carbRatio = CreateCarbRatioSchedule(null);
        carbRatio.ModifiedAt = new DateTime(2025, 7, 3, 0, 0, 0, DateTimeKind.Utc);
        basal.CreatedAt = new DateTime(2025, 6, 5, 0, 0, 0, DateTimeKind.Utc);
        carbRatio.CreatedAt = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        carbRatio.Timestamp = new DateTime(2025, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        _basals.Add(basal);
        _carbRatios.Add(carbRatio);
        var sensitivity = CreateSensitivitySchedule(null);
        sensitivity.Timestamp = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        sensitivity.CreatedAt = new DateTime(2025, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        _sensitivities.Add(sensitivity);
    }

    [Fact]
    public async Task GetProjectedProfileAsync_SchedulesAndNoStoredDocument_AssemblesThemWithoutInventingAField()
    {
        SeedSchedulesWithNoSettingsRow(TenantOne);

        var projected = await _sut.GetProjectedProfileAsync();

        projected.Should().NotBeNull();
        projected!.Id.Should().MatchRegex("^[0-9a-f]{24}$");
        projected.DefaultProfile.Should().Be("Default");
        var store = projected.Store.Should().ContainSingle().Which.Value;
        store.Basal.Should().ContainSingle().Which.Value.Should().Be(0.9);
        store.CarbRatio.Should().ContainSingle().Which.Value.Should().Be(10.0);
        store.Sens.Should().ContainSingle().Which.Value.Should().Be(50.0);
        store.TargetLow.Should().BeEmpty();
        store.Dia.Should().BeNull();
        store.Delay.Should().BeNull();
        System.Text.Json.JsonSerializer.Serialize(store).Should().NotContain("\"delay\"");
        store.Timezone.Should().BeNull();
        store.Units.Should().BeNull();
        store.CarbsHr.Should().BeNull();
        projected.Mills.Should().Be(new DateTimeOffset(2025, 7, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            "the newest schedule version is the one in force");
        projected.CreatedAt.Should().StartWith("2025-06-01", "the oldest schedule write is when it came to be");
        projected.SrvModified.Should().Be(new DateTimeOffset(2025, 7, 3, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            "the newest schedule write stamps it");
    }

    [Fact]
    public async Task GetProjectedProfileAsync_KeepsItsIdAcrossReadsAndGivesAnotherTenantAnother()
    {
        SeedSchedulesWithNoSettingsRow(TenantOne);
        var first = await _sut.GetProjectedProfileAsync();
        var second = await _sut.GetProjectedProfileAsync();
        _tenant.SetupGet(t => t.TenantId).Returns(TenantTwo);
        var other = await _sut.GetProjectedProfileAsync();

        first!.Id.Should().Be("9b05cf15cbe51f4a7f5fffdb", "the id is a fixed function of the tenant, so it survives a restart");
        second!.Id.Should().Be(first.Id);
        other!.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task GetProjectedProfileAsync_ABasalScheduleAlone_IsNull()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        _basals.Add(CreateBasalSchedule(null));

        (await _sut.GetProjectedProfileAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetProjectedProfileAsync_CarbRatioAndSensitivityWithoutBasal_IsNull()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        _carbRatios.Add(CreateCarbRatioSchedule(null));
        _sensitivities.Add(CreateSensitivitySchedule(null));

        (await _sut.GetProjectedProfileAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetProjectedProfileAsync_BasalAndCarbRatioWithoutSensitivity_IsNull()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        _basals.Add(CreateBasalSchedule(null));
        _carbRatios.Add(CreateCarbRatioSchedule(null));
        _targetRanges.Add(CreateTargetRangeSchedule(null));

        (await _sut.GetProjectedProfileAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetProjectedProfileAsync_OnlyAWeekendStore_IsServedWithWeekendAsItsDefault()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        SeedStore("Weekend");

        var projected = await _sut.GetProjectedProfileAsync();

        projected!.DefaultProfile.Should().Be("Weekend");
        projected.Store.Keys.Should().BeEquivalentTo("Weekend");
    }

    [Fact]
    public async Task GetProjectedProfileAsync_TwoStores_ServesBothAndDefaultsToDefault()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        SeedStore("Weekend", new DateTime(2025, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        SeedStore("Default", new DateTime(2025, 8, 1, 0, 0, 0, DateTimeKind.Utc));

        var projected = await _sut.GetProjectedProfileAsync();

        projected!.Store.Keys.Should().BeEquivalentTo("Default", "Weekend");
        projected.DefaultProfile.Should().Be("Default");
    }

    [Theory]
    [InlineData("Weekend", "Work")]
    [InlineData("Work", "Weekend")]
    public async Task GetProjectedProfileAsync_NoDefaultStore_DefaultsToTheStoreOfTheNewestSchedule(string newer, string older)
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        SeedStore(older, new DateTime(2025, 8, 1, 0, 0, 0, DateTimeKind.Utc));
        SeedStore(newer, new DateTime(2025, 9, 1, 0, 0, 0, DateTimeKind.Utc));

        var projected = await _sut.GetProjectedProfileAsync();

        projected!.Store.Keys.Should().BeEquivalentTo("Weekend", "Work");
        projected.DefaultProfile.Should().Be(newer);
    }

    [Fact]
    public async Task GetProjectedProfileAsync_AStoreMissingAKind_IsLeftOutWhileAnotherIsServed()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);
        SeedStore("Default");
        _basals.Add(CreateBasalSchedule(null, "Weekend"));
        _carbRatios.Add(CreateCarbRatioSchedule(null, "Weekend"));

        var projected = await _sut.GetProjectedProfileAsync();

        projected!.Store.Keys.Should().BeEquivalentTo("Default");
        projected.DefaultProfile.Should().Be("Default");
    }

    private void SeedStore(string name, DateTime? timestamp = null)
    {
        var at = timestamp ?? new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var basal = CreateBasalSchedule(null, name);
        var carbRatio = CreateCarbRatioSchedule(null, name);
        var sensitivity = CreateSensitivitySchedule(null, name);
        basal.Timestamp = carbRatio.Timestamp = sensitivity.Timestamp = at;
        _basals.Add(basal);
        _carbRatios.Add(carbRatio);
        _sensitivities.Add(sensitivity);
    }

    [Fact]
    public async Task GetProjectedProfileAsync_AStoredDocumentExists_IsNull()
    {
        SeedSchedulesWithNoSettingsRow(TenantOne);
        _therapyRepo.Setup(r => r.GetNewestDocumentIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5f8d0c1e8a7b4c3d9e5f0001");

        (await _sut.GetProjectedProfileAsync()).Should().BeNull();
    }

    [Fact]
    public async Task GetProjectedProfileAsync_NoScheduleAndNoDocument_IsNull()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(TenantOne);

        (await _sut.GetProjectedProfileAsync()).Should().BeNull();
    }

    [Fact]
    public async Task TheProjection_IsNotInTheStoredReads()
    {
        SeedSchedulesWithNoSettingsRow(TenantOne);
        _therapyRepo.Setup(r => r.GetDocumentsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await _sut.GetProfilesAsync()).Should().BeEmpty();
        (await _sut.GetCurrentProfileAsync()).Should().BeNull();
        (await _sut.GetProfileByIdAsync("5f8d0c1e8a7b4c3d9e5f0001")).Should().BeNull();
    }

    #endregion

    private static TherapySettings CreateTherapySettings(
        Guid? id = null,
        Guid? correlationId = null,
        string profileName = "Default",
        string? legacyId = null,
        string? timezone = null,
        string? units = null,
        double dia = 3.0,
        int? carbsHr = 20,
        int delay = 20,
        string? enteredBy = null,
        bool isExternallyManaged = false,
        string? startDate = null)
    {
        return new TherapySettings
        {
            Id = id ?? Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = profileName,
            LegacyId = legacyId,
            Timestamp = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            Timezone = timezone,
            Units = units ?? "mg/dL",
            Dia = dia,
            CarbsHr = carbsHr,
            Delay = delay,
            EnteredBy = enteredBy,
            IsExternallyManaged = isExternallyManaged,
            StartDate = startDate,
        };
    }

    private static BasalSchedule CreateBasalSchedule(
        Guid? correlationId, string profileName = "Default", double value = 1.0)
    {
        return new BasalSchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = value, TimeAsSeconds = 0 }]
        };
    }

    private static CarbRatioSchedule CreateCarbRatioSchedule(Guid? correlationId, string profileName = "Default")
    {
        return new CarbRatioSchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = 10.0, TimeAsSeconds = 0 }]
        };
    }

    private static SensitivitySchedule CreateSensitivitySchedule(Guid? correlationId, string profileName = "Default")
    {
        return new SensitivitySchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = profileName,
            Entries = [new ScheduleEntry { Time = "00:00", Value = 50.0, TimeAsSeconds = 0 }]
        };
    }

    private static TargetRangeSchedule CreateTargetRangeSchedule(Guid? correlationId, string profileName = "Default")
    {
        return new TargetRangeSchedule
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            ProfileName = profileName,
            Entries = [new TargetRangeEntry { Time = "00:00", Low = 80, High = 120, TimeAsSeconds = 0 }]
        };
    }

    private void SetupGetLatest(TherapySettings settings)
    {
        _therapyRepo.Setup(r => r.GetDocumentsAsync(1, 0, true, default))
            .ReturnsAsync([[settings]]);
    }

    private void SetupDocumentRows(TherapySettings settings)
    {
        var documentId = TherapySettings.DocumentIdOf(settings);
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(documentId, default))
            .ReturnsAsync([settings]);
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(documentId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>> { [documentId] = [settings] });
    }

    private void SetupCorrelationLookups(
        Guid correlationId,
        BasalSchedule[]? basals = null,
        CarbRatioSchedule[]? carbRatios = null,
        SensitivitySchedule[]? sensitivities = null,
        TargetRangeSchedule[]? targetRanges = null)
    {
        Correlate(_basals, basals);
        Correlate(_carbRatios, carbRatios);
        Correlate(_sensitivities, sensitivities);
        Correlate(_targetRanges, targetRanges);

        void Correlate<T>(List<T> stored, T[]? schedules) where T : IV4Record
        {
            foreach (var schedule in schedules ?? [])
            {
                schedule.CorrelationId = correlationId;
                stored.Add(schedule);
            }
        }
    }

    #endregion

    private List<TherapySettings> SetupRowsWrittenOnTheirOwn(int rows, int names, int entries)
    {
        var documents = Enumerable.Range(0, rows).Select(i =>
        {
            var settings = CreateTherapySettings(correlationId: Guid.NewGuid(), profileName: $"Profile {i % names}");
            settings.LegacyId = null;
            settings.Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i);
            settings.ModifiedAt = settings.Timestamp;
            List<ScheduleEntry> Entries() =>
                [.. Enumerable.Range(0, entries).Select(e => new ScheduleEntry { TimeAsSeconds = e * 300, Value = i })];
            var carbRatio = CreateCarbRatioSchedule(settings.CorrelationId, settings.ProfileName);
            carbRatio.Entries = Entries();
            _carbRatios.Add(carbRatio);
            var sensitivity = CreateSensitivitySchedule(settings.CorrelationId, settings.ProfileName);
            sensitivity.Entries = Entries();
            _sensitivities.Add(sensitivity);
            var target = CreateTargetRangeSchedule(settings.CorrelationId, settings.ProfileName);
            target.Entries = [.. Enumerable.Range(0, entries).Select(e => new TargetRangeEntry { TimeAsSeconds = e * 300, Low = 80, High = 120 })];
            _targetRanges.Add(target);
            var basal = CreateBasalSchedule(settings.CorrelationId, settings.ProfileName);
            basal.Entries = Entries();
            _basals.Add(basal);
            return (IReadOnlyList<TherapySettings>)[settings];
        }).ToList();
        _therapyRepo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [.. documents.Select(d => new ProfileStoreRow(TherapySettings.DocumentIdOf(d[0]), false, d[0].ProfileName, d[0].Timestamp, false))]);
        _therapyRepo.Setup(r => r.GetDocumentsAsync(1_000, 0, true, default)).ReturnsAsync([.. documents.AsEnumerable().Reverse()]);
        return [.. documents.Select(d => d[0])];
    }

    [Fact]
    public async Task DocumentsThatJoinAStore_ShareItsOneCopy()
    {
        SetupRowsWrittenOnTheirOwn(rows: 20, names: 20, entries: 24);

        var profiles = (await _sut.GetProfilesAsync(1_000)).ToList();

        profiles[0].Store.Should().HaveCount(20);
        profiles[^1].Store.Should().HaveCount(1);
        profiles[0].Store["Profile 3"].Should().BeSameAs(profiles[1].Store["Profile 3"]);
        profiles[0].Store["Profile 3"].Basal.Should().HaveCount(24).And.OnlyContain(e => e.Value == 3);
    }

    [Theory]
    [InlineData(10, 48)]
    [InlineData(ProfileStoreLimits.MaxStores, 288)]
    public async Task AThousandDocuments_AreReadWhateverTheyJoin(int names, int entries)
    {
        SetupRowsWrittenOnTheirOwn(rows: 1_000, names, entries);

        var read = (await _sut.GetStoredProfilesAsync(1_000)).ToList();

        read.Should().HaveCount(1_000);
        read[0].Store.Should().HaveCount(names);
    }

    [Fact]
    public async Task AThousandEdits_OfTenProfilesWithAnEntryEachHalfHour_FitInOneAnswer()
    {
        SetupRowsWrittenOnTheirOwn(rows: 1_000, names: 10, entries: 48);

        var read = (await _sut.GetProfilesAsync(1_000)).ToList();

        ProfileStoreLimits.RepeatedEntries(read)[^1].Should().BeGreaterThan(1_900_000);
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRepeated(read)).Should().NotThrow();
    }

    [Fact]
    public async Task TheHistory_SendsAShorterPageInsteadOfOneThatRepeatsTooMuch_AndTheNextReadGoesOn()
    {
        var rows = SetupRowsWrittenOnTheirOwn(rows: 100, names: 100, entries: 288);
        SetupHistory(rows);

        var ids = new List<string?>();
        var pages = 0;
        for (var cursor = 0L; await _sut.GetProfilesModifiedSinceAsync(cursor, 100) is { Records.Count: > 0 } page; cursor = page.CursorMills!.Value)
        {
            ProfileStoreLimits.RepeatedEntries(page.Records)[^1].Should().BeLessThanOrEqualTo(ProfileStoreLimits.MaxRepeatedEntries);
            ids.AddRange(page.Records.Select(p => p.Id));
            pages++;
        }

        pages.Should().BeGreaterThan(1);
        // The newest document stamps the one before it too, so those two come in either order.
        ids.Should().BeEquivalentTo(rows.Select(r => (string?)TherapySettings.DocumentIdOf(r)));
    }

    [Fact]
    public async Task TheHistory_LeavesDocumentsOfOneStampToTheNextPage_WhenTheyDoNotAllFit()
    {
        var rows = SetupRowsWrittenOnTheirOwn(rows: 125, names: 100, entries: 288);
        foreach (var row in rows[115..])
            row.ModifiedAt = rows[^1].Timestamp;
        SetupHistory(rows);

        var first = await _sut.GetProfilesModifiedSinceAsync(rows[99].ModifiedAt.ToMills(), 100);
        var second = await _sut.GetProfilesModifiedSinceAsync(first.CursorMills!.Value, 100);

        first.Records.Select(p => p.Id).Should().Equal(rows[100..115].Select(r => (string?)TherapySettings.DocumentIdOf(r)));
        second.Records.Select(p => p.Id).Should().BeEquivalentTo(rows[115..].Select(r => (string?)TherapySettings.DocumentIdOf(r)));
    }

    private void SetupHistory(IReadOnlyList<TherapySettings> rows)
    {
        _therapyRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long since, int limit, CancellationToken _) =>
                [.. rows.Where(r => r.ModifiedAt.ToMills() > since).Take(limit).Select(r => new HistoryRecord<TherapySettings>(r, Deleted: false))]);
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => rows
                .Where(r => ids.Contains(TherapySettings.DocumentIdOf(r)))
                .ToDictionary(TherapySettings.DocumentIdOf, r => (IReadOnlyList<TherapySettings>)[r]));
        _basalRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _carbRatioRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sensitivityRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _targetRangeRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }
}
