using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Whether a deleted therapy profile stays deleted when the connector that relayed it syncs again.
/// The delete writes a <c>deleted_by_user</c> tombstone and the ingest path drops any legacy id a
/// tombstone holds, so the two are exercised together against a real schema.
/// <c>ExecuteUpdateAsync</c> and the audit transaction need a relational provider, hence SQLite.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileDeletionServiceRecreationTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string UpstreamDocumentId = "5f2b1c9e8a7d4b0012345678";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly Moq.Mock<ILoopClosedLoopStamper> _closedLoop = new();

    public ProfileDeletionServiceRecreationTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task UserDelete_ThenResyncOfTheSameUpstreamDocument_DoesNotResurrectTheProfile()
    {
        var decomposer = Decomposer(User());
        await decomposer.DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);
        (await LiveProfileNames()).Should().BeEquivalentTo(["Default", "Weekend"]);

        var result = await Deletion(User()).DeleteByProfileNameAsync("Default");

        result.Deleted.Should().BeTrue();
        result.DeletedRecords.Should().Be(5, "one row per name in each of the five profile tables");

        await decomposer.DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        (await LiveProfileNames()).Should().BeEquivalentTo(["Weekend"],
            "the user tombstone holds the legacy id, so the relay cannot re-create the profile");
    }

    /// <summary>
    /// The counterpart of the guard. A sweep the system issued leaves the rows re-creatable, so a
    /// connector that clears and re-pulls its own data still restores the profile.
    /// </summary>
    [Fact]
    public async Task SystemDelete_ThenResyncOfTheSameUpstreamDocument_RestoresTheProfile()
    {
        var decomposer = Decomposer(new SystemAuditContext());
        await decomposer.DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        var result = await Deletion(new SystemAuditContext()).DeleteByProfileNameAsync("Default");

        result.Deleted.Should().BeTrue();

        await decomposer.DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        (await LiveProfileNames()).Should().BeEquivalentTo(["Default", "Weekend"],
            "a system sweep leaves deleted_by_user false, which does not block re-creation");
    }

    /// <summary>
    /// Characterises the tombstone's reach. The guard keys on the legacy id, which for a profile is
    /// <c>{upstream _id}:{storeName}</c>. A second upstream document carrying the same store name
    /// therefore presents an id no tombstone holds.
    /// </summary>
    [Fact]
    public async Task UserDelete_ThenIngestOfANewUpstreamDocument_RecreatesTheProfileUnderTheSameName()
    {
        var decomposer = Decomposer(User());
        await decomposer.DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        await Deletion(User()).DeleteByProfileNameAsync("Default");

        await decomposer.DecomposeBatchAsync(
            [UpstreamProfile(documentId: "6a3c2d0f9b8e5c0087654321")], WriteOrigin.Live);

        (await LiveProfileNames()).Should().Contain("Default",
            "a different upstream document id is a different legacy id, which no tombstone holds");
    }

    [Fact]
    public async Task Delete_RemovesEveryProfileScopedTableForTheName_AndLeavesTheOthersAlone()
    {
        await Decomposer(User()).DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        await Deletion(User()).DeleteByProfileNameAsync("Default");

        await using var verify = _db.CreateContext();
        verify.TherapySettings.Count(e => e.ProfileName == "Default").Should().Be(0);
        verify.BasalSchedules.Count(e => e.ProfileName == "Default").Should().Be(0);
        verify.CarbRatioSchedules.Count(e => e.ProfileName == "Default").Should().Be(0);
        verify.SensitivitySchedules.Count(e => e.ProfileName == "Default").Should().Be(0);
        verify.TargetRangeSchedules.Count(e => e.ProfileName == "Default").Should().Be(0);

        verify.TherapySettings.Count(e => e.ProfileName == "Weekend").Should().Be(1);
        verify.BasalSchedules.Count(e => e.ProfileName == "Weekend").Should().Be(1);
    }

    /// <summary>
    /// The case the endpoint exists for: a stale <c>Default</c> relayed from an uploader beside the
    /// <c>default</c> a pump writes. Deleting one must not touch the other.
    /// </summary>
    [Fact]
    public async Task Delete_MatchesTheProfileNameCaseSensitively()
    {
        var decomposer = Decomposer(User());
        await decomposer.DecomposeBatchAsync(
            [UpstreamProfile(stores: ["Default", "Weekend"]),
             UpstreamProfile(documentId: "6a3c2d0f9b8e5c0087654321", stores: ["default"])],
            WriteOrigin.Live);

        var result = await Deletion(User()).DeleteByProfileNameAsync("Default");

        result.Deleted.Should().BeTrue();
        (await LiveProfileNames()).Should().BeEquivalentTo(["Weekend", "default"]);
    }

    [Fact]
    public async Task Delete_RestampsTheLoopSnapshotsTheDeletedVersionsGoverned()
    {
        await Decomposer(User()).DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        await Deletion(User()).DeleteByProfileNameAsync("Default");

        _closedLoop.Verify(s => s.AfterLoopSettingsWrittenAsync(
            Moq.It.Is<IReadOnlyCollection<DateTime>>(starts =>
                starts.SequenceEqual(new[] { new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) })),
            Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
    }

    [Fact]
    public async Task Delete_RefusesTheDefaultProfile()
    {
        await Decomposer(User()).DecomposeBatchAsync(
            [UpstreamProfile(defaultProfile: "Default")], WriteOrigin.Live);

        var result = await Deletion(User()).DeleteByProfileNameAsync("Default");

        result.Refusal.Should().Be(ProfileDeletionRefusal.DefaultProfile,
            "the upstream document names Default as its defaultProfile");
        result.DeletedRecords.Should().Be(0);
        (await LiveProfileNames()).Should().Contain("Default");
    }

    [Fact]
    public async Task Delete_RefusesTheOnlyProfile()
    {
        await Decomposer(User()).DecomposeBatchAsync(
            [UpstreamProfile(stores: ["Solo"], defaultProfile: "none")], WriteOrigin.Live);

        var result = await Deletion(User()).DeleteByProfileNameAsync("Solo");

        result.Refusal.Should().Be(ProfileDeletionRefusal.OnlyProfile);
        (await LiveProfileNames()).Should().BeEquivalentTo(["Solo"]);
    }

    [Fact]
    public async Task Delete_ReportsAnUnknownNameAsNotFound()
    {
        await Decomposer(User()).DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);

        var changes = new RecordingRecordChanges();

        var result = await Deletion(User(), changes).DeleteByProfileNameAsync("Nonexistent");

        result.Refusal.Should().Be(ProfileDeletionRefusal.NotFound);
        changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_AnnouncesEveryProfileModelOnceCommitted()
    {
        await Decomposer(User()).DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);
        var changes = new ReadAtPublishRecordChanges<List<string>>(LiveProfileNames);

        (await Deletion(User(), changes).DeleteByProfileNameAsync("Default")).Deleted.Should().BeTrue();

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().BeEquivalentTo([
            typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule),
            typeof(SensitivitySchedule), typeof(TargetRangeSchedule)]);
        published.Read.Should().BeEquivalentTo(["Weekend"], "the delete is committed before it is announced");
    }

    [Fact]
    public async Task Delete_ClearsTheCachedVersionsOfTheDeletedProfile()
    {
        var audit = User();
        await Decomposer(audit).DecomposeBatchAsync([UpstreamProfile()], WriteOrigin.Live);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var tenantCache = TestTenantCache.Create(memory);
        var versions = new ProfileVersionCache(tenantCache);
        var basal = new BasalScheduleRepository(_factory, audit, NullLogger<BasalScheduleRepository>.Instance);

        (await versions.GetVersionsAsync(basal, "Default", default)).Should().HaveCount(1);

        var deletion = new ProfileDeletionService(
            _factory,
            Stores(audit),
            audit,
            _closedLoop.Object,
            TimeProvider.System,
            NullLogger<ProfileDeletionService>.Instance,
            new LegacyReadCacheInvalidation(tenantCache, NullLogger<LegacyReadCacheInvalidation>.Instance).AsRecordChanges());
        await deletion.DeleteByProfileNameAsync("Default");

        (await versions.GetVersionsAsync(basal, "Default", default)).Should().BeEmpty(
            "the delete reports the profile models, so the versions read before it are not served after");
    }

    /// <summary>
    /// An update of a document is on its way to Nightscout when a profile of it is deleted by name: the send finds the
    /// document as reads serve it now, whether or not another profile is left in it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_TellsASendUnderWayOfEveryDocumentItChanged(bool deleted)
    {
        const string alone = "6a3c2d0f9b8e5c0087654321";
        var older = UpstreamProfile(alone, ["Default"]);
        older.StartDate = "2025-12-01T00:00:00.000Z";
        await Decomposer(User()).DecomposeBatchAsync([UpstreamProfile(), older], WriteOrigin.Live);
        var served = new ServedDocumentsDouble();
        var send = served.OfARequest();
        var service = new ProfileDeletionService(
            _factory, Stores(User()), User(), _closedLoop.Object, TimeProvider.System, NullLogger<ProfileDeletionService>.Instance,
            served: served.OfARequest());

        (await service.DeleteByProfileNameAsync(deleted ? "Default" : "Nonexistent")).Deleted.Should().Be(deleted);

        var told = new List<string>();
        await send.CorrectAsync(typeof(Profile), [UpstreamDocumentId, alone], (id, _) =>
        {
            told.Add(id);
            return Task.CompletedTask;
        });
        told.Should().BeEquivalentTo(deleted ? [UpstreamDocumentId, alone] : Array.Empty<string>());
    }

    private ProfileDecomposer Decomposer(IAuditContext audit) => new(
        new TherapySettingsRepository(_factory, audit, NullLogger<TherapySettingsRepository>.Instance),
        new BasalScheduleRepository(_factory, audit, NullLogger<BasalScheduleRepository>.Instance),
        new CarbRatioScheduleRepository(_factory, audit, NullLogger<CarbRatioScheduleRepository>.Instance),
        new SensitivityScheduleRepository(_factory, audit, NullLogger<SensitivityScheduleRepository>.Instance),
        new TargetRangeScheduleRepository(_factory, audit, NullLogger<TargetRangeScheduleRepository>.Instance),
        TempBasalTestDeps.NoReresolution(),
        Moq.Mock.Of<ILoopClosedLoopStamper>(),
        MoveStamperTestDeps.Inert().Object,
        Moq.Mock.Of<IProfileProjectionService>(),
        audit,
        NullLogger<ProfileDecomposer>.Instance,
        Moq.Mock.Of<IRemoteControlRegistrationRepository>(),
        TimeProvider.System);

    private ProfileDeletionService Deletion(IAuditContext audit, IRecordChangePublisher? changes = null) => new(
        _factory,
        Stores(audit),
        audit,
        _closedLoop.Object,
        TimeProvider.System,
        NullLogger<ProfileDeletionService>.Instance,
        changes);

    private ProfileStoreTimelineSource Stores(IAuditContext audit) =>
        new(new TherapySettingsRepository(_factory, audit, NullLogger<TherapySettingsRepository>.Instance));

    private async Task<List<string>> LiveProfileNames()
    {
        await using var verify = _db.CreateContext();
        return await verify.TherapySettings.Select(e => e.ProfileName).Distinct().ToListAsync();
    }

    /// <summary>One Nightscout profile document, as the relay connector deserializes it.</summary>
    private static Profile UpstreamProfile(
        string documentId = UpstreamDocumentId,
        string[]? stores = null,
        string defaultProfile = "Weekend") => new()
        {
            Id = documentId,
            DefaultProfile = defaultProfile,
            Units = "mg/dL",
            EnteredBy = "Loop",
            StartDate = "2026-01-01T00:00:00.000Z",
            CreatedAt = "2026-01-01T00:00:00.000Z",
            Store = (stores ?? ["Default", "Weekend"]).ToDictionary(
            name => name,
            _ => new ProfileData
            {
                Dia = 5.0,
                CarbsHr = 20,
                Delay = 20,
                Timezone = "UTC",
                Units = "mg/dL",
                Basal = [new TimeValue { Time = "00:00", Value = 0.8, TimeAsSeconds = 0 }],
                CarbRatio = [new TimeValue { Time = "00:00", Value = 10, TimeAsSeconds = 0 }],
                Sens = [new TimeValue { Time = "00:00", Value = 50, TimeAsSeconds = 0 }],
                TargetLow = [new TimeValue { Time = "00:00", Value = 100, TimeAsSeconds = 0 }],
                TargetHigh = [new TimeValue { Time = "00:00", Value = 120, TimeAsSeconds = 0 }],
            }),
        };

    private static TestAuditActor User() => new() { SubjectName = "tester" };
}
