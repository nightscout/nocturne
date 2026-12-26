using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>Runs the pass over edits that the audit log recorded as a build without the marks wrote them.</summary>
[Trait("Category", "Integration")]
public class MarkEarlierEditsOfNotesAndBasalInjectionsTests(MarkEarlierEditsOfNotesAndBasalInjectionsTests.Database database)
    : IClassFixture<MarkEarlierEditsOfNotesAndBasalInjectionsTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("mark_earlier_edits");

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Tresiba = Guid.CreateVersion7();
    private static readonly Guid Lantus = Guid.CreateVersion7();

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"marks-{_tenant:N}", "Marks");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [new MutationAuditInterceptor()], _ => { });

    private static NoteEntity Note(string source = DataSources.NocturneRemoteConnector) => NoteMapper.ToEntity(new Note
    {
        Timestamp = Noon,
        DataSource = source,
        LegacyId = $"{Guid.NewGuid():N}",
        Text = "ran",
        EventType = null,
    });

    private static BasalInjectionEntity Injection() => BasalInjectionMapper.ToEntity(new BasalInjection
    {
        Timestamp = Noon,
        DataSource = DataSources.NocturneRemoteConnector,
        LegacyId = $"{Guid.NewGuid():N}",
        Units = 20,
        InsulinContext = Insulin(Tresiba, 42),
    });

    private static TreatmentInsulinContext Insulin(Guid id, double dia) => new() { PatientInsulinId = id, InsulinName = "x", Dia = dia, Peak = 75 };

    /// <summary>Stores <paramref name="row"/>, saves <paramref name="edit"/> of it as <paramref name="actor"/>, and then what a sync writes.</summary>
    private async Task EditAsync<T>(T row, TestAuditActor actor, Action<T> edit, Action<T>? sync = null) where T : class
    {
        await using var db = Context();
        db.Add(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
        edit(row);
        await db.ActingAs(actor).SaveChangesAsync();
        sync?.Invoke(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
    }

    private static TestAuditActor Person() => new() { SubjectId = Guid.NewGuid(), AuthType = "SessionCookie", TokenId = Guid.NewGuid() };

    private async Task MarkAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(MarkEarlierEditsOfNotesAndBasalInjections.MarkSql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> MarksAsync<T>(Guid id) where T : class, IPersonEditedEntity, IIdentified
    {
        await using var db = Context();
        return (await db.Set<T>().AsNoTracking().SingleAsync(e => e.Id == id)).EditedFields is { } fields ? string.Join(',', fields) : null;
    }

    [Fact]
    public async Task A_field_that_still_holds_what_a_person_gave_it_is_marked()
    {
        NoteEntity moved = Note(), changed = Note(), overwritten = Note(), cleared = Note(), twice = Note();
        await EditAsync(moved, Person(), n => n.Timestamp = Noon.AddHours(3));
        await EditAsync(changed, Person(), n => (n.Text, n.EventType, n.IsAnnouncement) = ("swam", "Question", true), n => n.Device = "phone");
        await EditAsync(overwritten, Person(), n => (n.Timestamp, n.Text) = (Noon.AddHours(3), "swam"), n => n.Timestamp = Noon);
        await EditAsync(cleared, Person(), n => n.EventType = "");
        await EditAsync(twice, Person(), n => n.Text = "swam", n => n.Text = "ran 5 km");

        await MarkAsync();
        await MarkAsync();

        (await MarksAsync<NoteEntity>(moved.Id)).Should().Be("Timestamp");
        (await MarksAsync<NoteEntity>(changed.Id)).Should().Be("EventType,IsAnnouncement,Text");
        (await MarksAsync<NoteEntity>(overwritten.Id)).Should().Be("Text");
        (await MarksAsync<NoteEntity>(cleared.Id)).Should().BeNull();
        (await MarksAsync<NoteEntity>(twice.Id)).Should().BeNull();
    }

    [Fact]
    public async Task An_injection_is_marked_with_its_amount_and_with_another_insulin_only()
    {
        BasalInjectionEntity amount = Injection(), insulin = Injection();
        await EditAsync(amount, Person(), i => (i.Units, i.Notes, i.InsulinContextJson) = (18, "right", JsonOf(Insulin(Tresiba, 40))));
        await EditAsync(insulin, Person(), i => (i.Timestamp, i.InsulinContextJson) = (Noon.AddHours(3), JsonOf(Insulin(Lantus, 24))));

        await MarkAsync();

        (await MarksAsync<BasalInjectionEntity>(amount.Id)).Should().Be("Notes,Units");
        (await MarksAsync<BasalInjectionEntity>(insulin.Id)).Should().Be("InsulinContext,Timestamp");
    }

    [Fact]
    public async Task An_uploaders_change_and_a_record_of_no_connector_are_not_marked()
    {
        NoteEntity uploaded = Note(), own = Note("nocturne");
        await EditAsync(uploaded, new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "ApiKey" }, n => n.Text = "swam");
        await EditAsync(own, Person(), n => n.Text = "swam");

        await MarkAsync();

        (await MarksAsync<NoteEntity>(uploaded.Id)).Should().BeNull();
        (await MarksAsync<NoteEntity>(own.Id)).Should().BeNull();
    }

    private static string JsonOf(TreatmentInsulinContext context) => System.Text.Json.JsonSerializer.Serialize(context);
}
