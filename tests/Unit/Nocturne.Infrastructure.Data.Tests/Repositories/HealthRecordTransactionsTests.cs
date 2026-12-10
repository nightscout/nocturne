using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="HealthRecordTransactions"/> over an InMemory store: the sleep sessions a unit records are
/// announced once it has committed, and not when its work fails or records nothing.
/// </summary>
public class HealthRecordTransactionsTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly DbContextOptions<NocturneDbContext> _options = new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"health_record_transactions_{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;

    private NocturneDbContext Db() => new(_options) { TenantId = Tenant };

    private static SleepSession Session() => new()
    {
        StartTime = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
        EndTime = new DateTime(2026, 1, 2, 6, 0, 0, DateTimeKind.Utc),
        Type = SleepSessionType.Overnight,
        DetectionMethod = SleepDetectionMethod.Auto,
        Source = SleepSource.Fitbit,
        DurationMs = 28_800_000,
        OriginalId = "fitbit-1",
    };

    private async Task<int> StoredSessionsAsync()
    {
        await using var db = Db();
        return await db.SleepSessions.CountAsync();
    }

    [Fact]
    public async Task ASessionTheUnitRecordsIsAnnouncedOnceItHasCommitted()
    {
        var changes = new ReadAtPublishRecordChanges<int>(StoredSessionsAsync);
        var transactions = new HealthRecordTransactions(Db().AsFactory(), TimeProvider.System, changes);

        await transactions.CommitAsync((repositories, ct) => repositories.SleepSessionRecords.UpsertSessionAsync(Session(), ct));

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().Equal(typeof(SleepSession));
        published.Read.Should().Be(1, "the session is committed before it is announced");
    }

    [Fact]
    public async Task AUnitWhoseWorkFailsAnnouncesNothing()
    {
        var changes = new RecordingRecordChanges();
        var transactions = new HealthRecordTransactions(Db().AsFactory(), TimeProvider.System, changes);

        var commit = () => transactions.CommitAsync(async (repositories, ct) =>
        {
            await repositories.SleepSessionRecords.UpsertSessionAsync(Session(), ct);
            throw new InvalidOperationException("refused");
        });

        await commit.Should().ThrowAsync<InvalidOperationException>();
        changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task AUnitThatRecordsNothingAnnouncesNothing()
    {
        var changes = new RecordingRecordChanges();
        var transactions = new HealthRecordTransactions(Db().AsFactory(), TimeProvider.System, changes);

        await transactions.CommitAsync((repositories, ct) => repositories.SleepSessionRecords.CountSessionsAsync(cancellationToken: ct));

        changes.Batches.Should().BeEmpty();
    }
}
