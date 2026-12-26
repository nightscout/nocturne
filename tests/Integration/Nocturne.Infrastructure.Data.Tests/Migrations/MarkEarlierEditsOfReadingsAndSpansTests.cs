using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>Runs the pass over edits that the audit log recorded as a build without the marks wrote them.</summary>
[Trait("Category", "Integration")]
public class MarkEarlierEditsOfReadingsAndSpansTests(MarkEarlierEditsOfReadingsAndSpansTests.Database database)
    : IClassFixture<MarkEarlierEditsOfReadingsAndSpansTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("mark_reading_edits");

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"marks-{_tenant:N}", "Marks");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [new MutationAuditInterceptor()], _ => { });

    private static SensorGlucoseEntity Reading(string source = DataSources.GlookoConnector) => SensorGlucoseMapper.ToEntity(new SensorGlucose
    {
        Timestamp = Noon,
        DataSource = source,
        LegacyId = $"{Guid.NewGuid():N}",
        Mgdl = 100,
        Direction = GlucoseDirection.Flat,
    });

    private static StateSpanEntity Ride(string source = DataSources.GlookoConnector)
    {
        var span = StateSpanMapper.ToEntity(new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = "Cycling",
            StartTimestamp = Noon,
            EndTimestamp = Noon.AddHours(1),
            Source = source,
            OriginalId = $"{Guid.NewGuid():N}",
            Metadata = new() { ["calories"] = 300, ["duration"] = 60 },
        });
        span.Id = Guid.CreateVersion7();
        return span;
    }

    /// <summary>Stores <paramref name="row"/>, saves <paramref name="edit"/> of it as <paramref name="actor"/>, and then what a sync writes.</summary>
    private async Task<Guid> EditAsync<T>(T row, TestAuditActor actor, Action<T> edit, Action<T>? sync = null) where T : class, IIdentified
    {
        await using var db = Context();
        db.Add(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
        edit(row);
        await db.ActingAs(actor).SaveChangesAsync();
        sync?.Invoke(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
        return row.Id;
    }

    private static TestAuditActor Person(string endpoint = "PUT /api/v4/state-spans/1") => new()
    {
        SubjectId = Guid.NewGuid(),
        AuthType = "SessionCookie",
        TokenId = Guid.NewGuid(),
        Endpoint = endpoint,
    };

    private async Task MarkAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(MarkEarlierEditsOfReadingsAndSpans.MarkSql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> MarksAsync<T>(Guid id) where T : class, IPersonEditedEntity, IIdentified
    {
        await using var db = Context();
        return (await db.Set<T>().AsNoTracking().SingleAsync(e => e.Id == id)).EditedFields is { } fields ? string.Join(',', fields) : null;
    }

    [Fact]
    public async Task A_field_of_a_reading_that_still_holds_what_a_person_gave_it_is_marked()
    {
        var moved = await EditAsync(Reading(), Person(), r => r.Timestamp = Noon.AddHours(3));
        var changed = await EditAsync(Reading(), Person(), r => (r.Mgdl, r.Direction, r.Noise) = (85, "SingleUp", 2), r => r.Device = "phone");
        var overwritten = await EditAsync(Reading(), Person(), r => (r.Mgdl, r.Noise) = (85, 2), r => r.Mgdl = 101);
        var leftOut = await EditAsync(Reading(), Person(), r => r.Direction = null);
        var uploaded = await EditAsync(Reading(), new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "ApiKey" }, r => r.Mgdl = 85);
        var own = await EditAsync(Reading("nocturne"), Person(), r => r.Mgdl = 85);

        await MarkAsync();
        await MarkAsync();

        (await MarksAsync<SensorGlucoseEntity>(moved)).Should().Be("Timestamp");
        (await MarksAsync<SensorGlucoseEntity>(changed)).Should().Be("Direction,Mgdl,Noise");
        (await MarksAsync<SensorGlucoseEntity>(overwritten)).Should().Be("Noise");
        foreach (var id in new[] { leftOut, uploaded, own })
            (await MarksAsync<SensorGlucoseEntity>(id)).Should().BeNull();
    }

    [Fact]
    public async Task A_field_of_a_span_that_still_holds_what_a_person_gave_it_is_marked()
    {
        var moved = await EditAsync(Ride(), Person(), s => (s.StartTimestamp, s.EndTimestamp) = (Noon.AddHours(3), Noon.AddHours(4)));
        var started = await EditAsync(Ride(), Person("PUT /api/v3/treatments/1"), s => s.StartTimestamp = Noon.AddMinutes(-15));
        var folded = await EditAsync(Ride(), Person("DELETE /api/v4/observations/device-events/1"), s => s.EndTimestamp = null);
        var suspension = Ride();
        suspension.Category = "PumpMode";
        var resumed = await EditAsync(suspension, Person("POST /api/v1/treatments"), s => s.EndTimestamp = null);
        var leftOut = await EditAsync(Ride(), Person(), s => s.MetadataJson = """{"duration":60,"enteredBy":"me"}""");
        var shortened = await EditAsync(
            Ride(), Person(), s => (s.EndTimestamp, s.MetadataJson) = (Noon.AddMinutes(30), """{"calories":300}"""));
        var opened = await EditAsync(Ride(), Person(), s => s.EndTimestamp = null);
        var changed = await EditAsync(
            Ride(), Person(), s => (s.State, s.Category, s.MetadataJson) = ("Fall", "DataExclusion", """{"reason":"fell off"}"""));
        var counted = await EditAsync(Ride(), Person(), s => s.MetadataJson = """{"calories":450,"shoes":"red","duration":60}""");
        var overwritten = await EditAsync(Ride(), Person(), s => s.State = "Running", s => s.State = "Cycling");
        var uploaded = await EditAsync(Ride(), new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "ApiKey" }, s => s.State = "Running");
        var own = await EditAsync(Ride("manual"), Person(), s => s.State = "Running");

        await MarkAsync();
        await MarkAsync();

        (await MarksAsync<StateSpanEntity>(moved)).Should().Be("EndTimestamp,Timestamp");
        (await MarksAsync<StateSpanEntity>(started)).Should().Be("Timestamp");
        (await MarksAsync<StateSpanEntity>(shortened)).Should().Be("EndTimestamp");
        (await MarksAsync<StateSpanEntity>(opened)).Should().Be("EndTimestamp");
        (await MarksAsync<StateSpanEntity>(changed)).Should().Be("Category,State");
        (await MarksAsync<StateSpanEntity>(counted)).Should().Be("Metadata/calories,Metadata/shoes");
        foreach (var id in new[] { overwritten, uploaded, own, folded, resumed, leftOut })
            (await MarksAsync<StateSpanEntity>(id)).Should().BeNull();
    }
}
