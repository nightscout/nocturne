using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Events;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Each tracker write announces its record type once its change is committed, and a write that
/// changes nothing announces nothing: the announcement is what evaluates the rules that read trackers at once.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class TrackerRepositoryAnnouncementTests : IDisposable
{
    private const string CompletedBy = "treatment-1";

    private static readonly DateTime Started = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SuppressibleSaves _saves = new();
    private readonly SqliteTestDatabase _db;
    private readonly Guid _definition;
    private readonly Guid _emptyDefinition;
    private readonly Guid _run;

    public TrackerRepositoryAnnouncementTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "a", _saves);
        _definition = AddDefinition("site");
        _emptyDefinition = AddDefinition("empty");
        _run = Guid.CreateVersion7();
        using var db = _db.CreateContext();
        db.TrackerInstances.Add(new TrackerInstanceEntity
        {
            Id = _run,
            TenantId = _tenant,
            DefinitionId = _definition,
            StartedAt = Started,
            CompletedAt = Started.AddDays(3),
            CompleteTreatmentId = CompletedBy,
        });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> Writes =>
        ["create definition", "update definition", "delete definition", "reopen run", "correct run", "delete run", "purge runs"];

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWriteAnnouncesItsTypeOnceItsChangeIsCommitted(string write)
    {
        var (type, read, act, committed) = write switch
        {
            "create definition" => (typeof(TrackerDefinition), Definitions("created"),
                (Func<TrackerRepository, Task>)(r => r.CreateDefinitionAsync(Definition(Guid.Empty, "created"))), 1),
            "update definition" => (typeof(TrackerDefinition), Definitions("renamed"),
                r => r.UpdateDefinitionAsync(Definition(_definition, "renamed")), 1),
            "delete definition" => (typeof(TrackerDefinition), Definitions("empty"),
                r => Deleted(r.DeleteDefinitionAsync(_emptyDefinition)), 0),
            "reopen run" => (typeof(TrackerInstance), Count(db => db.TrackerInstances.Where(i => i.CompletedAt == null)),
                r => r.ReopenCompletedByAsync(_definition, [CompletedBy]), 1),
            "correct run" => (typeof(TrackerInstance), Count(db => db.TrackerInstances.Where(i => i.DefinitionId == _emptyDefinition)),
                r => r.CorrectInstanceAsync(_run, _definition, Started.AddDays(3), _emptyDefinition, null, null), 1),
            "delete run" => (typeof(TrackerInstance), Count(db => db.TrackerInstances),
                r => Deleted(r.DeleteInstanceAsync(_run)), 0),
            "purge runs" => (typeof(TrackerInstance), Count(db => db.TrackerInstances),
                r => r.PurgeInstancesAsync(_definition), 0),
            _ => throw new ArgumentOutOfRangeException(nameof(write)),
        };
        var changes = new ReadAtPublishRecordChanges<int>(read);

        await act(Repository(changes));

        changes.ReadsAtEachPublishOf(type).Should().Equal(committed);
    }

    public static TheoryData<string> NoOps =>
    [
        "update an unknown definition",
        "delete an unknown definition",
        "delete a definition the save leaves",
        "reopen with no ids",
        "reopen with ids no run ended with",
        "correct an unknown run",
        "correct a run completed since it was read",
        "correct a run to what it is",
        "delete an unknown run",
        "delete a run the save leaves",
        "purge a definition with no runs",
    ];

    [Theory]
    [MemberData(nameof(NoOps))]
    public async Task AWriteThatChangesNothingAnnouncesNothing(string write)
    {
        Func<TrackerRepository, Task> act = write switch
        {
            "update an unknown definition" => r => r.UpdateDefinitionAsync(Definition(Guid.CreateVersion7(), "unknown")),
            "delete an unknown definition" => r => r.DeleteDefinitionAsync(Guid.CreateVersion7()),
            "delete a definition the save leaves" => r => Suppressed(() => r.DeleteDefinitionAsync(_emptyDefinition)),
            "reopen with no ids" => r => r.ReopenCompletedByAsync(_definition, []),
            "reopen with ids no run ended with" => r => r.ReopenCompletedByAsync(_definition, ["treatment-2"]),
            "correct an unknown run" => r => r.CorrectInstanceAsync(Guid.CreateVersion7(), _definition, null, _emptyDefinition, "a", null),
            "correct a run completed since it was read" => r => r.CorrectInstanceAsync(_run, _definition, null, _emptyDefinition, "a", null),
            "correct a run to what it is" => r => r.CorrectInstanceAsync(_run, _definition, Started.AddDays(3), _definition, null, null),
            "delete an unknown run" => r => r.DeleteInstanceAsync(Guid.CreateVersion7()),
            "delete a run the save leaves" => r => Suppressed(() => r.DeleteInstanceAsync(_run)),
            "purge a definition with no runs" => r => r.PurgeInstancesAsync(_emptyDefinition),
            _ => throw new ArgumentOutOfRangeException(nameof(write)),
        };
        var changes = new RecordingRecordChanges();

        await act(Repository(changes));

        changes.Batches.Should().BeEmpty();
    }

    private TrackerRepository Repository(IRecordChangePublisher changes) =>
        new(_db.ContextFactory.AsNocturneFactory(), changes: changes, timeProvider: TimeProvider.System);

    private Guid AddDefinition(string name)
    {
        using var db = _db.CreateContext();
        var row = new TrackerDefinitionEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, Name = name };
        db.TrackerDefinitions.Add(row);
        db.SaveChanges();
        return row.Id;
    }

    private static TrackerDefinition Definition(Guid id, string name) =>
        TrackerMapper.ToDomain(new TrackerDefinitionEntity { Id = id, Name = name });

    private Func<Task<int>> Definitions(string name) => Count(db => db.TrackerDefinitions.Where(d => d.Name == name));

    private Func<Task<int>> Count<T>(Func<NocturneDbContext, IQueryable<T>> rows) => async () =>
    {
        await using var db = _db.CreateContext();
        return await rows(db).CountAsync();
    };

    private static async Task Deleted(Task<bool> delete) => (await delete).Should().BeTrue();

    private async Task Suppressed(Func<Task<bool>> write)
    {
        _saves.Suppress = true;
        (await write()).Should().BeFalse();
    }

    private sealed class SuppressibleSaves : SaveChangesInterceptor
    {
        public bool Suppress { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Suppress ? InterceptionResult<int>.SuppressWithResult(0) : result);
    }
}
