using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.V4;

public class ProfileDecomposerTests
{
    /// <summary>
    /// Profiles persist ONLY as the five decomposed granular records, so on the HTTP path
    /// (v1/v3 profile create/update) their audit rows are the entire mutation trail for a
    /// user's profile edit. Decomposition must NOT push a SystemAuditScope — connector
    /// re-syncs are suppressed by the sync scope's system audit context instead, and
    /// byte-identical re-upserts diff to empty and are skipped.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_PreservesCallerAuditAttribution()
    {
        var auditContext = new AuditContext { AuthType = "ApiKey", SubjectName = "someone" };
        var attributionDuringUpsert = new List<(bool IsSystem, string? AuthType)>();
        var repos = new Repositories(onUpsert: () =>
            attributionDuringUpsert.Add((auditContext.IsSystem, auditContext.AuthType)));

        var result = await repos.Decomposer.DecomposeBatchAsync([BuildProfile()], WriteOrigin.Live);

        result.CreatedRecords.Should().HaveCount(5);
        attributionDuringUpsert.Should().HaveCount(5).And.AllSatisfy(a =>
        {
            a.IsSystem.Should().BeFalse("a user's profile edit must stay user-attributed in the audit log");
            a.AuthType.Should().Be("ApiKey");
        });
    }

    [Fact]
    public async Task UnchangedResend_ReresolvesNoTempBasalsAndRestampsNoLoopSnapshots()
    {
        var repos = new Repositories(outcome: UpsertOutcome.Unchanged);

        var result = await repos.Decomposer.DecomposeBatchAsync([BuildProfile()], WriteOrigin.Live);

        result.UnchangedRecords.Should().HaveCount(5);
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
        repos.TempBasalRates.Verify(r => r.AfterSchedulesWrittenAsync(
            It.Is<IReadOnlyCollection<(string, DateTime)>>(v => v.Count == 0), It.IsAny<CancellationToken>()));
        repos.ClosedLoop.Verify(r => r.AfterLoopSettingsWrittenAsync(
            It.Is<IReadOnlyCollection<DateTime>>(s => s.Count == 0), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ChangedResend_ReresolvesTempBasalsAndRestampsLoopSnapshots()
    {
        var repos = new Repositories(outcome: UpsertOutcome.Updated);
        var profile = BuildProfile();

        var result = await repos.Decomposer.DecomposeBatchAsync([profile], WriteOrigin.Live);

        result.UpdatedRecords.Should().HaveCount(5);
        var start = ProfileDecomposer.VersionStart(profile);
        repos.TempBasalRates.Verify(r => r.AfterSchedulesWrittenAsync(
            It.Is<IReadOnlyCollection<(string ProfileName, DateTime Start)>>(v =>
                v.Count == 2 && v.All(x => x.ProfileName == "Default" && x.Start == start)),
            It.IsAny<CancellationToken>()));
        repos.ClosedLoop.Verify(r => r.AfterLoopSettingsWrittenAsync(
            It.Is<IReadOnlyCollection<DateTime>>(s => s.SequenceEqual(new[] { start })), It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void MapToTherapySettings_CarriesTheDocumentsApnsEnvironmentToEveryStore(bool? isApnsProduction)
    {
        var profile = BuildProfile(stores: ["Default", "Weekday"]);
        profile.IsAPNSProduction = isApnsProduction;

        var rows = profile.Store
            .Select(s => ProfileDecomposer.MapToTherapySettings(profile, s.Value, s.Key, "profile1:" + s.Key, false, null))
            .ToList();

        rows.Should().HaveCount(2).And.AllSatisfy(r => r.IsAPNSProduction.Should().Be(isApnsProduction));
    }

    [Fact]
    public void EveryMapper_StampsTheConnectorThatPublishedTheProfile_AndLeavesDeviceAsEnteredBy()
    {
        var profile = BuildProfile(stores: ["Default"]);
        profile.EnteredBy = "Glooko";
        profile.PublishedBy("glooko-connector");
        var data = profile.Store["Default"];

        var rows = new Nocturne.Core.Models.V4.V4RecordBase[]
        {
            ProfileDecomposer.MapToTherapySettings(profile, data, "Default", "doc:Default", false, null),
            ProfileDecomposer.MapToBasalSchedule(profile, data, "Default", "doc:Default", null),
            ProfileDecomposer.MapToCarbRatioSchedule(profile, data, "Default", "doc:Default", null),
            ProfileDecomposer.MapToSensitivitySchedule(profile, data, "Default", "doc:Default", null),
            ProfileDecomposer.MapToTargetRangeSchedule(profile, data, "Default", "doc:Default", null),
        };

        rows.Should().HaveCount(5).And.AllSatisfy(r =>
        {
            r.DataSource.Should().Be("glooko-connector");
            r.Device.Should().Be("Glooko");
            r.LegacyId.Should().Be("doc:Default");
        });
    }

    [Fact]
    public void AProfileWithNoSource_StoresNoSource()
    {
        var profile = BuildProfile(stores: ["Default"]);
        profile.EnteredBy = "Loop";

        ProfileDecomposer.MapToBasalSchedule(profile, profile.Store["Default"], "Default", "doc:Default", null)
            .DataSource.Should().BeNull();
    }

    [Fact]
    public void ADataSourceInAJsonBody_IsNotReadIntoTheProfile()
    {
        var profile = System.Text.Json.JsonSerializer.Deserialize<Profile>(
            """{"defaultProfile":"Default","data_source":"glooko-connector","store":{}}""")!;

        profile.DataSource.Should().BeNull();
        profile.ExtensionData.Should().BeNull("the key is reserved, not captured as an extra field");
        ProfileUploaderFields.IsReserved("data_source").Should().BeTrue();
    }

    [Theory]
    [InlineData(15, 15)]
    [InlineData(null, 0)]
    public void MapToTherapySettings_StoresTheDelayTheUploadSaid_AndZeroForOneItCouldNotRead(int? uploaded, int stored)
    {
        var profile = BuildProfile(stores: ["Default"]);
        var data = profile.Store["Default"];
        data.Delay = uploaded;

        ProfileDecomposer.MapToTherapySettings(profile, data, "Default", "profile1:Default", false, null)
            .Delay.Should().Be(stored);
    }

    [Fact]
    public void MapToTherapySettings_KeepsTheUploadersAppDateAndUtcOffsetOnEveryStore()
    {
        var profile = BuildProfile(stores: ["Default", "Weekday"]);
        profile.App = "AAPS";
        profile.Date = 1_700_000_000_000;
        profile.UtcOffset = -330;

        var rows = profile.Store
            .Select(s => ProfileDecomposer.MapToTherapySettings(profile, s.Value, s.Key, "profile1:" + s.Key, false, null))
            .ToList();

        rows.Should().HaveCount(2).And.AllSatisfy(r =>
        {
            r.App.Should().Be("AAPS");
            r.UtcOffset.Should().Be(-330);
        });
        var served = new Profile();
        ProfileUploaderFields.Restore(served, rows[0].AdditionalProperties);
        served.Date.Should().Be(1_700_000_000_000);
    }

    [Fact]
    public async Task DecomposeBatchAsync_AStoreUploadedWithoutDia_StoresNoDia()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync(
            [Upload("doc", "\"startDate\": \"2025-10-01T06:00:00.000Z\"", withDia: false)], WriteOrigin.Live);

        repos.Written.OfType<TherapySettings>().Single().Dia.Should().Be(0, "0 is how therapy settings say no DIA is set");
    }

    [Fact]
    public async Task DecomposeBatchAsync_AStoreUploadedWithoutCarbsHr_StoresNoAbsorptionRate()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([Upload("doc", "\"startDate\": \"2025-10-01T06:00:00.000Z\"")], WriteOrigin.Live);

        repos.Written.OfType<TherapySettings>().Single().CarbsHr.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_AStoreUploadedWithADia_StoresIt()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([Upload("doc", "\"startDate\": \"2025-10-01T06:00:00.000Z\"")], WriteOrigin.Live);

        repos.Written.OfType<TherapySettings>().Single().Dia.Should().Be(4);
    }

    /// <summary>
    /// Every version of a document starts at its <c>startDate</c>, else its <c>mills</c>, else its
    /// <c>created_at</c>, else the epoch, in the shapes clients upload: Nightscout's profile editor
    /// and AAPS send no <c>mills</c>, Loop sends it as a string of its <c>startDate</c>, Trio
    /// truncated to the second, and an editor moving a document it read echoes the old <c>mills</c>.
    /// </summary>
    [Theory]
    [InlineData("""
        "startDate": "2025-10-01T06:00:00.000Z", "created_at": "2025-10-09T08:53:20.000Z"
        """, "2025-10-01T06:00:00.000Z")]
    [InlineData("""
        "date": 1760000000000, "created_at": "2025-10-09T08:53:20.000Z", "startDate": "2025-10-09T08:53:20.000Z"
        """, "2025-10-09T08:53:20.000Z")]
    [InlineData("""
        "mills": "1760000000000", "startDate": "2025-10-09T08:53:20.000Z"
        """, "2025-10-09T08:53:20.000Z")]
    [InlineData("""
        "mills": 1760000000000, "startDate": "2025-10-09T08:53:20.123Z"
        """, "2025-10-09T08:53:20.123Z")]
    [InlineData("""
        "mills": 1759276800000, "startDate": "2025-10-05T00:00:00.000Z", "created_at": "2025-10-01T00:00:00.000Z"
        """, "2025-10-05T00:00:00.000Z")]
    [InlineData("""
        "startDate": "2025-10-01T06:00:00", "created_at": "2025-10-09T08:53:20.000Z"
        """, "2025-10-01T06:00:00.000Z")]
    [InlineData("""
        "startDate": "", "mills": 1760000000000, "created_at": "2025-10-02T00:00:00.000Z"
        """, "2025-10-09T08:53:20.000Z")]
    [InlineData("""
        "created_at": "2025-10-02T00:00:00.000Z"
        """, "2025-10-02T00:00:00.000Z")]
    [InlineData("""
        "enteredBy": "editor"
        """, "1970-01-01T00:00:00.000Z")]
    public async Task DecomposeBatchAsync_StartsEveryVersionAtTheDocumentsTime(string header, string expected)
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([Upload("doc", header)], WriteOrigin.Live);

        var start = DateTimeOffset.Parse(expected).UtcDateTime;
        repos.Written.Should().HaveCount(5).And.AllSatisfy(r => r.Timestamp.Should().Be(start));
    }

    /// <summary>
    /// Nightscout's newest document is the newest by <c>startDate</c>, so a batch of documents without
    /// <c>mills</c> claims the default with the one that starts last, whatever their ids.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_WithoutMills_ClaimsTheDefaultWithTheDocumentThatStartsLast()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync(
        [
            Upload("a-later", """ "startDate": "2025-10-05T00:00:00.000Z" """),
            Upload("b-earlier", """ "startDate": "2025-10-01T00:00:00.000Z" """),
        ], WriteOrigin.Live);

        WrittenDefaults(repos).Should().ContainSingle().Which.LegacyId.Should().Be("a-later:Default");
    }

    /// <summary>
    /// A document without <c>mills</c> that starts after every stored one is the newest, and claims.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_WithoutMills_ClaimsTheDefault_WhenItStartsAfterEveryStoredDocument()
    {
        var repos = new Repositories(storedSettings:
        [
            new TherapySettings
            {
                LegacyId = "stored:Default", ProfileName = "Default", IsDefault = true,
                Timestamp = new DateTime(2025, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            },
        ]);

        await repos.Decomposer.DecomposeBatchAsync([
            Upload("new", """ "startDate": "2025-10-05T00:00:00.000Z" """)], WriteOrigin.Live);

        WrittenDefaults(repos).Should().ContainSingle().Which.LegacyId.Should().Be("new:Default");
    }

    /// <summary>A one-store document as a client posts it, with <paramref name="header"/>'s time fields.</summary>
    private static Profile Upload(string id, string header, bool withDia = true) =>
        System.Text.Json.JsonSerializer.Deserialize<Profile>($$"""
            {
              "_id": "{{id}}", "defaultProfile": "Default", "units": "mg/dl", {{header}},
              "store": { "Default": {
                {{(withDia ? "\"dia\": 4," : "")}} "timezone": "UTC",
                "basal": [{ "time": "00:00", "value": 1.0 }],
                "carbratio": [{ "time": "00:00", "value": 10 }],
                "sens": [{ "time": "00:00", "value": 50 }],
                "target_low": [{ "time": "00:00", "value": 80 }],
                "target_high": [{ "time": "00:00", "value": 120 }]
              } }
            }
            """)!;

    /// <summary>
    /// Only the therapy settings row may keep its stored correlation id; the four schedules are
    /// stamped from what it reads back, so preserving on them would let a fork survive.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_PreservesTheStoredCorrelationIdOnTheAnchorOnly()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([BuildProfile()], WriteOrigin.Live);

        repos.PreserveFlags.Should().HaveCount(5);
        repos.PreserveFlags[typeof(TherapySettings)].Should().BeTrue();
        repos.PreserveFlags.Where(p => p.Key != typeof(TherapySettings))
            .Should().AllSatisfy(p => p.Value.Should().BeFalse());
    }

    /// <summary>
    /// The five siblings are written in five separate saves, so one lost to a cancelled sync is
    /// recreated on the next one. It must rejoin the group rather than fork it: ProfileProjectionService
    /// loads the schedules by the therapy settings row's correlation id, and on a miss serves an empty
    /// schedule rather than failing.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_StampsTheSchedulesWithTheAnchorsStoredCorrelationId()
    {
        var anchor = Guid.CreateVersion7();
        var repos = new Repositories(anchorCorrelationId: anchor);

        await repos.Decomposer.DecomposeBatchAsync([BuildProfile()], WriteOrigin.Live);

        repos.Written.Where(r => r is not TherapySettings).Should().HaveCount(4).And.AllSatisfy(
            r => r.CorrelationId.Should().Be(anchor, "a sibling must land on the therapy settings row's id"));
    }

    /// <summary>
    /// A stored id of null must not leave the anchor on a fresh id while the siblings keep theirs.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_StampsTheWholeGroupWithTheMintedId_WhenTheAnchorStoresNone()
    {
        var repos = new Repositories(anchorCorrelationId: null);

        var result = await repos.Decomposer.DecomposeBatchAsync([BuildProfile()], WriteOrigin.Live);

        var ids = repos.Written.Select(r => r.CorrelationId).ToList();
        ids.Should().HaveCount(5);
        ids.Distinct().Should().ContainSingle().Which.Should().Be(result.CorrelationId!.Value,
            "the group must not fork when the anchor stored no id");
    }

    /// <summary>
    /// A refused anchor leaves the schedules nothing to converge on; writing them under the minted id
    /// would fork the group off the settings row they belong to.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_WritesNoSchedules_ForAStoreWhoseAnchorWasRefused()
    {
        var repos = new Repositories(refusedLegacyIds: ["profile1:Weekend"]);

        var result = await repos.Decomposer.DecomposeBatchAsync([BuildProfile(stores: ["Default", "Weekend"])], WriteOrigin.Live);

        repos.Written.Select(r => r.LegacyId).Should().OnlyContain(id => id == "profile1:Default");
        repos.Written.Should().HaveCount(5);
        result.CreatedRecords.Should().HaveCount(5);
        result.SkippedDeleted.Should().Be(1, "the refused store is reported, not dropped silently");
    }

    /// <summary>
    /// The point of the batch: a connector's whole profile set costs one round per table, not ten
    /// per named profile, and every store of every profile is in it.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_CallsEachRepositoryOnce_WithEveryStoreEntry()
    {
        var repos = new Repositories();
        var profiles = new[]
        {
            BuildProfile(id: "profile1", stores: ["Default", "Weekend"]),
            BuildProfile(id: "profile2", stores: ["Default"]),
        };

        var result = await repos.Decomposer.DecomposeBatchAsync(profiles, WriteOrigin.Live);

        repos.Calls.Should().HaveCount(5);
        repos.Calls.Should().AllSatisfy(c => c.Should().Be(3));
        repos.Written.Select(r => r.LegacyId).Distinct()
            .Should().BeEquivalentTo(["profile1:Default", "profile1:Weekend", "profile2:Default"]);
        result.CreatedRecords.Should().HaveCount(15);
    }

    [Fact]
    public async Task DecomposeBatchAsync_SkipsAProfileSwitchSnapshotStore_AndKeepsAStoreThatOnlyContainsTheMarker()
    {
        var repos = new Repositories();
        var profile = BuildProfile(id: "remote1", stores: ["Default", "Weekend@@@@@1672567200000", "Night@@@@@Mode"]);

        await repos.Decomposer.DecomposeBatchAsync([profile], WriteOrigin.Live);

        repos.Written.Select(r => r.LegacyId).Distinct()
            .Should().BeEquivalentTo(["remote1:Default", "remote1:Night@@@@@Mode"]);
    }

    [Theory]
    [InlineData("Weekend@@@@@1672567200000", true)]
    [InlineData("Rhys (110%,1h)@@@@@1777636800000", true)]
    [InlineData("Night@@@@@Mode", false)]
    [InlineData("Night@@@@@12a", false)]
    [InlineData("Night@@@@1672567200000", false)]
    [InlineData("Default", false)]
    public void IsProfileSwitchStoreName_MatchesOnlyTheSyntheticShape(string storeName, bool expected) =>
        ProfileDecomposer.IsProfileSwitchStoreName(storeName).Should().Be(expected);

    /// <summary>
    /// Two profiles created together must not share a correlation id, while the stores of one profile
    /// do — the ids the single-profile path always minted.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_MintsOneCorrelationIdPerProfile()
    {
        var repos = new Repositories(anchorCorrelationId: null);
        var profiles = new[]
        {
            BuildProfile(id: "profile1", stores: ["Default", "Weekend"]),
            BuildProfile(id: "profile2", stores: ["Default"]),
        };

        var result = await repos.Decomposer.DecomposeBatchAsync(profiles, WriteOrigin.Live);

        var byProfile = repos.Written
            .GroupBy(r => r.LegacyId!.Split(':')[0])
            .ToDictionary(g => g.Key, g => g.Select(r => r.CorrelationId).Distinct().ToList());
        byProfile["profile1"].Should().ContainSingle().Which.Should().Be(result.CorrelationId!.Value);
        byProfile["profile2"].Should().ContainSingle().Which.Should().NotBe(result.CorrelationId!.Value);
    }

    private static IEnumerable<TherapySettings> WrittenDefaults(Repositories repos) =>
        repos.Written.OfType<TherapySettings>().Where(t => t.IsDefault);

    /// <summary>
    /// Two documents whose default stores differ only by case must not both be the default: only the
    /// newest document's claim stands, and it clears every other stored flag.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_FlagsOnlyTheNewestDocumentsDefault_AndClearsTheRest()
    {
        var repos = new Repositories();
        var profiles = new[]
        {
            BuildProfile(id: "relayed", stores: ["Default"], mills: 1700000000000, defaultProfile: "Default"),
            BuildProfile(id: "current", stores: ["default", "Weekend"], mills: 1700000600000, defaultProfile: "default"),
        };

        await repos.Decomposer.DecomposeBatchAsync(profiles, WriteOrigin.Live);

        var flagged = WrittenDefaults(repos).Should().ContainSingle().Subject;
        flagged.LegacyId.Should().Be("current:default");
        repos.SetDefaultCalls.Should().Equal([flagged.Id]);
    }

    /// <summary>
    /// Nightscout looks the default up as <c>store[defaultProfile]</c>, an exact key: a newest document
    /// naming no store it holds leaves no default, rather than a case-insensitive near miss.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_MatchesTheDefaultStoreExactly()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([
            BuildProfile(stores: ["default"], defaultProfile: "Default")], WriteOrigin.Live);

        WrittenDefaults(repos).Should().BeEmpty();
        repos.SetDefaultCalls.Should().Equal([(Guid?)null]);
    }

    /// <summary>
    /// A document sent twice in one batch is written as its last version, so that version's
    /// <c>defaultProfile</c> is the one it claims.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ADocumentSentTwice_ClaimsTheLastVersionsDefault()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([
            BuildProfile(stores: ["Default", "Night"], defaultProfile: "Default"),
            BuildProfile(stores: ["Default", "Night"], defaultProfile: "Night")], WriteOrigin.Live);

        repos.Written.OfType<TherapySettings>()
            .GroupBy(t => t.LegacyId)
            .Select(versions => versions.Last())
            .Where(t => t.IsDefault)
            .Select(t => t.LegacyId)
            .Should().Equal(["profile1:Night"], "the bulk upsert keeps each legacy id's last record");
    }

    /// <summary>
    /// Re-syncing a document older than what is stored must neither take the default nor drop the
    /// flag a stored row of its own already carries.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ForAnOlderDocument_KeepsTheStoredFlags()
    {
        var repos = new Repositories(storedSettings:
        [
            new TherapySettings
            {
                LegacyId = "older:Weekend", ProfileName = "Weekend", IsDefault = true,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime,
            },
            new TherapySettings
            {
                LegacyId = "newer:Night", ProfileName = "Night",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000600000).UtcDateTime,
            },
        ]);

        await repos.Decomposer.DecomposeBatchAsync([
            BuildProfile(id: "older", stores: ["Default", "Weekend"], mills: 1700000000000)], WriteOrigin.Live);

        WrittenDefaults(repos).Select(t => t.LegacyId).Should().Equal(["older:Weekend"]);
        repos.SetDefaultCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeBatchAsync_ForAnOlderDocumentWhoseDefaultNamesNoStore_KeepsTheStoredFlagWithoutKnowingWhenItWasChosen()
    {
        var repos = new Repositories(storedSettings:
        [
            new TherapySettings
            {
                LegacyId = "older:Weekend", ProfileName = "Weekend", IsDefault = true,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime,
            },
            new TherapySettings
            {
                LegacyId = "newer:Night", ProfileName = "Night",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000600000).UtcDateTime,
            },
        ]);

        await repos.Decomposer.DecomposeBatchAsync([
            BuildProfile(id: "older", stores: ["Default", "Weekend"], mills: 1700000000000, defaultProfile: "Missing")], WriteOrigin.Live);

        WrittenDefaults(repos).Select(t => t.LegacyId).Should().Equal(["older:Weekend"]);
        repos.SetDefaultCalls.Should().BeEmpty();
    }

    private static TherapySettings StoredDefault(string legacyId, long mills) => new()
    {
        LegacyId = legacyId, ProfileName = legacyId.Split(':')[1], IsDefault = true,
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
    };

    [Fact]
    public async Task DecomposeBatchAsync_ADocumentEveryStoreOfWhichWasRefused_IsReportedAndLeavesTheStoredDefault()
    {
        var repos = new Repositories(
            storedSettings: [StoredDefault("older:Default", 1700000000000)],
            refusedLegacyIds: ["deleted:Default"]);
        var deleted = BuildProfile(id: "deleted", mills: 1700000600000);

        var result = await repos.Decomposer.DecomposeBatchAsync([deleted], WriteOrigin.Live);

        result.Refused.Should().ContainSingle().Which.Should().BeSameAs(deleted);
        result.SkippedDeleted.Should().Be(1);
        repos.SetDefaultCalls.Should().BeEmpty("a document nothing of which was written cannot take the default over");
    }

    [Fact]
    public async Task DecomposeBatchAsync_ADocumentWithNoLiveRowThatItsUserDeleted_IsRefusedWholeWhateverStoresItSends()
    {
        var repos = new Repositories(
            storedSettings: [StoredDefault("older:Default", 1700000000000)],
            userDeletedDocuments: ["deleted"]);
        var deleted = BuildProfile(id: "deleted", mills: 1700000600000, stores: ["Default", "Extra"]);
        var kept = BuildProfile(id: "kept", mills: 1700000300000);

        var result = await repos.Decomposer.DecomposeBatchAsync([deleted, kept], WriteOrigin.Live);

        result.Refused.Should().ContainSingle().Which.Should().BeSameAs(deleted);
        result.SkippedDeleted.Should().Be(2);
        repos.Written.OfType<TherapySettings>().Select(r => r.LegacyId).Should().Equal(["kept:Default"]);
        repos.UserDeletedAsked.Should().ContainSingle().Which.Should().BeEquivalentTo(["deleted", "kept"]);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ADocumentWithALiveRow_IsNotAskedAboutAndIsWritten()
    {
        var repos = new Repositories(storedDocuments: ["profile1"], userDeletedDocuments: ["profile1"]);
        var profile = BuildProfile(id: "profile1");

        var result = await repos.Decomposer.DecomposeBatchAsync([profile], WriteOrigin.Live);

        result.Refused.Should().BeEmpty();
        repos.UserDeletedAsked.Should().BeEmpty("a document with a live row is never refused whole");
        repos.Written.OfType<TherapySettings>().Should().ContainSingle();
    }

    [Fact]
    public async Task DecomposeBatchAsync_ARefusedNewestDocument_LeavesTheDefaultToTheNewestOneWritten()
    {
        var repos = new Repositories(refusedLegacyIds: ["deleted:Default"]);
        var kept = BuildProfile(id: "kept", mills: 1700000000000);
        var deleted = BuildProfile(id: "deleted", mills: 1700000600000);

        var result = await repos.Decomposer.DecomposeBatchAsync([kept, deleted], WriteOrigin.Live);

        result.Refused.Should().ContainSingle().Which.Should().BeSameAs(deleted);
        var flagged = WrittenDefaults(repos).Should().ContainSingle().Subject;
        flagged.LegacyId.Should().Be("kept:Default");
        repos.SetDefaultCalls.Should().Equal([flagged.Id]);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ADocumentWithSomeStoresRefused_IsWrittenAndClaimsThroughTheStoresWritten()
    {
        var repos = new Repositories(refusedLegacyIds: ["mixed:Weekend"]);
        var mixed = BuildProfile(id: "mixed", stores: ["Default", "Weekend"]);

        var result = await repos.Decomposer.DecomposeBatchAsync([mixed], WriteOrigin.Live);

        result.Refused.Should().BeEmpty();
        var flagged = WrittenDefaults(repos).Should().ContainSingle().Subject;
        flagged.LegacyId.Should().Be("mixed:Default");
        repos.SetDefaultCalls.Should().Equal([flagged.Id]);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ADocumentWhoseDefaultStoreWasRefused_LeavesTheStoredDefaultAsItWas()
    {
        var repos = new Repositories(refusedLegacyIds: ["mixed:Default"]);
        var mixed = BuildProfile(id: "mixed", stores: ["Default", "Weekend"]);

        var result = await repos.Decomposer.DecomposeBatchAsync([mixed], WriteOrigin.Live);

        result.Refused.Should().BeEmpty();
        repos.Written.OfType<TherapySettings>().Select(t => t.LegacyId).Should().Equal(["mixed:Weekend"]);
        repos.SetDefaultCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task DecomposeBatchAsync_ADefaultThatIsAProfileSwitchSnapshotStore_LeavesTheStoredDefaultAsItWas()
    {
        var repos = new Repositories(storedSettings:
        [
            new TherapySettings
            {
                LegacyId = "stored:Default", ProfileName = "Default", IsDefault = true,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1699999000000).UtcDateTime,
            },
        ]);
        var sent = BuildProfile(id: "sent", stores: ["Default", "Night@@@@@1700000000000"], defaultProfile: "Night@@@@@1700000000000");

        await repos.Decomposer.DecomposeBatchAsync([sent], WriteOrigin.Live);

        repos.SetDefaultCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sent", true)]
    [InlineData("sent2", false)]
    public async Task DecomposeBatchAsync_ADocumentOlderThanTheNewestStoredRow_ClaimsTheDefaultOnlyWhenThatRowIsOfItsOwnDocument(
        string storedDocument, bool claims)
    {
        var repos = new Repositories(storedSettings:
        [
            new TherapySettings
            {
                LegacyId = storedDocument + ":Default", ProfileName = "Default", IsDefault = true,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000900000).UtcDateTime,
            },
        ]);
        var sent = BuildProfile(id: "sent", stores: ["Default"], mills: 1700000000000);

        await repos.Decomposer.DecomposeBatchAsync([sent], WriteOrigin.Live);

        repos.SetDefaultCalls.Should().HaveCount(claims ? 1 : 0);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ANewerDocumentWhoseDefaultStoreWasRefused_LetsTheOlderOneClaim_AsOneAtATimeDoes()
    {
        var repos = new Repositories(refusedLegacyIds: ["newer:Default"]);
        var older = BuildProfile(id: "older", stores: ["Default"], mills: 1700000000000);
        var newer = BuildProfile(id: "newer", stores: ["Default", "Weekend"], mills: 1700000600000);

        await repos.Decomposer.DecomposeBatchAsync([older, newer], WriteOrigin.Live);

        var flagged = WrittenDefaults(repos).Should().ContainSingle().Subject;
        flagged.LegacyId.Should().Be("older:Default");
        repos.SetDefaultCalls.Should().Equal([flagged.Id]);
    }

    /// <summary>
    /// Migration <c>RepairRawMmolProfiles</c> converts the schedules written before the decomposer
    /// converted mmol stores; the write path must not store them raw again (#2355).
    /// </summary>
    [Theory]
    [InlineData("mmol", "mg/dL")]
    [InlineData(null, "mmol")]
    [InlineData("mmol/L", "mmol")]
    public async Task DecomposeBatchAsync_StoresAMmolStoresTargetsAndIsfInMgdl(string? storeUnits, string documentUnits)
    {
        var repos = new Repositories();
        var profile = BuildProfile();
        profile.Units = documentUnits;
        var store = profile.Store["Default"];
        store.Units = storeUnits;
        store.Sens = [new TimeValue { Time = "00:00", Value = 3.5 }];
        store.TargetLow = [new TimeValue { Time = "00:00", Value = 5.0 }];
        store.TargetHigh = [new TimeValue { Time = "00:00", Value = 5.5 }];

        await repos.Decomposer.DecomposeBatchAsync([profile], WriteOrigin.Live);

        repos.Written.OfType<SensitivitySchedule>().Single().Entries.Single().Value.Should().Be(63);
        var target = repos.Written.OfType<TargetRangeSchedule>().Single().Entries.Single();
        target.Low.Should().Be(90);
        target.High.Should().Be(99);
    }

    [Fact]
    public async Task DecomposeBatchAsync_WithNoStoreEntries_WritesNothing()
    {
        var repos = new Repositories();

        var result = await repos.Decomposer.DecomposeBatchAsync(
            [BuildProfile(stores: [])], WriteOrigin.Live);

        repos.Calls.Should().BeEmpty();
        result.CreatedRecords.Should().BeEmpty();
    }

    /// <summary>
    /// Five mocked repositories whose bulk upsert answers every record with <c>outcome</c>, under the
    /// correlation id it was handed — except the therapy settings anchor, which answers with
    /// <paramref name="anchorCorrelationId"/> as its stored id when one is given, and drops any
    /// record whose legacy id is in <paramref name="refusedLegacyIds"/>.
    /// </summary>
    private sealed class Repositories
    {
        public ProfileDecomposer Decomposer { get; }
        public List<IV4Record> Written { get; } = [];
        public Dictionary<Type, bool> PreserveFlags { get; } = [];
        public List<int> Calls { get; } = [];
        public List<Guid?> SetDefaultCalls { get; } = [];
        public List<IReadOnlyCollection<string>> UserDeletedAsked { get; } = [];
        public Mock<ITempBasalRateReresolver> TempBasalRates { get; } = new();
        public Mock<ILoopClosedLoopStamper> ClosedLoop { get; } = new();
        public Mock<IProfileMoveStamper> Moves { get; } = MoveStamperTestDeps.Inert();
        private readonly UpsertOutcome _outcome;

        public Repositories(
            Guid? anchorCorrelationId = null,
            IReadOnlyCollection<string>? refusedLegacyIds = null,
            Action? onUpsert = null,
            IReadOnlyList<TherapySettings>? storedSettings = null,
            UpsertOutcome outcome = UpsertOutcome.Created,
            IRemoteControlRegistrationRepository? registrations = null,
            IReadOnlyCollection<string>? storedDocuments = null,
            Func<string, IReadOnlyList<TherapySettings>>? rowsOf = null,
            ILogger<ProfileDecomposer>? logger = null,
            IReadOnlyCollection<string>? userDeletedDocuments = null)
        {
            _outcome = outcome;
            var refused = refusedLegacyIds ?? [];
            var stored = storedSettings ?? [];

            var therapy = Mock<ITherapySettingsRepository, TherapySettings>(anchorCorrelationId, refused, onUpsert);
            var therapyMock = Moq.Mock.Get(therapy);
            therapyMock
                .Setup(x => x.GetNewestDocumentRowAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(stored
                    .OrderByDescending(s => s.Timestamp)
                    .FirstOrDefault());
            therapyMock
                .Setup(x => x.GetDefaultsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(stored.Where(s => s.IsDefault).ToList());
            therapyMock
                .Setup(x => x.GetUserDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                {
                    UserDeletedAsked.Add(ids);
                    return ids.Where(id => userDeletedDocuments?.Contains(id) == true).ToHashSet(StringComparer.Ordinal);
                });
            therapyMock
                .Setup(x => x.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => ids
                    .Where(id => storedDocuments?.Contains(id) == true)
                    .ToDictionary(id => id, id => rowsOf?.Invoke(id) ?? [new TherapySettings { LegacyId = $"{id}:Default" }]));
            therapyMock
                .Setup(x => x.SetDefaultAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Callback((Guid? id, CancellationToken _) => SetDefaultCalls.Add(id))
                .Returns(Task.CompletedTask);

            Decomposer = new ProfileDecomposer(
                therapy,
                Mock<IBasalScheduleRepository, BasalSchedule>(null, [], onUpsert),
                Mock<ICarbRatioScheduleRepository, CarbRatioSchedule>(null, [], onUpsert),
                Mock<ISensitivityScheduleRepository, SensitivitySchedule>(null, [], onUpsert),
                Mock<ITargetRangeScheduleRepository, TargetRangeSchedule>(null, [], onUpsert),
                TempBasalRates.Object,
                ClosedLoop.Object,
                Moves.Object,
                Moq.Mock.Of<IProfileProjectionService>(),
                new AuditContext(),
                logger ?? NullLogger<ProfileDecomposer>.Instance,
                registrations ?? Moq.Mock.Of<IRemoteControlRegistrationRepository>(),
                TimeProvider.System);
        }

        private TRepo Mock<TRepo, TRecord>(
            Guid? storedCorrelationId, IReadOnlyCollection<string> refused, Action? onUpsert)
            where TRepo : class, ILegacyKeyedRepository<TRecord>
            where TRecord : class, IV4Record
        {
            var repo = new Moq.Mock<TRepo>();
            repo
                .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                {
                    var deleted = ids.Where(refused.Contains).ToHashSet(StringComparer.Ordinal);
                    // Every id asked for is held, so a refusal that reads Held instead of DeletedByUser refuses them all.
                    return new HeldLegacyIds(ids.ToHashSet(StringComparer.Ordinal), deleted);
                });
            repo
                .Setup(x => x.BulkUpsertByLegacyIdAsync(
                    It.IsAny<IReadOnlyList<TRecord>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<TRecord> records, WriteOrigin _, bool preserve, CancellationToken _) =>
                {
                    onUpsert?.Invoke();
                    Calls.Add(records.Count);
                    PreserveFlags[typeof(TRecord)] = preserve;
                    var outcomes = new Dictionary<string, LegacyUpsert<TRecord>>(StringComparer.Ordinal);
                    var skippedDeleted = 0;
                    foreach (var record in records)
                    {
                        if (refused.Contains(record.LegacyId!))
                        {
                            skippedDeleted++;
                            continue;
                        }
                        if (storedCorrelationId is { } stored)
                            record.CorrelationId = stored;
                        if (record.Id == Guid.Empty)
                            record.Id = Guid.CreateVersion7();
                        Written.Add(record);
                        outcomes[record.LegacyId!] = new LegacyUpsert<TRecord>(record, _outcome);
                    }
                    return new LegacyUpsertBatch<TRecord>(outcomes, skippedDeleted);
                });
            return repo.Object;
        }
    }

    /// <summary>A registration since replaced or deleted, and the repository that remembers what it served.</summary>
    private static (Nocturne.Core.Models.V4.RemoteControlRegistration Past, IRemoteControlRegistrationRepository Repository)
        PastRegistration()
    {
        var past = new Nocturne.Core.Models.V4.RemoteControlRegistration
        {
            DataSource = "trio", DeviceToken = "fake-token-past", BundleIdentifier = "org.example.Trio", IsAPNSProduction = false,
            RemoteCommands = ["bolus"], ModifiedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        };
        var repository = new Mock<IRemoteControlRegistrationRepository>();
        repository.Setup(r => r.GetServedEchoesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Nocturne.Core.Models.ProfileUploaderFields.EchoOf(past)]);
        return (past, repository.Object);
    }

    /// <summary><see cref="BuildProfile"/> carrying what <paramref name="registration"/> served.</summary>
    private static Profile Carrying(Nocturne.Core.Models.V4.RemoteControlRegistration registration)
    {
        var profile = BuildProfile();
        Nocturne.Core.Models.ProfileUploaderFields.Overlay(profile, registration);
        return profile;
    }

    [Fact]
    public async Task ANewDocumentLikeAPastRegistration_IsAnUpload_AndKeepsItsFields()
    {
        var (past, registrations) = PastRegistration();
        var repos = new Repositories(registrations: registrations);

        await repos.Decomposer.DecomposeBatchAsync([Carrying(past)], WriteOrigin.Live);

        repos.Written.OfType<TherapySettings>().Single().AdditionalProperties.Should().ContainKey(
            Nocturne.Core.Models.ProfileUploaderFields.DeviceTokenKey, "an upload of a new document is no read saved back");
    }

    [Fact]
    public async Task AStoredDocumentSavedBackLikeAPastRegistration_KeepsNoneOfIt_WithNoRegistrationServed()
    {
        var (past, registrations) = PastRegistration();
        var repos = new Repositories(registrations: registrations, storedDocuments: ["profile1"]);

        await repos.Decomposer.DecomposeBatchAsync([Carrying(past)], WriteOrigin.Live);

        (repos.Written.OfType<TherapySettings>().Single().AdditionalProperties
            ?.ContainsKey(Nocturne.Core.Models.ProfileUploaderFields.DeviceTokenKey))
            .Should().NotBe(true, "a stale save-back after the registration's delete would bring its token back");
    }

    private static ProfileMove ReadMove() => new(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), [Guid.CreateVersion7()]);

    private static Profile Moving(string id = "profile1")
    {
        var profile = BuildProfile(id);
        profile.StartDate = "2026-05-01T00:00:00.000Z";
        return profile;
    }

    [Fact]
    public async Task APostOfAStoredDocument_StampsWhatDependedOnItAroundTheWrite()
    {
        var repos = new Repositories(storedDocuments: ["profile1"]);
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(
                It.IsAny<TherapySettings>(), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);

        await repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        repos.Moves.Verify(m => m.AfterWriteAsync(move, It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APostOfADocumentWithSeveralRows_StampsFromTheNewestRowBeforeAndAfter()
    {
        var older = new TherapySettings { LegacyId = "profile1:Default", Timestamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var newer = new TherapySettings { LegacyId = "profile1:Night", Timestamp = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var repos = new Repositories(storedDocuments: ["profile1"], rowsOf: _ => [older, newer]);
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);

        await repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        repos.Moves.Verify(m => m.BeforeWriteAsync(newer, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        repos.Moves.Verify(m => m.AfterWriteAsync(move, newer, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AReadBackThatFailsAfterTheWriteCommitted_DoesNotFailTheWrite()
    {
        var reads = 0;
        var logger = new Mock<ILogger<ProfileDecomposer>>();
        var repos = new Repositories(storedDocuments: ["profile1"], logger: logger.Object, rowsOf: id =>
            ++reads > 1 ? throw new DbUpdateException("read-back failed") : [new TherapySettings { LegacyId = $"{id}:Default" }]);
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReadMove());

        var act = () => repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        await act.Should().NotThrowAsync();
        repos.Moves.Verify(m => m.AfterWriteAsync(It.IsAny<ProfileMove>(), It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Never);
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("read back")),
                It.IsAny<DbUpdateException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task AWriteThatThrowsAfterAnEarlierTableCommitted_StillStampsWhatDependedOnTheDocument()
    {
        var upserts = 0;
        var repos = new Repositories(storedDocuments: ["profile1"], onUpsert: () =>
        {
            if (++upserts > 1)
                throw new InvalidOperationException("a later table failed");
        });
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);

        var act = () => repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        await act.Should().ThrowAsync<InvalidOperationException>();
        repos.Moves.Verify(m => m.AfterWriteAsync(move, It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AReplaceThatThrowsAfterAnEarlierTableCommitted_StillStampsWhatDependedOnTheDocument()
    {
        var upserts = 0;
        var repos = new Repositories(storedDocuments: ["profile1"], onUpsert: () =>
        {
            if (++upserts > 1)
                throw new InvalidOperationException("a later table failed");
        });
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);

        var act = () => repos.Decomposer.ReplaceBatchAsync([Moving()], WriteOrigin.Live, RemoteControlStamp.Received);

        await act.Should().ThrowAsync<InvalidOperationException>();
        repos.Moves.Verify(m => m.AfterWriteAsync(move, It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABatchWhoseLastVersionMovesTheDocument_ReadsWhatDependedOnItsStoredTime()
    {
        var stored = new TherapySettings
        {
            LegacyId = "profile1:Default",
            Timestamp = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var repos = new Repositories(storedDocuments: ["profile1"], rowsOf: _ => [stored]);
        var earlier = Moving();
        earlier.StartDate = "2026-04-30T23:00:00.000Z";

        await repos.Decomposer.DecomposeBatchAsync([Moving(), earlier], WriteOrigin.Live);

        repos.Moves.Verify(
            m => m.BeforeWriteAsync(stored, new DateTime(2026, 4, 30, 23, 0, 0, DateTimeKind.Utc), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task APostOfANewDocument_StampsNothing()
    {
        var repos = new Repositories();

        await repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        repos.Moves.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AWriteThatMovesNothing_ReadsNoRowsBack()
    {
        var repos = new Repositories(storedDocuments: ["profile1"]);
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileMove.None);

        await repos.Decomposer.DecomposeBatchAsync([Moving()], WriteOrigin.Live);

        repos.Moves.Verify(m => m.AfterWriteAsync(It.IsAny<ProfileMove>(), It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AReplaceOfAStoredDocument_StampsWhatDependedOnItAroundTheWrite()
    {
        var repos = new Repositories(storedDocuments: ["profile1"]);
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);

        (await repos.Decomposer.ReplaceBatchAsync([Moving()], WriteOrigin.Live, RemoteControlStamp.Received)).Refused.Should().BeEmpty();

        repos.Moves.Verify(m => m.AfterWriteAsync(move, It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AReplaceThatWritesSomeStoresAndRefusesAnother_StillStampsWhatDependedOnTheDocument()
    {
        var repos = new Repositories(storedDocuments: ["profile1"], refusedLegacyIds: ["profile1:Night"]);
        var move = ReadMove();
        repos.Moves
            .Setup(m => m.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(move);
        var document = Moving();
        document.Store["Night"] = document.Store["Default"];

        (await repos.Decomposer.ReplaceBatchAsync([document], WriteOrigin.Live, RemoteControlStamp.Received)).Refused.Should().BeEmpty();

        repos.Moves.Verify(m => m.AfterWriteAsync(move, It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Profile BuildProfile(
        string id = "profile1",
        IReadOnlyList<string>? stores = null,
        long mills = 1700000000000,
        string defaultProfile = "Default") => new()
    {
        Id = id,
        Mills = mills,
        DefaultProfile = defaultProfile,
        EnteredBy = "test",
        Store = (stores ?? ["Default"]).ToDictionary(name => name, _ => new ProfileData
        {
            Dia = 3.0,
            Timezone = "UTC",
            Basal = [new TimeValue { Time = "00:00", Value = 1.0 }],
            CarbRatio = [new TimeValue { Time = "00:00", Value = 10.0 }],
            Sens = [new TimeValue { Time = "00:00", Value = 50.0 }],
            TargetLow = [new TimeValue { Time = "00:00", Value = 80.0 }],
            TargetHigh = [new TimeValue { Time = "00:00", Value = 120.0 }],
        }),
    };

    [Theory]
    [InlineData("mmol")]
    [InlineData("mmol/L")]
    [InlineData("MMOL")]
    public void MergeTargets_ConvertsMmolProfilesToMgdl(string units)
    {
        // A mmol profile stores targets like low=5.0 / high=8.0; the TargetRangeEntry contract
        // is mg/dL, so they must be converted at write time (5 * 18.0182 -> 90, 8 * 18.0182 -> 144).
        var lows = new List<TimeValue> { new() { Time = "00:00", Value = 5.0 } };
        var highs = new List<TimeValue> { new() { Time = "00:00", Value = 8.0 } };

        var result = ProfileDecomposer.MergeTargets(lows, highs, units);

        result.Should().ContainSingle();
        result[0].Low.Should().Be(90);
        result[0].High.Should().Be(144);
    }

    [Fact]
    public void MergeTargets_OfTwoTargetsAtOneTimeKeepsTheLast()
    {
        List<TimeValue> At(params double[] values) => [.. values.Select(value => new TimeValue { Time = "00:00", Value = value })];

        ProfileDecomposer.MergeTargets(At(150, 100), At(150, 120), "mg/dl")
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new { Time = "00:00", Low = 100.0, High = 120.0 });
    }

    [Theory]
    [InlineData("mg/dl")]
    [InlineData(null)]
    public void MergeTargets_LeavesMgdlProfilesUnchanged(string? units)
    {
        var lows = new List<TimeValue> { new() { Time = "00:00", Value = 80.0 } };
        var highs = new List<TimeValue> { new() { Time = "00:00", Value = 160.0 } };

        var result = ProfileDecomposer.MergeTargets(lows, highs, units);

        result.Should().ContainSingle();
        result[0].Low.Should().Be(80);
        result[0].High.Should().Be(160);
    }

    private static List<TimeValue> Starts(params (string Time, double Value)[] blocks) =>
        [.. blocks.Select(b => new TimeValue { Time = b.Time, Value = b.Value })];

    private static IEnumerable<(int?, double, double)> Blocks(List<TargetRangeEntry> targets) =>
        targets.Select(t => (t.TimeAsSeconds, t.Low, t.High));

    [Fact]
    public void TargetListsThatStartAtDifferentTimes_KeepTheLowAndTheHighInForceAtEachStart()
    {
        var targets = ProfileDecomposer.MergeTargets(
            Starts(("00:00", 80), ("06:00", 90)), Starts(("00:00", 120), ("22:00", 140)), "mg/dl");

        targets.Select(t => (t.Time, t.TimeAsSeconds, t.Low, t.High)).Should().Equal(
            ("00:00", 0, 80, 120), ("06:00", 21600, 90, 120), ("22:00", 79200, 90, 140));
    }

    [Fact]
    public void MmolTargetListsThatStartAtDifferentTimes_AreEachConvertedOnce()
    {
        var targets = ProfileDecomposer.MergeTargets(
            Starts(("00:00", 4.5), ("06:00", 5.0)), Starts(("00:00", 7.0), ("22:00", 8.0)), "mmol");

        Blocks(targets).Should().Equal((0, 81, 126), (21600, 90, 126), (79200, 90, 144));
    }

    [Fact]
    public void TargetStarts_AreMatchedAsTimesOfTheDay()
    {
        var targets = ProfileDecomposer.MergeTargets(
            Starts(("0:00", 80), ("6:00", 90)),
            [new TimeValue { Time = "00:00", Value = 120 }, new TimeValue { Time = "6", TimeAsSeconds = 21600, Value = 130 }],
            "mg/dl");

        Blocks(targets).Should().Equal((0, 80, 120), (21600, 90, 130));
    }

    [Fact]
    public void ATargetListThatStartsLater_IsReadFromItsEarliestBlockBeforeThat()
    {
        var targets = ProfileDecomposer.MergeTargets(
            Starts(("22:00", 100), ("06:00", 90)), Starts(("00:00", 120)), "mg/dl");

        Blocks(targets).Should().Equal((0, 90, 120), (21600, 90, 120), (79200, 100, 120));
    }

    [Fact]
    public void OfTwoTargetsAtOneTime_TheLastOneStands()
    {
        var targets = ProfileDecomposer.MergeTargets(
            Starts(("00:00", 80)), Starts(("00:00", 120), ("00:00", 130)), "mg/dl");

        Blocks(targets).Should().Equal((0, 80, 130));
    }

    [Fact]
    public void WithoutAHighTargetList_TheLowIsTheHighToo()
    {
        var targets = ProfileDecomposer.MergeTargets(Starts(("00:00", 100), ("06:00", 110)), [], "mg/dl");

        Blocks(targets).Should().Equal((0, 100, 100), (21600, 110, 110));
    }

    [Fact]
    public void WithoutALowTargetList_ThereIsNoTarget()
    {
        ProfileDecomposer.MergeTargets([], Starts(("00:00", 120)), "mg/dl").Should().BeEmpty();
    }

    [Fact]
    public void ConvertSensitivityValues_ConvertsMmolProfilesToMgdlPerUnit()
    {
        // A mmol profile stores ISF as mmol/L per unit (e.g. 2.8); the schedule contract is
        // mg/dL per unit, so it must be converted (2.8 * 18.0182 -> 50).
        var sens = new List<TimeValue> { new() { Time = "00:00", Value = 2.8 } };

        var result = ProfileDecomposer.ConvertSensitivityValues(sens, "mmol");

        result.Should().ContainSingle();
        result[0].Value.Should().Be(50);
    }

    [Fact]
    public void ConvertSensitivityValues_LeavesMgdlProfilesUnchanged()
    {
        var sens = new List<TimeValue> { new() { Time = "00:00", Value = 50.0 } };

        var result = ProfileDecomposer.ConvertSensitivityValues(sens, "mg/dl");

        result.Should().ContainSingle();
        result[0].Value.Should().Be(50);
    }

    [Theory]
    [InlineData("mmol", 63, 3.5)]
    [InlineData("mmol/L", 58, 3.2)]
    [InlineData("MMOL", 99, 5.5)]
    [InlineData("mmol", 90, 5.0)]
    public void FromMgdl_ConvertsMmolProfilesBackToOneDecimal(string units, double mgdl, double expected)
    {
        ProfileDecomposer.FromMgdl(mgdl, units).Should().Be(expected);
    }

    [Theory]
    [InlineData("mg/dl")]
    [InlineData("mg/dL")]
    [InlineData(null)]
    public void FromMgdl_LeavesMgdlProfilesUnchanged(string? units)
    {
        ProfileDecomposer.FromMgdl(99, units).Should().Be(99);
    }

    [Theory]
    [InlineData(2.8)]
    [InlineData(3.5)]
    [InlineData(5.5)]
    [InlineData(8.0)]
    public void FromMgdl_RoundTripsWhatTheWriteSideStored(double mmol)
    {
        var stored = ProfileDecomposer.ConvertSensitivityValues(
            [new TimeValue { Time = "00:00", Value = mmol }], "mmol")[0].Value;

        ProfileDecomposer.FromMgdl(stored, "mmol").Should().Be(mmol);
    }

    [Theory]
    [InlineData("mmoll")]
    [InlineData(" mmol")]
    [InlineData("mmol/L ")]
    [InlineData("MMOL/L")]
    public void EveryMmolSpelling_ConvertsTargetsAndSensitivityToMgdlOnWriteAndBackOnRead(string units)
    {
        var sens = ProfileDecomposer.ConvertSensitivityValues([new TimeValue { Time = "00:00", Value = 2.8 }], units);
        var targets = ProfileDecomposer.MergeTargets(At(5.0), At(7.0), units);

        sens[0].Value.Should().Be(50);
        targets.Should().ContainSingle().Which.Should().Match<TargetRangeEntry>(t => t.Low == 90 && t.High == 126);
        ProfileDecomposer.FromMgdl(sens[0].Value, units).Should().Be(2.8);
        ProfileDecomposer.FromMgdl(targets[0].Low, units).Should().Be(5.0);
        ProfileDecomposer.FromMgdl(targets[0].High, units).Should().Be(7.0);
    }

    [Theory]
    [InlineData("mg/dl")]
    [InlineData("mgdl")]
    [InlineData(" mg/dL ")]
    [InlineData(null)]
    public void MgdlProfile_IsNotConvertedOrRounded(string? units)
    {
        var sens = ProfileDecomposer.ConvertSensitivityValues([new TimeValue { Time = "00:00", Value = 45.5 }], units);
        var targets = ProfileDecomposer.MergeTargets(At(90), At(120), units);

        sens[0].Value.Should().Be(45.5);
        targets.Should().ContainSingle().Which.Should().Match<TargetRangeEntry>(t => t.Low == 90 && t.High == 120);
        ProfileDecomposer.FromMgdl(sens[0].Value, units).Should().Be(45.5);
    }

    private static List<TimeValue> At(params double[] values) =>
        values.Select((v, i) => new TimeValue { Time = $"{i * 6:00}:00", Value = v }).ToList();

    [Theory]
    [InlineData("mmol", 90, 99, 108, 126)]
    [InlineData("mmol/L", 1622, 1784, 1946, 2270)]
    public void MmolTargetsThatConvertAboveAnyRealTarget_AreStoredWithTheExtraConversionUndone(
        string units, double low1, double high1, double low2, double high2)
    {
        var targets = ProfileDecomposer.MergeTargets(At(low1, low2), At(high1, high2), units);

        targets.Select(t => (t.Low, t.High)).Should().Equal((90.0, 99.0), (108.0, 126.0));
    }

    [Fact]
    public void RealMmolTargets_AreConvertedOnce()
    {
        var target = ProfileDecomposer.MergeTargets(At(5.0), At(5.5), "mmol").Single();

        (target.Low, target.High).Should().Be((90.0, 99.0));
    }

    [Fact]
    public void MgdlTargets_AreStoredAsUploaded_HoweverLarge()
    {
        var target = ProfileDecomposer.MergeTargets(At(1622), At(1784), "mg/dl").Single();

        (target.Low, target.High).Should().Be((1622.0, 1784.0));
    }

    [Theory]
    [InlineData(90, 99, 1)]
    [InlineData(5.0, 5.5, 0)]
    public void UndoingAStoresTargets_IsLoggedAsAWarningNamingTheStore(double low, double high, int warnings)
    {
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger>();
        var profile = new Nocturne.Core.Models.Profile { Id = "doc", Mills = 0, Units = "mmol" };
        var data = new Nocturne.Core.Models.ProfileData { Units = "mmol", TargetLow = At(low), TargetHigh = At(high) };

        ProfileDecomposer.MapToTargetRangeSchedule(profile, data, "AAPS", "doc:AAPS", null, logger.Object);

        logger.Verify(
            l => l.Log(
                Microsoft.Extensions.Logging.LogLevel.Warning,
                It.IsAny<Microsoft.Extensions.Logging.EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("AAPS") && LoggedState.Text(state).Contains("doc:AAPS")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Exactly(warnings));
    }

    [Theory]
    [InlineData(23, 414)]
    [InlineData(25, 450)]
    [InlineData(63, 1135)]
    public void AMmolIsf_IsConvertedAsUploaded(double mmol, double mgdl)
    {
        ProfileDecomposer.ConvertSensitivityValues(At(mmol), "mmol").Single().Value.Should().Be(mgdl);
    }

    /// <remarks>
    /// Targets stop at 22.2 mmol/L, the highest one conversion keeps at or under 400 mg/dL; above it
    /// <see cref="ProfileDecomposer.MergeTargets(List{TimeValue}, List{TimeValue}, string?)"/> reads
    /// the values as mg/dL.
    /// </remarks>
    [Fact]
    public void EveryOneDecimalMmolValue_SurvivesRepeatedReadAndReupload()
    {
        var drifted = new List<double>();
        for (var tenths = 1; tenths <= 500; tenths++)
        {
            var uploaded = tenths / 10.0;
            var value = uploaded;
            for (var cycle = 0; cycle < 3; cycle++)
            {
                var sens = ProfileDecomposer.ConvertSensitivityValues(
                    [new TimeValue { Time = "00:00", Value = value }], "mmol")[0].Value;
                if (uploaded <= 22.2)
                {
                    var target = ProfileDecomposer.MergeTargets(
                        [new TimeValue { Time = "00:00", Value = value }],
                        [new TimeValue { Time = "00:00", Value = value }],
                        "mmol/L")[0];
                    sens.Should().Be(target.Low).And.Be(target.High);
                }

                value = ProfileDecomposer.FromMgdl(sens, "mmol");
            }

            if (value != uploaded)
                drifted.Add(uploaded);
        }

        drifted.Should().BeEmpty();
    }

    [Fact]
    public void AStoreWithNoUnitsOfItsOwn_KeepsTheUnitsOfItsDocument()
    {
        var (profile, store) = MmolDocument(storeUnits: null);

        ProfileDecomposer.MapToTherapySettings(profile, store, "Weekday", "id", true, null).Units.Should().Be("mmol");
    }

    [Fact]
    public void EachSetting_IsStoredFromItsOwnField_AndATimezoneThatIsNotSentStaysUnset()
    {
        var (profile, store) = MmolDocument(storeUnits: "mmol");
        (store.CarbsHr, store.CarbsHrHigh) = (25, 40);

        ProfileDecomposer.MapToBasalSchedule(profile, store, "Weekday", "id", null).Entries.Single().Value.Should().Be(0.8);
        ProfileDecomposer.MapToCarbRatioSchedule(profile, store, "Weekday", "id", null).Entries.Single().Value.Should().Be(9);
        var settings = ProfileDecomposer.MapToTherapySettings(profile, store, "Weekday", "id", false, null);
        (settings.CarbsHr, settings.CarbsHrHigh).Should().Be((25, 40));
        settings.Timezone.Should().BeNull("a profile without a timezone is not one in UTC");
        settings.DocumentDefaultProfile.Should().Be("Weekend");
    }

    private static (Profile Document, ProfileData Store) MmolDocument(string? storeUnits)
    {
        static List<TimeValue> AllDay(double value) => [new() { Time = "00:00", Value = value }];
        var store = new ProfileData
        {
            Units = storeUnits, Basal = AllDay(0.8), CarbRatio = AllDay(9),
        };
        return (new Profile { Units = "mmol", DefaultProfile = "Weekend", StartDate = "2026-03-01T00:00:00Z" }, store);
    }

    [Fact]
    public void ALowTargetThatIsRealBesideAHighOneThatIsNot_IsNotUndone()
    {
        List<TargetRangeEntry> targets = [new() { Time = "00:00", TimeAsSeconds = 0, Low = 90, High = 1784 }];

        ProfileDecomposer.UndoRepeatedTargetConversions(targets).Should().BeSameAs(targets);
    }
}
