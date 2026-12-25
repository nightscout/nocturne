using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// On PostgreSQL under the runtime role: a person's completion of a run, and a run undone or reopened, are in the
/// audit log, the system's are not, and each keeps its check in the statement that writes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TrackerRunAuditPostgresTests(TrackerRunAuditPostgresTests.Database database)
    : IClassFixture<TrackerRunAuditPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("tracker_run_audit");

    private static readonly DateTime Now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _person = Guid.NewGuid();
    private readonly Guid _definition = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"run-audit-{_tenant:N}", "tracker-run-audit-test");
        }
        await using var db = Context(system: true);
        db.TrackerDefinitions.Add(new TrackerDefinitionEntity
        {
            Id = _definition,
            TenantId = _tenant,
            Name = "Sensor",
            Mode = TrackerMode.Duration,
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context(bool system = false, params IInterceptor[] interceptors) =>
        TestContexts.Context(
                database.AppConnectionString, _tenant, [new MutationAuditInterceptor(), .. interceptors], TestContexts.Retrying)
            .ActingAs(new TestAuditActor { SubjectId = system ? null : _person, IsSystem = system });

    private TrackerRepository Trackers(bool system = false, params IInterceptor[] interceptors) =>
        new(new SuppliedContextFactory(() => Context(system, interceptors)), TimeProvider.System);

    private async Task<Guid> SeedRunAsync(string? startedBy = null, string? endedBy = null, int daysAgo = 9)
    {
        await using var db = Context(system: true);
        var run = new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DefinitionId = _definition,
            StartedAt = Now.AddDays(-daysAgo),
            StartNotes = "left arm",
            StartTreatmentId = startedBy,
            CompletedAt = endedBy is null ? null : Now.AddDays(-daysAgo + 1),
            CompletionReason = endedBy is null ? null : CompletionReason.Expired,
            CompletionNotes = endedBy is null ? null : "ended",
            CompleteTreatmentId = endedBy,
        };
        db.TrackerInstances.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<List<(string Action, JsonElement Changes)>> AuditOfAsync(Guid run)
    {
        await using var db = Context(system: true);
        var rows = await db.MutationAuditLog.AsNoTracking().Where(a => a.EntityId == run).OrderBy(a => a.CreatedAt).ToListAsync();
        rows.Should().OnlyContain(a => a.EntityType == "TrackerInstance" && a.ActorSubjectId == _person);
        return [.. rows.Select(a => (a.Action, JsonSerializer.Deserialize<JsonElement>(a.ChangesJson!)))];
    }

    private async Task<TrackerInstanceEntity?> StoredAsync(Guid run)
    {
        await using var db = Context(system: true);
        return await db.TrackerInstances.AsNoTracking().SingleOrDefaultAsync(i => i.Id == run);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_completion_is_audited_once_when_a_person_makes_it(bool system)
    {
        var run = await SeedRunAsync();

        var completed = await Trackers(system).CompleteInstanceAsync(
            run, CompletionReason.Failed, "fell off", "treatment", Now.AddTicks(3));

        completed!.CompletedAt.Should().Be(Now);
        completed.CompletionReason.Should().Be(CompletionReason.Failed);
        completed.CompletionNotes.Should().Be("fell off");
        completed.CompleteTreatmentId.Should().Be("treatment");
        var audit = await AuditOfAsync(run);
        if (system)
        {
            audit.Should().BeEmpty();
            return;
        }

        var (action, changes) = audit.Should().ContainSingle().Subject;
        action.Should().Be("update");
        changes.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "CompletedAt", "CompletionReason", "CompletionNotes", "CompleteTreatmentId");
        changes.GetProperty("CompletedAt").GetProperty("old").ValueKind.Should().Be(JsonValueKind.Null);
        changes.GetProperty("CompletedAt").GetProperty("new").GetDateTime().Should().Be(Now);
        changes.GetProperty("CompletionNotes").GetProperty("new").GetString().Should().Be("[redacted]");
    }

    [Fact]
    public async Task A_run_started_and_replaced_in_one_unit_is_audited_as_both()
    {
        var first = await Trackers().ExecuteUnderDefinitionLockAsync(
            _definition,
            async (tx, ct) =>
            {
                var run = await tx.StartInstanceAsync(_definition, "owner", startedAt: Now.AddDays(-1), cancellationToken: ct);
                await tx.CompleteInstanceAsync(run.Id, CompletionReason.Completed, completedAt: Now, cancellationToken: ct);
                await tx.StartInstanceAsync(_definition, "owner", startedAt: Now, cancellationToken: ct);
                return run.Id;
            },
            standsWithoutCheck: _ => false);

        (await StoredAsync(first))!.CompletedAt.Should().Be(Now);
        await using var db = Context(system: true);
        (await db.MutationAuditLog.Where(a => a.EntityId == first).Select(a => a.Action).ToListAsync())
            .Should().BeEquivalentTo("create", "update");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_undone_start_audits_the_run_it_deletes_and_the_one_it_reopens(bool system)
    {
        var replaced = await SeedRunAsync(endedBy: "event");
        var undone = await SeedRunAsync(startedBy: "event", daysAgo: 8);

        var revert = await Trackers(system).ExecuteUnderDefinitionLockAsync(
            _definition, (tx, ct) => tx.RevertStartAsync(_definition, "event", cancellationToken: ct), attempt => attempt is null);

        revert!.Removed.Id.Should().Be(undone);
        revert.Reopened.Should().ContainSingle().Which.CompletedAt.Should().BeNull();
        (await StoredAsync(undone)).Should().BeNull();
        await ReopenedAsync(replaced);
        if (system)
        {
            (await AuditOfAsync(undone)).Should().BeEmpty();
            (await AuditOfAsync(replaced)).Should().BeEmpty();
            return;
        }

        var (action, snapshot) = (await AuditOfAsync(undone)).Should().ContainSingle().Subject;
        action.Should().Be("delete");
        snapshot.GetProperty("StartTreatmentId").GetString().Should().Be("event");
        snapshot.GetProperty("StartNotes").GetString().Should().Be("[redacted]");
        AuditedAsReopened((await AuditOfAsync(replaced)).Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task An_undone_end_audits_the_run_it_reopens()
    {
        var run = await SeedRunAsync(endedBy: "end");

        (await Trackers().ReopenCompletedByAsync(_definition, ["end"])).Should().ContainSingle().Which.Id.Should().Be(run);

        await ReopenedAsync(run);
        AuditedAsReopened((await AuditOfAsync(run)).Should().ContainSingle().Subject);
    }

    private async Task ReopenedAsync(Guid run)
    {
        var stored = (await StoredAsync(run))!;
        stored.CompletedAt.Should().BeNull();
        stored.CompletionReason.Should().BeNull();
        stored.CompletionNotes.Should().BeNull();
        stored.CompleteTreatmentId.Should().BeNull();
        stored.StartNotes.Should().Be("left arm");
    }

    private static void AuditedAsReopened((string Action, JsonElement Changes) row)
    {
        row.Action.Should().Be("update");
        row.Changes.GetProperty("CompletedAt").GetProperty("old").GetDateTime().Should().Be(Now.AddDays(-8));
        row.Changes.GetProperty("CompletedAt").GetProperty("new").ValueKind.Should().Be(JsonValueKind.Null);
        row.Changes.GetProperty("CompleteTreatmentId").GetProperty("new").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>Runs <paramref name="act"/> once, before the first statement that writes a run.</summary>
    private sealed class BeforeTheWrite(Func<Task> act) : DbCommandInterceptor
    {
        private Func<Task>? _act = act;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if ((command.CommandText.Contains("UPDATE tracker_instances", StringComparison.Ordinal)
                    || command.CommandText.Contains("DELETE FROM tracker_instances", StringComparison.Ordinal))
                && Interlocked.Exchange(ref _act, null) is { } run)
                await run();
            return result;
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("undo a start")]
    [InlineData("undo an end")]
    public async Task A_write_that_comes_second_changes_and_audits_nothing(string write)
    {
        var run = write == "undo an end" ? await SeedRunAsync(endedBy: "event") : await SeedRunAsync(startedBy: "event");
        var reached = false;
        var trackers = Trackers(interceptors: new BeforeTheWrite(async () =>
        {
            reached = true;
            await using var db = Context(system: true);
            await db.TrackerInstances.Where(i => i.Id == run).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CompletedAt, Now).SetProperty(i => i.CompletionNotes, "theirs"));
        }));

        switch (write)
        {
            case "complete":
                (await trackers.CompleteInstanceAsync(run, CompletionReason.Failed)).Should().BeNull();
                break;
            case "undo a start":
                (await trackers.RevertStartAsync(_definition, "event")).Should().BeNull();
                break;
            default:
                (await trackers.ReopenCompletedByAsync(_definition, ["event"])).Should().BeEmpty();
                break;
        }

        reached.Should().BeTrue();
        var stored = (await StoredAsync(run))!;
        stored.CompletedAt.Should().Be(Now);
        stored.CompletionNotes.Should().Be("theirs");
        (await AuditOfAsync(run)).Should().BeEmpty();
    }
}
