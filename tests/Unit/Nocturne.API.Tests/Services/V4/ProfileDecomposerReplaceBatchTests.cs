using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The replace rule a connector's whole document and a v1 PUT share: the stored stores a document no
/// longer carries are soft-deleted as the system, and the stores it still carries are only upserted.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileDecomposerReplaceBatchTests
{
    private const string Id = "glooko_1700000000000";
    private static readonly DateTime StoredStart = new(2023, 11, 10, 8, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITherapySettingsRepository> _settings = new();
    private readonly Mock<IBasalScheduleRepository> _basal = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbs = new();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivity = new();
    private readonly Mock<ITargetRangeScheduleRepository> _targets = new();
    private readonly Mock<ITempBasalRateReresolver> _reresolver = new();
    private readonly Mock<ILoopClosedLoopStamper> _stamper = new();
    private readonly Mock<IProfileProjectionService> _projection = new();
    private readonly AuditContext _audit = new();
    private UpsertOutcome _outcome = UpsertOutcome.Created;
    private HashSet<string> _refused = [];

    public ProfileDecomposerReplaceBatchTests()
    {
        _projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        _settings
            .Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>());
        _settings
            .Setup(r => r.GetUserDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        _settings
            .Setup(r => r.GetDocumentRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _settings
            .Setup(r => r.GetDeletedLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        _settings
            .Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
            {
                var refused = ids.Where(_refused.Contains).ToHashSet(StringComparer.Ordinal);
                // Every id asked for is held, so a refusal that reads Held instead of DeletedByUser refuses them all.
                return new HeldLegacyIds(ids.ToHashSet(StringComparer.Ordinal), refused);
            });
        _settings.Setup(r => r.GetDefaultsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Upserting<ITherapySettingsRepository, TherapySettings>(_settings);
        Upserting<IBasalScheduleRepository, BasalSchedule>(_basal);
        Upserting<ICarbRatioScheduleRepository, CarbRatioSchedule>(_carbs);
        Upserting<ISensitivityScheduleRepository, SensitivitySchedule>(_sensitivity);
        Upserting<ITargetRangeScheduleRepository, TargetRangeSchedule>(_targets);
    }

    private void Upserting<TRepository, TRecord>(Mock<TRepository> mock)
        where TRepository : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, IV4Record
    {
        mock.As<ILegacyKeyedRepository<TRecord>>()
            .Setup(r => r.BulkUpsertByLegacyIdAsync(
                It.IsAny<IReadOnlyList<TRecord>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TRecord> records, WriteOrigin _, bool _, CancellationToken _) =>
                new LegacyUpsertBatch<TRecord>(
                    records
                        .Where(r => !_refused.Contains(r.LegacyId!))
                        .ToDictionary(r => r.LegacyId!, r => new LegacyUpsert<TRecord>(r, _outcome)),
                    _refused.Count));
    }

    private ProfileDecomposer Decomposer() => new(
        _settings.Object,
        _basal.Object,
        _carbs.Object,
        _sensitivity.Object,
        _targets.Object,
        _reresolver.Object,
        _stamper.Object,
        MoveStamperTestDeps.Inert().Object,
        _projection.Object,
        _audit,
        NullLogger<ProfileDecomposer>.Instance,
        Mock.Of<IRemoteControlRegistrationRepository>(),
        TimeProvider.System);

    private static ProfileData Program(double rate) => new()
    {
        Dia = 4,
        Units = "mg/dL",
        Basal = [new TimeValue { Time = "00:00", Value = rate, TimeAsSeconds = 0 }],
    };

    private static Profile Document(params (string Name, double Rate)[] stores) => new()
    {
        Id = Id,
        DefaultProfile = stores[0].Name,
        StartDate = "2023-11-14T22:13:20.000Z",
        Mills = 1700000000000,
        Units = "mg/dL",
        Store = stores.ToDictionary(s => s.Name, s => Program(s.Rate)),
    };

    private void Holds(params string[] stores) =>
        _settings
            .Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>
            {
                [Id] = [.. stores.Select(store => new TherapySettings
                {
                    LegacyId = $"{Id}:{store}",
                    ProfileName = store,
                    Timestamp = StoredStart,
                })],
            });

    private void VerifyDeleted(string store, Times times)
    {
        var legacyId = $"{Id}:{store}";
        _settings.Verify(r => r.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()), times);
        _basal.Verify(r => r.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()), times);
        _carbs.Verify(r => r.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()), times);
        _sensitivity.Verify(r => r.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()), times);
        _targets.Verify(r => r.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()), times);
    }

    [Fact]
    public async Task ARenamedProgram_DeletesTheOldStore_AndWritesTheNewOne()
    {
        Holds("Weekday", "Old name");

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0), ("New name", 0.8))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Old name", Times.Once());
        VerifyDeleted("Weekday", Times.Never());
        VerifyDeleted("New name", Times.Never());
        _basal.As<ILegacyKeyedRepository<BasalSchedule>>().Verify(
            r => r.BulkUpsertByLegacyIdAsync(
                It.Is<IReadOnlyList<BasalSchedule>>(s => s.Select(b => b.LegacyId).Contains($"{Id}:New name")),
                WriteOrigin.Live, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoVersionsOfADocument_WriteOnlyTheLast_AndDeleteAStoreOnlyAnEarlierOneCarried(bool earlierStoreIsStored)
    {
        if (earlierStoreIsStored)
            Holds("Weekday", "Weekend");
        var earlier = Document(("Weekday", 1.0), ("Weekend", 0.8));
        var last = Document(("Weekday", 1.2));

        await Decomposer().ReplaceBatchAsync([earlier, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Weekend", earlierStoreIsStored ? Times.Once() : Times.Never());
        _basal.As<ILegacyKeyedRepository<BasalSchedule>>().Verify(
            r => r.BulkUpsertByLegacyIdAsync(
                It.Is<IReadOnlyList<BasalSchedule>>(s =>
                    s.Select(b => b.LegacyId).SequenceEqual(new[] { $"{Id}:Weekday" })
                    && s.Single().Entries.Single().Value == 1.2),
                WriteOrigin.Live, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TwoVersionsOfADocument_WhoseLastWasRefused_AreBothRefused()
    {
        _refused = [$"{Id}:Weekday"];
        var earlier = Document(("Weekday", 1.0), ("Weekend", 0.8));
        var last = Document(("Weekday", 1.2));

        var result = await Decomposer().ReplaceBatchAsync([earlier, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Refused.Should().BeEquivalentTo([earlier, last], options => options.Using(ReferenceEqualityComparer.Instance as IEqualityComparer<Profile>));
    }

    [Fact]
    public async Task ALastVersionWithNoStore_LeavesTheVersionBeforeItAsTheDocument()
    {
        var earlier = Document(("Weekday", 1.0));
        var last = Document(("Weekday", 1.0));
        last.Store.Clear();

        await Decomposer().ReplaceBatchAsync([earlier, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _basal.As<ILegacyKeyedRepository<BasalSchedule>>().Verify(
            r => r.BulkUpsertByLegacyIdAsync(
                It.Is<IReadOnlyList<BasalSchedule>>(s => s.Single().LegacyId == $"{Id}:Weekday"),
                WriteOrigin.Live, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TheVersionsOfADocumentThatWereNotWritten_AreSuperseded()
    {
        var earlier = Document(("Weekday", 1.0), ("Weekend", 0.8));
        var last = Document(("Weekday", 1.2));

        var result = await Decomposer().ReplaceBatchAsync([earlier, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Superseded.Should().BeEquivalentTo([earlier], options => options.Using(ReferenceEqualityComparer.Instance as IEqualityComparer<Profile>));
    }

    [Fact]
    public async Task ALastVersionWithNoStore_IsTheSupersededOne()
    {
        var earlier = Document(("Weekday", 1.0));
        var last = Document(("Weekday", 1.0));
        last.Store.Clear();

        var result = await Decomposer().ReplaceBatchAsync([earlier, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Superseded.Should().BeEquivalentTo([last], options => options.Using(ReferenceEqualityComparer.Instance as IEqualityComparer<Profile>));
    }

    [Fact]
    public async Task AnUnchangedDocument_DeletesNothing_AndRewritesNothing()
    {
        Holds("Weekday", "Weekend");
        _outcome = UpsertOutcome.Unchanged;

        var result = await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0), ("Weekend", 0.8))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Weekday", Times.Never());
        VerifyDeleted("Weekend", Times.Never());
        _settings.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TherapySettings>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        result.CreatedRecords.Should().BeEmpty();
        result.UpdatedRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOmnipod5Document_RetiresTheOrphanProfileStore_AndKeepsItsProgramsWithTheirSchedules()
    {
        Holds("Profile", "Weekday", "Weekend");

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0), ("Weekend", 0.8))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Profile", Times.Once());
        VerifyDeleted("Weekday", Times.Never());
        VerifyDeleted("Weekend", Times.Never());
        _basal.As<ILegacyKeyedRepository<BasalSchedule>>().Verify(
            r => r.BulkUpsertByLegacyIdAsync(
                It.Is<IReadOnlyList<BasalSchedule>>(s =>
                    s.Count == 2 && s.All(b => b.Entries.Count == 1 && b.LegacyId!.StartsWith(Id + ":Week"))),
                WriteOrigin.Live, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TheDeleteIsMadeAsTheSystem()
    {
        Holds("Weekday", "Old name");
        bool? asSystem = null;
        _settings
            .Setup(r => r.DeleteByLegacyIdAsync($"{Id}:Old name", WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => asSystem = _audit.IsSystem)
            .ReturnsAsync(1);

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        asSystem.Should().BeTrue();
        _audit.IsSystem.Should().BeFalse();
    }

    [Fact]
    public async Task AStoreTheWriteRefused_DeletesNothing_EvenWhenTheOthersWereWritten()
    {
        Holds("Weekday", "Weekend", "Old name");
        _refused = [$"{Id}:Weekday"];

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0), ("Weekend", 0.8))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Old name", Times.Never());
    }

    [Fact]
    public async Task AReplaceOfAWhollyRefusedNewestDocument_LeavesTheStoredDefault()
    {
        _refused = [$"{Id}:Weekday"];

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.SetDefaultAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADocumentWhoseStoresAreAllLive_AsksNoRepositoryWhichAUserDeleted()
    {
        Holds("Weekday");

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(
            r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ADocumentWithNoStore_DeletesNothing()
    {
        Holds("Weekday");

        await Decomposer().ReplaceBatchAsync(
            [new Profile { Id = Id, Store = [] }], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Weekday", Times.Never());
    }

    [Fact]
    public async Task ADocumentWithNoStore_WhoseUserDeletedIt_IsRefusedWithItsSupersededVersions()
    {
        _settings
            .Setup(r => r.GetUserDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string> { Id });
        var first = new Profile { Id = Id, Store = [] };
        var last = new Profile { Id = Id, Store = [] };

        var result = await Decomposer().ReplaceBatchAsync(
            [first, last], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Refused.Should().BeEquivalentTo([first, last]);
        _settings.Verify(
            r => r.GetUserDeletedDocumentIdsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { Id })), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ADocumentWithNoStore_ThatIsStored_AsksNoRepositoryWhichAUserDeleted()
    {
        Holds("Weekday");

        var result = await Decomposer().ReplaceBatchAsync(
            [new Profile { Id = Id, Store = [] }], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Refused.Should().BeEmpty();
        _settings.Verify(
            r => r.GetUserDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ADocumentWithNoStore_NextToAnInvalidOne_ReadsTheStoredRowsOnce()
    {
        var invalid = Document(("Weekday", 1.0));
        invalid.Id = "glooko_1800000000000";
        invalid.IsValid = false;

        await Decomposer().ReplaceBatchAsync(
            [new Profile { Id = Id, Store = [] }, invalid], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ADocumentWithNoStore_NextToAWritableOne_ReadsTheStoredRowsOnce()
    {
        var writable = Document(("Weekday", 1.0));
        writable.Id = "glooko_1800000000000";

        await Decomposer().ReplaceBatchAsync(
            [new Profile { Id = Id, Store = [] }, writable], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.GetDocumentRowsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 2), It.IsAny<CancellationToken>()), Times.Once);
        _settings.Verify(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ADocumentOfAnotherId_IsNotTouched()
    {
        Holds("Weekday", "Old name");

        var other = Document(("Weekday", 1.0));
        other.Id = "glooko_1800000000000";
        await Decomposer().ReplaceBatchAsync([other], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyDeleted("Old name", Times.Never());
    }

    [Fact]
    public async Task ADocumentWithoutAnId_IsLeftToTheWriteThatMintsOne()
    {
        Holds("Weekday", "Old name");
        var anonymous = Document(("Weekday", 1.0));
        anonymous.Id = null;

        var result = await Decomposer().ReplaceBatchAsync([anonymous], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.CorrelationId.Should().BeNull();
        _settings.Verify(r => r.BulkUpsertByLegacyIdAsync(
            It.IsAny<IReadOnlyList<TherapySettings>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyDeleted("Old name", Times.Never());
        VerifyDeleted("Weekday", Times.Never());
    }

    [Fact]
    public async Task AnInvalidDocument_IsSettledAsTheBatchSettlesIt_AndDeletesTheStoredDocument()
    {
        Holds("Weekday");
        _settings
            .Setup(r => r.DeleteByLegacyIdPrefixAsync($"{Id}:", WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        var invalid = Document(("Weekday", 1.0));
        invalid.IsValid = false;

        var result = await Decomposer().ReplaceBatchAsync([invalid], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Invalidated.Should().ContainSingle();
        _settings.Verify(r => r.DeleteByLegacyIdPrefixAsync($"{Id}:", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AValidDocument_NextToAnInvalidOne_IsStillReplaced_AndTheInvalidOneIsSettled()
    {
        const string otherId = "glooko_1800000000000";
        Holds("Weekday", "Old name");
        _settings
            .Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>
            {
                [Id] =
                [
                    new TherapySettings { LegacyId = $"{Id}:Weekday", ProfileName = "Weekday", Timestamp = StoredStart },
                    new TherapySettings { LegacyId = $"{Id}:Old name", ProfileName = "Old name", Timestamp = StoredStart },
                ],
                [otherId] = [new TherapySettings { LegacyId = $"{otherId}:Weekday", ProfileName = "Weekday", Timestamp = StoredStart }],
            });
        _settings
            .Setup(r => r.DeleteByLegacyIdPrefixAsync($"{otherId}:", WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        var invalid = Document(("Weekday", 1.0));
        invalid.Id = otherId;
        invalid.IsValid = false;

        var result = await Decomposer().ReplaceBatchAsync(
            [invalid, Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        result.Invalidated.Should().ContainSingle().Which.Id.Should().Be(otherId);
        VerifyDeleted("Old name", Times.Once());
    }

    [Fact]
    public async Task AValidDocument_IsNotSettledAsInvalid()
    {
        Holds("Weekday", "Old name");

        await Decomposer().ReplaceBatchAsync([Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.GetDeletedLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARowServedUnderItsOwnId_IsKeyedUnderTheDocument_BeforeTheUpsert()
    {
        var row = new TherapySettings
        {
            Id = Guid.NewGuid(),
            LegacyId = null,
            ProfileName = "Weekday",
            Timestamp = new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc),
        };
        _settings
            .Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>> { [Id] = [row] });

        await Decomposer().ReplaceBatchAsync([Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.UpdateAsync(
            row.Id, It.Is<TherapySettings>(t => t.LegacyId == $"{Id}:Weekday"), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheVersionsTheReplaceTouched_AreFollowed()
    {
        Holds("Weekday", "Old name");
        var start = StoredStart;

        await Decomposer().ReplaceBatchAsync([Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _stamper.Verify(s => s.AfterLoopSettingsWrittenAsync(
            It.Is<IReadOnlyCollection<DateTime>>(starts => starts.Contains(start)), It.IsAny<CancellationToken>()), Times.Once);
        _reresolver.Verify(r => r.AfterSchedulesWrittenAsync(
            It.Is<IReadOnlyCollection<(string ProfileName, DateTime Start)>>(v => v.Any(version => version.ProfileName == "Old name" && version.Start == start)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABatchOfTwoDocuments_ReadsTheStoredRowsOnce()
    {
        var other = Document(("Weekday", 1.0));
        other.Id = "glooko_1800000000000";

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0)), other], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        _settings.Verify(r => r.GetDocumentRowsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 2), It.IsAny<CancellationToken>()), Times.Once);
        _settings.Verify(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void VerifyStampedStart(DateTime start, Times times) =>
        _stamper.Verify(s => s.AfterLoopSettingsWrittenAsync(
            It.Is<IReadOnlyCollection<DateTime>>(starts => starts.Contains(start)), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task AnUnchangedDocument_StampsNoStoredStart()
    {
        Holds("Weekday", "Weekend");
        _outcome = UpsertOutcome.Unchanged;

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0), ("Weekend", 0.8))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyStampedStart(StoredStart, Times.Never());
    }

    [Theory]
    [InlineData(UpsertOutcome.Created)]
    [InlineData(UpsertOutcome.Updated)]
    public async Task AChangedStoredVersion_StampsItsStart(UpsertOutcome outcome)
    {
        Holds("Weekday");
        _outcome = outcome;

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyStampedStart(StoredStart, Times.Once());
    }

    [Fact]
    public async Task ADroppedStoredVersion_StampsItsStart_WhateverTheRestDid()
    {
        Holds("Weekday", "Old name");
        _outcome = UpsertOutcome.Unchanged;

        await Decomposer().ReplaceBatchAsync(
            [Document(("Weekday", 1.0))], WriteOrigin.Live, RemoteControlStamp.DocumentTime);

        VerifyStampedStart(StoredStart, Times.Once());
    }
}
