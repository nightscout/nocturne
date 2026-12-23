using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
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
}
