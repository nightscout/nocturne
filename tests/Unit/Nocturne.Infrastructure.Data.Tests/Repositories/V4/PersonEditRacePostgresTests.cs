using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A person's edit that commits after a connector's write read the row and before it saves, on PostgreSQL: the
/// connector writes again onto the edited row, which keeps the edit and takes the source's other values.
/// </summary>
[Trait("Category", "Integration")]
public class PersonEditRacePostgresTests(PersonEditRacePostgresTests.Database database)
    : IClassFixture<PersonEditRacePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("person_edit_race");

    /// <summary>The connector's actor, which lets the rival edit in the first time a write asks who writes.</summary>
    private sealed class InterruptedConnector(Func<Task> rival) : IAuditContext
    {
        private Func<Task>? _rival = rival;

        public bool Interrupted => _rival is null;

        public bool IsSystem
        {
            get
            {
                if (Interlocked.Exchange(ref _rival, null) is { } edit)
                    Task.Run(edit).GetAwaiter().GetResult();
                return true;
            }
        }

        public Guid? WriterGrantId => null;
        public Guid? SubjectId => null;
        public string? SubjectName => null;
        public string? AuthType => null;
        public string? IpAddress => null;
        public Guid? TokenId => null;
        public string? TraceId => null;
        public string? Endpoint => null;
    }

    private BolusRepository Repository(Guid tenant, IAuditContext actor) => new(
        new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [], _ => { })),
        Mock.Of<IDuplicateLinker>(), actor, NullLogger<BolusRepository>.Instance);

    private static Bolus Sent(double insulin, double programmed) => new()
    {
        Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
        DataSource = DataSources.GlookoConnector,
        SyncIdentifier = "sync-1",
        LegacyId = "legacy-1",
        Insulin = insulin,
        Programmed = programmed,
    };

    [Theory]
    [InlineData("bulk by sync key")]
    [InlineData("bulk by legacy id")]
    [InlineData("one by sync key")]
    [InlineData("by id")]
    public async Task A_sync_an_edit_overtakes_keeps_the_edit_and_writes_the_rest(string path)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"race-{tenant:N}", "person-edit-race-test");
        }

        var stored = await Repository(tenant, new TestAuditActor { IsSystem = true }).CreateAsync(Sent(4, 4), WriteOrigin.Live);
        var person = Repository(tenant, new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) });
        var connector = new InterruptedConnector(() => person.UpdateAsync(stored.Id, Sent(3, 4), WriteOrigin.Live));
        var sync = Repository(tenant, connector);

        switch (path)
        {
            case "bulk by sync key": await sync.BulkCreateAsync([Sent(5, 6)], WriteOrigin.Live); break;
            case "bulk by legacy id": await sync.BulkUpsertAsync([Sent(5, 6)], WriteOrigin.Live); break;
            case "one by sync key": await sync.UpsertAsync(Sent(5, 6), WriteOrigin.Live); break;
            default: await sync.UpdateAsync(stored.Id, Sent(5, 6), WriteOrigin.Live); break;
        }

        connector.Interrupted.Should().BeTrue();
        var row = (await person.GetByIdAsync(stored.Id))!;
        (row.Insulin, row.Programmed).Should().Be((3, 6));
        row.EditedFields.Should().Equal("Insulin");
    }

    /// <summary>
    /// The new key follows from the amount the source changed, so a row whose amount a person changes meanwhile is not
    /// taken for that bolus any more. An edit of another field stays, and the row takes the amount.
    /// </summary>
    [Theory]
    [InlineData(3, 4, 3, 4, "sync-1", "Insulin")]
    [InlineData(4, 7, 5, 7, "sync-2", "Programmed")]
    public async Task A_changed_amount_that_an_edit_overtakes_is_judged_again(
        double editedInsulin, double editedProgrammed, double insulin, double programmed, string syncKey, string edited)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"race-{tenant:N}", "person-edit-race-test");
        }

        var stored = await Repository(tenant, new TestAuditActor { IsSystem = true }).CreateAsync(Sent(4, 4), WriteOrigin.Live);
        var person = Repository(tenant, new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) });
        var connector = new InterruptedConnector(
            () => person.UpdateAsync(stored.Id, Sent(editedInsulin, editedProgrammed), WriteOrigin.Live));
        var changed = Sent(5, 6);
        changed.SyncIdentifier = "sync-2";

        await Repository(tenant, connector).ReplaceChangedAsync(
            DataSources.GlookoConnector, [new ChangedRecord<Bolus>(["sync-1"], 4, changed)], WriteOrigin.Live);

        connector.Interrupted.Should().BeTrue();
        var row = (await person.GetByIdAsync(stored.Id))!;
        (row.Insulin, row.Programmed, row.SyncIdentifier).Should().Be((insulin, programmed, syncKey));
        row.EditedFields.Should().Equal(edited);
    }

    /// <summary>Lets the rival edit in once, before the first save that writes carbs already read.</summary>
    private sealed class BeforeCarbsAreSaved(Func<Task> rival) : SaveChangesInterceptor
    {
        private Func<Task>? _rival = rival;

        public bool Interrupted => _rival is null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<CarbIntakeEntity>().Any(e => e.State == EntityState.Modified)
                && Interlocked.Exchange(ref _rival, null) is { } edit)
                await edit();
            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sync_that_moves_a_meal_keeps_an_edit_of_its_carbs_that_overtakes_it(bool batch)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"race-{tenant:N}", "person-edit-race-test");
        }

        Guid stored = Guid.CreateVersion7(), sent = Guid.CreateVersion7();
        var system = new TestAuditActor { IsSystem = true };
        CarbIntakeRepository Carbs(IAuditContext actor) => new(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [], _ => { })),
            Mock.Of<IDuplicateLinker>(), actor, NullLogger<CarbIntakeRepository>.Instance);
        Bolus Dose(Guid group)
        {
            var dose = Sent(4, 4);
            dose.CorrelationId = group;
            return dose;
        }
        CarbIntake Meal(double carbs) => new()
        {
            Timestamp = new DateTime(2026, 12, 3, 12, 1, 0, DateTimeKind.Utc),
            DataSource = DataSources.MyLifeConnector,
            LegacyId = "carbs-1",
            Carbs = carbs,
            CorrelationId = stored,
        };
        await Repository(tenant, system).CreateAsync(Dose(stored), WriteOrigin.Live);
        var meal = await Carbs(system).CreateAsync(Meal(30), WriteOrigin.Live);
        var person = Carbs(new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) });
        var rival = new BeforeCarbsAreSaved(() => person.UpdateAsync(meal.Id, Meal(45), WriteOrigin.Live));
        var sync = new BolusRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [rival], _ => { })),
            Mock.Of<IDuplicateLinker>(), system, NullLogger<BolusRepository>.Instance);

        if (batch)
            await sync.BulkCreateAsync([Dose(sent)], WriteOrigin.Live);
        else
            await sync.UpsertAsync(Dose(sent), WriteOrigin.Live);

        rival.Interrupted.Should().BeTrue();
        var row = (await person.GetByIdAsync(meal.Id))!;
        (row.Carbs, row.CorrelationId).Should().Be((45, sent));
    }

    /// <summary>As <see cref="A_sync_an_edit_overtakes_keeps_the_edit_and_writes_the_rest"/>, for carbs written by their row with a meal.</summary>
    [Fact]
    public async Task A_meal_write_an_edit_of_its_carbs_overtakes_keeps_the_edit_and_writes_the_rest()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"race-{tenant:N}", "person-edit-race-test");
        }

        CarbIntakeRepository Carbs(IAuditContext actor) => new(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [], _ => { })),
            Mock.Of<IDuplicateLinker>(), actor, NullLogger<CarbIntakeRepository>.Instance);
        static CarbIntake SentCarbs(double carbs, double fat) => new()
        {
            Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
            DataSource = DataSources.GlookoConnector,
            Carbs = carbs,
            FatGrams = fat,
        };
        var stored = await Carbs(new TestAuditActor { IsSystem = true }).CreateAsync(SentCarbs(40, 4), WriteOrigin.Live);
        var person = Carbs(new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) });
        var connector = new InterruptedConnector(() => person.UpdateAsync(stored.Id, SentCarbs(30, 4), WriteOrigin.Live));

        await Carbs(connector).UpdateMealHalvesAsync([(stored.Id, SentCarbs(50, 6))], WriteOrigin.Live);

        connector.Interrupted.Should().BeTrue();
        var row = (await person.GetByIdAsync(stored.Id))!;
        (row.Carbs, row.FatGrams).Should().Be((30, 6));
    }
}
