using Microsoft.EntityFrameworkCore;
using FluentAssertions;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class SleepSessionRepositoryTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly NocturneDbContext _context;
    private readonly SleepSessionRepository _repository;
    private readonly ReadAtPublishRecordChanges<int> _changes;

    public SleepSessionRepositoryTests()
    {
        var dbName = $"sleep_session_tests_{Guid.NewGuid()}";
        _context = TestDbContextFactory.CreateInMemoryContext(dbName);
        _context.TenantId = TenantA;
        _changes = new ReadAtPublishRecordChanges<int>(CountSessions);
        _repository = new SleepSessionRepository(new TestNocturneDbContextFactory(_context), changes: _changes, time: TimeProvider.System);
    }

    private Task<int> CountSessions() => _repository.CountSessionsAsync();

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private SleepSessionEntity CreateEntity(
        Guid tenantId,
        DateTime startTime,
        DateTime endTime,
        string source = "Fitbit",
        string type = "Overnight",
        string? originalId = null)
    {
        return new SleepSessionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            StartTime = startTime,
            EndTime = endTime,
            Source = source,
            Type = type,
            DetectionMethod = "Auto",
            DurationMs = (long)(endTime - startTime).TotalMilliseconds,
            TotalSleepMs = (long)(endTime - startTime).TotalMilliseconds,
            OriginalId = originalId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private async Task SeedAsync(params SleepSessionEntity[] entities)
    {
        _context.SleepSessions.AddRange(entities);
        await _context.SaveChangesAsync();
    }

    // --- GetSessionsAsync ---

    [Fact]
    public async Task GetSessionsAsync_returns_empty_when_no_data()
    {
        var result = await _repository.GetSessionsAsync();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSessionsAsync_filters_by_date_range()
    {
        // Session that spans 22:00 Jan 1 to 06:00 Jan 2
        var session1 = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        // Session that spans 22:00 Jan 2 to 06:00 Jan 3
        var session2 = CreateEntity(TenantA,
            new DateTime(2026, 1, 2, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 3, 6, 0, 0, DateTimeKind.Utc));

        // Session that spans 22:00 Jan 3 to 06:00 Jan 4
        var session3 = CreateEntity(TenantA,
            new DateTime(2026, 1, 3, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 4, 6, 0, 0, DateTimeKind.Utc));

        await SeedAsync(session1, session2, session3);

        // Query for sessions overlapping Jan 2
        var from = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 1, 2, 23, 59, 59, DateTimeKind.Utc);
        var result = (await _repository.GetSessionsAsync(from: from, to: to)).ToList();

        // session1 ends Jan 2 06:00 (EndTime >= from) and starts Jan 1 22:00 (StartTime <= to) => included
        // session2 starts Jan 2 22:00 (StartTime <= to) and ends Jan 3 06:00 (EndTime >= from) => included
        // session3 starts Jan 3 22:00 (StartTime > to) => excluded
        result.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetSessionsAsync_respects_tenant_isolation()
    {
        var ourSession = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        var theirSession = CreateEntity(TenantB,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        await SeedAsync(ourSession, theirSession);

        var result = (await _repository.GetSessionsAsync()).ToList();

        result.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetSessionsAsync_filters_by_type()
    {
        var overnight = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            type: "Overnight");

        var nap = CreateEntity(TenantA,
            new DateTime(2026, 1, 2, 13, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 14, 0, 0, DateTimeKind.Utc),
            type: "Nap");

        await SeedAsync(overnight, nap);

        var result = (await _repository.GetSessionsAsync(type: SleepSessionType.Nap)).ToList();

        result.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetSessionsAsync_includes_stages_when_requested()
    {
        var entity = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        entity.Stages =
        [
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                Stage = "Light",
                Ordinal = 0,
            },
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                Stage = "Deep",
                Ordinal = 1,
            },
        ];

        await SeedAsync(entity);

        var result = (await _repository.GetSessionsAsync(includeStages: true)).ToList();

        result.Should().HaveCount(1);
        result[0].Stages.Should().HaveCount(2);
        result[0].Stages![0].Stage.Should().Be(SleepStageType.Light);
        result[0].Stages![1].Stage.Should().Be(SleepStageType.Deep);
    }

    [Fact]
    public async Task GetSessionsAsync_omits_stages_by_default()
    {
        var entity = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        entity.Stages =
        [
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                Stage = "Light",
                Ordinal = 0,
            },
        ];

        await SeedAsync(entity);

        var result = (await _repository.GetSessionsAsync()).ToList();

        result.Should().HaveCount(1);
        result[0].Stages.Should().BeNull();
    }

    [Fact]
    public async Task GetSessionsAsync_filters_by_source()
    {
        var fitbit = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            source: "Fitbit");

        var oura = CreateEntity(TenantA,
            new DateTime(2026, 1, 2, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 3, 6, 0, 0, DateTimeKind.Utc),
            source: "Oura");

        await SeedAsync(fitbit, oura);

        var result = (await _repository.GetSessionsAsync(source: SleepSource.Oura)).ToList();

        result.Should().HaveCount(1);
    }

    // --- CountSessionsStartingInAsync ---

    [Fact]
    public async Task CountSessionsStartingInAsync_leaves_out_a_session_that_only_reaches_into_the_window()
    {
        var from = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        await SeedAsync(
            CreateEntity(TenantA, from.AddHours(-2), from.AddHours(6)),
            CreateEntity(TenantA, from, from.AddHours(8)),
            CreateEntity(TenantA, from.AddHours(22), from.AddHours(30)));

        (await _repository.CountSessionsStartingInAsync(from, from.AddHours(12))).Should().Be(1);
        (await _repository.CountSessionsStartingInAsync(from, null)).Should().Be(2);
        (await _repository.CountSessionsStartingInAsync(null, null)).Should().Be(3);
    }

    // --- CountSessionsAsync ---

    [Fact]
    public async Task CountSessionsAsync_returns_filtered_count()
    {
        var session1 = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        var session2 = CreateEntity(TenantA,
            new DateTime(2026, 1, 2, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 3, 6, 0, 0, DateTimeKind.Utc));

        await SeedAsync(session1, session2);

        var count = await _repository.CountSessionsAsync();

        count.Should().Be(2);
    }

    // --- GetSessionByIdAsync ---

    [Fact]
    public async Task GetSessionByIdAsync_includes_stages_and_biometric_samples()
    {
        var entity = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        entity.Stages =
        [
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                Stage = "Light",
                Ordinal = 0,
            },
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                Stage = "Deep",
                Ordinal = 1,
            },
        ];

        entity.BiometricSamples =
        [
            new SleepBiometricSampleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                Timestamp = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                HeartRate = 58.0f,
            },
        ];

        await SeedAsync(entity);

        var result = await _repository.GetSessionByIdAsync(entity.Id);

        result.Should().NotBeNull();
        result!.Stages.Should().HaveCount(2);
        result.Stages![0].Stage.Should().Be(SleepStageType.Light);
        result.Stages[1].Stage.Should().Be(SleepStageType.Deep);
        result.BiometricSamples.Should().HaveCount(1);
        result.BiometricSamples![0].HeartRate.Should().Be(58.0f);
    }

    [Fact]
    public async Task GetSessionByIdAsync_returns_null_when_not_found()
    {
        var result = await _repository.GetSessionByIdAsync(Guid.CreateVersion7());

        result.Should().BeNull();
    }

    // --- GetSessionBySourceRecordAsync ---

    [Fact]
    public async Task GetSessionBySourceRecordAsync_matches_source_and_original_id_together()
    {
        var start = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc);
        var manual = CreateEntity(TenantA, start, end, source: "Manual", originalId: "rec-1");
        var fitbit = CreateEntity(TenantA, start, end, source: "Fitbit", originalId: "rec-2");
        await SeedAsync(manual, fitbit);

        (await _repository.GetSessionBySourceRecordAsync(SleepSource.Manual, "rec-1"))!
            .Id.Should().Be(manual.Id.ToString());
        (await _repository.GetSessionBySourceRecordAsync(SleepSource.Manual, "rec-2")).Should().BeNull();
    }

    [Fact]
    public async Task GetSessionBySourceRecordAsync_skips_a_deleted_session()
    {
        var deleted = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            source: "Manual", originalId: "rec-1");
        deleted.DeletedAt = DateTime.UtcNow;
        await SeedAsync(deleted);

        (await _repository.GetSessionBySourceRecordAsync(SleepSource.Manual, "rec-1")).Should().BeNull();
    }

    // --- UpsertSessionAsync ---

    [Fact]
    public async Task UpsertSessionAsync_creates_new_session()
    {
        var session = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
            TotalSleepMs = 25_200_000,
            OriginalId = "fitbit-abc-123",
        };

        var result = await _repository.UpsertSessionAsync(session);

        result.Should().NotBeNull();
        result.OriginalId.Should().Be("fitbit-abc-123");

        var count = await _repository.CountSessionsAsync();
        count.Should().Be(1);
        AnnouncedSessionCounts.Should().Equal([1], "the session is saved before it is announced");
    }

    [Fact]
    public async Task UpsertSessionAsync_replaces_on_duplicate_source_and_original_id()
    {
        var session1 = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
            TotalSleepMs = 25_200_000,
            OriginalId = "fitbit-abc-123",
            SleepScore = 80,
        };

        await _repository.UpsertSessionAsync(session1);

        var session2 = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 30, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 30_600_000,
            TotalSleepMs = 27_000_000,
            OriginalId = "fitbit-abc-123",
            SleepScore = 85,
        };

        var result = await _repository.UpsertSessionAsync(session2);

        result.SleepScore.Should().Be(85);

        var count = await _repository.CountSessionsAsync();
        count.Should().Be(1);
    }

    [Fact]
    public async Task UpsertSessionAsync_replaces_by_id_when_original_id_is_null()
    {
        var existing = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            originalId: "fitbit-abc-123");
        existing.SleepScore = 80;

        await SeedAsync(existing);

        var incoming = new SleepSession
        {
            Id = existing.Id.ToString(),
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 30, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 30_600_000,
            TotalSleepMs = 27_000_000,
            OriginalId = null,
            SleepScore = 85,
        };

        var result = await _repository.UpsertSessionAsync(incoming);

        result.Id.Should().Be(existing.Id.ToString());
        result.SleepScore.Should().Be(85);

        var count = await _repository.CountSessionsAsync();
        count.Should().Be(1);
    }

    [Fact]
    public async Task UpsertSessionAsync_replaces_by_id_when_original_id_differs()
    {
        using var database = TestDbContextFactory.CreateSqliteWithTenant(TenantA);
        await using var context = database.CreateContext();
        var repository = new SleepSessionRepository(new TestNocturneDbContextFactory(context), time: TimeProvider.System);
        var existing = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            originalId: "fitbit-abc-123");

        existing.Stages =
        [
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = existing.Id,
                StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                Stage = "Light",
                Ordinal = 0,
            },
        ];

        context.SleepSessions.Add(existing);
        await context.SaveChangesAsync();

        var incoming = new SleepSession
        {
            Id = existing.Id.ToString(),
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
            TotalSleepMs = 25_200_000,
            OriginalId = "fitbit-different-999",
            Stages =
            [
                new SleepStageInterval
                {
                    StartTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                    EndTime = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                    Stage = SleepStageType.Deep,
                    Ordinal = 0,
                },
            ],
        };

        var result = await repository.UpsertSessionAsync(incoming);

        result.Id.Should().Be(existing.Id.ToString());
        result.Stages.Should().ContainSingle().Which.Stage.Should().Be(SleepStageType.Deep);

        var count = await repository.CountSessionsAsync();
        count.Should().Be(1);

        var persisted = await repository.GetSessionByIdAsync(existing.Id);
        persisted!.Stages.Should().ContainSingle().Which.Stage.Should().Be(SleepStageType.Deep);
    }

    [Fact]
    public async Task UpsertSessionAsync_naming_a_stored_session_by_id_keeps_the_source_record_it_was_stored_under()
    {
        var night = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc);
        var existing = CreateEntity(TenantA, night, night.AddHours(8), originalId: "fitbit-abc-123");
        await SeedAsync(existing);

        var result = await _repository.UpsertSessionAsync(new SleepSession
        {
            Id = existing.Id.ToString(),
            StartTime = night,
            EndTime = night.AddHours(9),
            Source = SleepSource.Oura,
            OriginalId = "oura-999",
        });

        (result.Source, result.OriginalId, result.EndTime).Should().Be((SleepSource.Fitbit, "fitbit-abc-123", night.AddHours(9)));
        (await _repository.GetSessionBySourceRecordAsync(SleepSource.Fitbit, "fitbit-abc-123"))!.Id.Should().Be(existing.Id.ToString());
    }

    [Fact]
    public async Task UpsertSessionAsync_naming_a_session_the_system_swept_stores_the_source_record_it_was_sent_with()
    {
        var night = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc);
        var swept = CreateEntity(TenantA, night, night.AddHours(8), originalId: "fitbit-abc-123");
        swept.DeletedAt = night.AddDays(1);
        await SeedAsync(swept);

        var result = await _repository.UpsertSessionAsync(new SleepSession
        {
            Id = swept.Id.ToString(),
            StartTime = night,
            EndTime = night.AddHours(8),
            Source = SleepSource.Oura,
            OriginalId = "oura-999",
        });

        (result.Source, result.OriginalId).Should().Be((SleepSource.Oura, "oura-999"));
    }

    /// <summary>An upsert replaces the row, and what write-back sent of a live session stays with it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertSessionAsync_keeps_what_write_back_sent_of_a_live_session_only(bool swept)
    {
        var night = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc);
        var existing = CreateEntity(TenantA, night, night.AddHours(8), originalId: "fitbit-abc-123");
        existing.WriteBackSentFingerprint = "sent";
        if (swept)
            existing.DeletedAt = night.AddDays(1);
        await SeedAsync(existing);

        await _repository.UpsertSessionAsync(new SleepSession
        {
            Id = existing.Id.ToString(),
            StartTime = night,
            EndTime = night.AddHours(9),
            Source = SleepSource.Fitbit,
            OriginalId = "fitbit-abc-123",
        });

        var stored = await _context.SleepSessions.AsNoTracking().IgnoreQueryFilters().SingleAsync(s => s.DeletedAt == null);
        stored.WriteBackSentFingerprint.Should().Be(swept ? null : "sent");
    }

    [Fact]
    public async Task UpsertSessionAsync_naming_a_session_stored_with_no_source_claims_it()
    {
        var night = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc);
        var existing = CreateEntity(TenantA, night, night.AddHours(8), source: "", originalId: "old");
        await SeedAsync(existing);

        var result = await _repository.UpsertSessionAsync(new SleepSession
        {
            Id = existing.Id.ToString(),
            StartTime = night,
            EndTime = night.AddHours(8),
            Source = SleepSource.Oura,
            OriginalId = "oura-999",
        });

        (result.Source, result.OriginalId).Should().Be((SleepSource.Oura, "oura-999"));
    }

    [Fact]
    public async Task UpsertSessionAsync_keeps_primary_key_stable_across_original_id_resync()
    {
        var session1 = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
            OriginalId = "fitbit-abc-123",
        };

        var first = await _repository.UpsertSessionAsync(session1);

        var session2 = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 30, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 30_600_000,
            OriginalId = "fitbit-abc-123",
        };

        var second = await _repository.UpsertSessionAsync(session2);

        second.Id.Should().Be(first.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_preserves_identity_and_creation_time_and_replaces_children(bool updateById)
    {
        using var database = TestDbContextFactory.CreateSqliteWithTenant(TenantA);
        await using var context = database.CreateContext();
        var repository = new SleepSessionRepository(new TestNocturneDbContextFactory(context), time: TimeProvider.System);
        var original = Session("sleep-replacement");
        original.CreatedAt = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        original.Stages = [new SleepStageInterval
        {
            StartTime = original.StartTime, EndTime = original.EndTime, Stage = SleepStageType.Light,
        }];
        original.BiometricSamples = [new SleepBiometricSample
        {
            Timestamp = original.StartTime, HeartRate = 60,
        }];
        var created = await repository.UpsertSessionAsync(original);
        context.ChangeTracker.Clear();

        var replacement = Session("sleep-replacement");
        replacement.CreatedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        replacement.Stages = [new SleepStageInterval
        {
            StartTime = replacement.StartTime, EndTime = replacement.EndTime, Stage = SleepStageType.Deep,
        }];
        replacement.BiometricSamples = [new SleepBiometricSample
        {
            Timestamp = replacement.StartTime, HeartRate = 55,
        }];
        var updated = updateById
            ? await repository.UpdateSessionAsync(Guid.Parse(created.Id!), replacement)
            : await repository.UpsertSessionAsync(replacement);

        updated!.Id.Should().Be(created.Id);
        updated.CreatedAt.Should().Be(created.CreatedAt);
        context.ChangeTracker.Clear();
        var stored = await repository.GetSessionByIdAsync(Guid.Parse(created.Id!));
        stored!.CreatedAt.Should().Be(created.CreatedAt);
        stored.Stages.Should().ContainSingle().Which.Stage.Should().Be(SleepStageType.Deep);
        stored.BiometricSamples.Should().ContainSingle().Which.HeartRate.Should().Be(55);
        (await repository.CountSessionsAsync()).Should().Be(1);
        (await context.SleepStages.CountAsync()).Should().Be(1);
        (await context.SleepBiometricSamples.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_stage_that_is_outside_its_session_or_ends_before_it_starts_is_stored_as_sent_and_can_be_corrected()
    {
        using var database = TestDbContextFactory.CreateSqliteWithTenant(TenantA);
        await using var context = database.CreateContext();
        var repository = new SleepSessionRepository(new TestNocturneDbContextFactory(context), time: TimeProvider.System);
        var sent = Session("sleep-odd-stages");
        var (start, end) = (sent.StartTime, sent.EndTime);
        sent.Stages =
        [
            new SleepStageInterval { StartTime = start.AddMinutes(-10), EndTime = start.AddMinutes(30), Ordinal = 0 },
            new SleepStageInterval { StartTime = start.AddMinutes(60), EndTime = start.AddMinutes(30), Ordinal = 1 },
        ];

        var id = Guid.Parse((await repository.UpsertSessionAsync(sent)).Id!);
        context.ChangeTracker.Clear();

        (await repository.GetSessionByIdAsync(id))!.Stages!.Select(s => (s.StartTime, s.EndTime)).Should().Equal(
            (start.AddMinutes(-10), start.AddMinutes(30)),
            (start.AddMinutes(60), start.AddMinutes(30)));

        var corrected = Session("sleep-odd-stages");
        corrected.Stages = [new SleepStageInterval { StartTime = start, EndTime = end }];
        await repository.UpdateSessionAsync(id, corrected);
        context.ChangeTracker.Clear();

        (await repository.GetSessionByIdAsync(id))!.Stages!.Select(s => (s.StartTime, s.EndTime)).Should().Equal((start, end));
    }

    // --- UpdateSessionAsync ---

    [Fact]
    public async Task UpdateSessionAsync_returns_updated_values()
    {
        var entity = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            source: "Fitbit");

        entity.SleepScore = 75;

        await SeedAsync(entity);

        var updated = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 21, 30, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 7, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 34_200_000,
            TotalSleepMs = 30_000_000,
            SleepScore = 90,
        };

        var result = await _repository.UpdateSessionAsync(entity.Id, updated);

        AnnouncedSessionCounts.Should().Equal(1);
        result.Should().NotBeNull();
        result!.Id.Should().Be(entity.Id.ToString());
        result.SleepScore.Should().Be(90);
        result.StartTime.Should().Be(new DateTime(2026, 1, 1, 21, 30, 0, DateTimeKind.Utc));
        result.EndTime.Should().Be(new DateTime(2026, 1, 2, 7, 0, 0, DateTimeKind.Utc));

        var count = await _repository.CountSessionsAsync();
        count.Should().Be(1);
    }

    [Fact]
    public async Task UpdateSessionAsync_returns_null_when_not_found()
    {
        var session = new SleepSession
        {
            StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Auto,
            Source = SleepSource.Fitbit,
            DurationMs = 28_800_000,
        };

        var result = await _repository.UpdateSessionAsync(Guid.CreateVersion7(), session);

        result.Should().BeNull();
        AnnouncedSessionCounts.Should().BeEmpty();
    }

    // --- DeleteSessionAsync ---

    [Fact]
    public async Task DeleteSessionAsync_returns_false_when_not_found()
    {
        var result = await _repository.DeleteSessionAsync(Guid.CreateVersion7());

        result.Should().BeFalse();
        AnnouncedSessionCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteSessionAsync_soft_deletes_session_and_keeps_children()
    {
        var entity = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc));

        entity.Stages =
        [
            new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantA,
                SleepSessionId = entity.Id,
                StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc),
                Stage = "Light",
                Ordinal = 0,
            },
        ];

        await SeedAsync(entity);

        var result = await _repository.DeleteSessionAsync(entity.Id);

        result.Should().BeTrue();
        AnnouncedSessionCounts.Should().Equal([0], "the delete is saved before it is announced");

        var count = await _repository.CountSessionsAsync();
        count.Should().Be(0);
        (await _repository.GetSessionByIdAsync(entity.Id)).Should().BeNull();
        _context.ChangeTracker.Clear();
        var tombstone = _context.SleepSessions.IgnoreQueryFilters().Single(s => s.Id == entity.Id);
        tombstone.DeletedAt.Should().NotBeNull();
        _context.SleepStages.IgnoreQueryFilters().Count(s => s.SleepSessionId == entity.Id).Should().Be(1);
    }

    [Fact]
    public async Task UpsertSessionAsync_refuses_a_session_the_user_deleted()
    {
        var deleted = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            originalId: "fitbit-deleted");
        deleted.DeletedAt = DateTime.UtcNow;
        await SeedAsync(deleted);
        _context.Entry(deleted).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var upsert = () => _repository.UpsertSessionAsync(Session("fitbit-deleted"));

        await upsert.Should().ThrowAsync<RecreationBlockedException>();
        (await _repository.CountSessionsAsync()).Should().Be(0);
        _context.ChangeTracker.Clear();
        _context.SleepSessions.IgnoreQueryFilters().Where(s => s.OriginalId == "fitbit-deleted")
            .Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task UpsertSessionAsync_replaces_a_session_the_system_swept()
    {
        var swept = CreateEntity(TenantA,
            new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
            originalId: "fitbit-swept");
        swept.DeletedAt = DateTime.UtcNow;
        await SeedAsync(swept);
        _context.ChangeTracker.Clear();

        await _repository.UpsertSessionAsync(Session("fitbit-swept"));

        (await _repository.CountSessionsAsync()).Should().Be(1);
        _context.ChangeTracker.Clear();
        _context.SleepSessions.IgnoreQueryFilters().Where(s => s.OriginalId == "fitbit-swept")
            .Should().ContainSingle("the unique (tenant, source, original_id) index counts the swept row too")
            .Which.DeletedAt.Should().BeNull();
    }

    private IReadOnlyList<int> AnnouncedSessionCounts => _changes.ReadsAtEachPublishOf(typeof(SleepSession));

    private string SleepSessionsTable => _context.Model.FindEntityType(typeof(SleepSessionEntity))!.GetTableName()!;

    private async Task BlockAsync(string table, string kind, string key, SleepSource source = SleepSource.Fitbit)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantA,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DataSource = source.ToString(),
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task UpsertSessionAsync_refuses_a_session_whose_erased_original_id_is_blocked()
    {
        await BlockAsync(SleepSessionsTable, RecreationBlockKind.OriginalId, "fitbit-erased");

        var upsert = () => _repository.UpsertSessionAsync(Session("fitbit-erased"));

        await upsert.Should().ThrowAsync<RecreationBlockedException>();
        (await _repository.CountSessionsAsync()).Should().Be(0);
        AnnouncedSessionCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task UpsertSessionAsync_refuses_a_session_whose_erased_id_is_blocked()
    {
        var id = Guid.CreateVersion7();
        await BlockAsync(SleepSessionsTable, RecreationBlockKind.Id, id.ToString());
        var session = Session("fitbit-new");
        session.Id = id.ToString();

        var upsert = () => _repository.UpsertSessionAsync(session);

        await upsert.Should().ThrowAsync<RecreationBlockedException>();
    }

    [Fact]
    public async Task UpsertSessionAsync_ignores_a_block_of_another_source()
    {
        await BlockAsync(SleepSessionsTable, RecreationBlockKind.OriginalId, "shared-id", SleepSource.Oura);

        await _repository.UpsertSessionAsync(Session("shared-id"));

        (await _repository.CountSessionsAsync()).Should().Be(1, "a session is its source's record, as its unique index reads it");
    }

    [Fact]
    public async Task UpsertSessionAsync_ignores_a_block_of_another_table()
    {
        await BlockAsync("notes", RecreationBlockKind.OriginalId, "fitbit-free");

        await _repository.UpsertSessionAsync(Session("fitbit-free"));

        (await _repository.CountSessionsAsync()).Should().Be(1);
    }

    private static SleepSession Session(string originalId) => new()
    {
        StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
        EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
        Type = SleepSessionType.Overnight,
        DetectionMethod = SleepDetectionMethod.Auto,
        Source = SleepSource.Fitbit,
        DurationMs = 28_800_000,
        TotalSleepMs = 25_200_000,
        OriginalId = originalId,
    };
}
