using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>What the chart and the notes page read of the notes, and who a note says wrote it, on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public class NoteRepositoryPostgresTests(NoteRepositoryPostgresTests.Database database)
    : IClassFixture<NoteRepositoryPostgresTests.Database>, IAsyncLifetime
{
    private static readonly DateTime At = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Anna = Guid.NewGuid();
    private static readonly Guid Ben = Guid.NewGuid();

    private readonly Guid _tenant = Guid.NewGuid();

    public sealed class Database() : MigratedDatabase("note_repository");

    private static TestAuditActor SignedIn(Guid member) => new() { SubjectId = member, AuthType = nameof(AuthType.SessionCookie) };

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"note-{_tenant:N}", "note-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context(IAuditContext? actor = null, Guid? tenant = null) =>
        TestContexts.Context(database.AppConnectionString, tenant ?? _tenant).ActingAs(actor);

    private NoteRepository Repository(IAuditContext? actor = null, Guid? tenant = null) =>
        new(
            new SuppliedContextFactory(() => Context(actor, tenant)), Mock.Of<IDuplicateLinker>(),
            actor ?? new TestAuditActor(), NullLogger<NoteRepository>.Instance);

    private async Task<T> AddAsync<T>(T row, int minutes = 0) where T : V4TimeSeriesEntityBase
    {
        await using var db = Context();
        row.TenantId = _tenant;
        row.Id = Guid.CreateVersion7();
        row.Timestamp = At.AddMinutes(minutes);
        db.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private async Task HideAsync(RecordType type, V4TimeSeriesEntityBase copy, V4TimeSeriesEntityBase shown)
    {
        await using var db = Context();
        await DuplicateGroups.LinkAsync(db, type, shown.Id, copy.Id);
    }

    private Task<NoteEntity> NoteAsync(string text, int minutes = 0, Guid? group = null, string? legacyId = null) =>
        AddAsync(new NoteEntity { Text = text, CorrelationId = group, LegacyId = legacyId }, minutes);

    private async Task<IReadOnlyDictionary<string, bool>> ChartAsync() =>
        (await Repository().GetForChartAsync(At.AddHours(-1), At.AddHours(1), 100)).ToDictionary(n => n.Note.Text, n => n.StandsAlone);

    public static TheoryData<string> Marked => ["bolus", "carbs", "injection", "check", "event", "hidden bolus"];

    [Theory]
    [MemberData(nameof(Marked))]
    public async Task A_note_in_the_group_of_a_marked_record_does_not_stand_alone(string kind)
    {
        var group = Guid.NewGuid();
        V4TimeSeriesEntityBase record = kind switch
        {
            "bolus" or "hidden bolus" => new BolusEntity { Insulin = 1 },
            "carbs" => new CarbIntakeEntity { Carbs = 45 },
            "injection" => new BasalInjectionEntity { Units = 10 },
            "check" => new BGCheckEntity { Glucose = 110 },
            _ => new DeviceEventEntity { EventType = "SiteChange" },
        };
        record.CorrelationId = group;
        await AddAsync(record);
        if (kind == "hidden bolus")
            await HideAsync(RecordType.Bolus, record, await AddAsync(new BolusEntity { Insulin = 1 }));
        await NoteAsync("pizza", group: group);
        await NoteAsync("stressed", group: Guid.NewGuid());
        await NoteAsync("tired");

        (await ChartAsync()).Should().BeEquivalentTo(
            new Dictionary<string, bool> { ["pizza"] = false, ["stressed"] = true, ["tired"] = true });
    }

    [Fact]
    public async Task A_note_uploaded_with_a_record_drawn_over_time_does_not_stand_alone()
    {
        await using (var db = Context())
        {
            db.TempBasals.Add(new TempBasalEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenant, Timestamp = At, EndTimestamp = At.AddMinutes(30),
                Rate = 1, Origin = "Manual", LegacyId = "temp",
            });
            db.StateSpans.Add(new StateSpanEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenant, StartTimestamp = At, Category = "Override", State = "Custom",
                Source = "app", LegacyId = "span",
            });
            await db.SaveChangesAsync();
        }

        await NoteAsync("on the temp basal", legacyId: "temp");
        await NoteAsync("on the override", legacyId: "span");
        await NoteAsync("on its own", legacyId: "note");

        (await ChartAsync()).Should().BeEquivalentTo(
            new Dictionary<string, bool> { ["on the temp basal"] = false, ["on the override"] = false, ["on its own"] = true });
    }

    /// <summary>The state a row is in until the legacy id backfill job reaches it.</summary>
    [Fact]
    public async Task A_record_stored_under_an_upper_case_id_is_found()
    {
        var id = Guid.NewGuid();
        await using (var db = Context())
        {
            db.TempBasals.Add(new TempBasalEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenant, Timestamp = At, EndTimestamp = At.AddMinutes(30),
                Rate = 1, Origin = "Manual", LegacyId = id.ToString(),
            });
            await db.SaveChangesAsync();
            await db.TempBasals.ExecuteUpdateAsync(s => s.SetProperty(t => t.LegacyId, id.ToString().ToUpperInvariant()));
        }

        await NoteAsync("on the temp basal", legacyId: id.ToString());

        (await ChartAsync()).Should().BeEquivalentTo(new Dictionary<string, bool> { ["on the temp basal"] = false });
    }

    [Fact]
    public async Task A_note_sent_again_with_another_group_leaves_the_dose_where_it_is()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await AddAsync(new BolusEntity { Insulin = 1, CorrelationId = first });
        Note Sent(Guid group) => new() { Timestamp = At, Text = "pizza", DataSource = "app", SyncIdentifier = "s", CorrelationId = group };
        await Repository().CreateAsync(Sent(first), WriteOrigin.Live);

        await Repository().CreateAsync(Sent(second), WriteOrigin.Live);

        await using var db = Context();
        (await db.Notes.SingleAsync()).CorrelationId.Should().Be(second);
        (await db.Boluses.SingleAsync()).CorrelationId.Should().Be(first);
    }

    [Fact]
    public async Task A_note_whose_dose_was_deleted_stands_alone()
    {
        var group = Guid.NewGuid();
        await AddAsync(new BolusEntity { Insulin = 1, CorrelationId = group, DeletedAt = At });
        await NoteAsync("pizza", group: group);

        (await ChartAsync()).Should().BeEquivalentTo(new Dictionary<string, bool> { ["pizza"] = true });
    }

    [Fact]
    public async Task The_chart_reads_the_window_and_no_note_without_a_text()
    {
        await NoteAsync("before", -61);
        await NoteAsync("start", -60);
        await NoteAsync("end", 60);
        await NoteAsync("after", 61);
        await NoteAsync("  ");

        (await Repository().GetForChartAsync(At.AddHours(-1), At.AddHours(1), 100)).Select(n => n.Note.Text)
            .Should().Equal("end", "start");
        (await Repository().GetForChartAsync(At.AddHours(-1), At.AddHours(1), 1)).Select(n => n.Note.Text)
            .Should().Equal("end");
    }

    [Theory]
    [InlineData(null, "50% of PIZZA|a_b path c:\\d|pizza at school")]
    [InlineData("  ", "50% of PIZZA|a_b path c:\\d|pizza at school")]
    [InlineData("pizza", "50% of PIZZA|pizza at school")]
    [InlineData("SCHOOL  pizza", "pizza at school")]
    [InlineData("%", "50% of PIZZA")]
    [InlineData("a_b", "a_b path c:\\d")]
    [InlineData("_", "a_b path c:\\d")]
    [InlineData("c:\\d", "a_b path c:\\d")]
    [InlineData("salad", "")]
    public async Task A_search_finds_each_word_as_it_was_typed_newest_first(string? words, string found)
    {
        await NoteAsync("pizza at school", -60 * 24 * 900);
        await NoteAsync("a_b path c:\\d", -60);
        await NoteAsync("50% of PIZZA");
        await NoteAsync("");
        await HideAsync(RecordType.Note, await NoteAsync("pizza, a copy"), await NoteAsync(""));
        await AddAsync(new NoteEntity { Text = "pizza, deleted", DeletedAt = At });
        var expected = found.Split('|', StringSplitOptions.RemoveEmptyEntries);

        (await Repository().SearchAsync(words, 10, 0)).Select(n => n.Text).Should().Equal(expected);
        (await Repository().SearchAsync(words, 1, 1)).Select(n => n.Text).Should().Equal(expected.Skip(1).Take(1));
        (await Repository().CountSearchAsync(words)).Should().Be(expected.Length);
    }

    [Fact]
    public async Task Another_tenant_finds_none_of_the_notes()
    {
        await NoteAsync("pizza");
        var other = Repository(tenant: Guid.NewGuid());

        (await other.SearchAsync(null, 10, 0)).Should().BeEmpty();
        (await other.CountSearchAsync(null)).Should().Be(0);
        (await other.GetForChartAsync(At.AddHours(-1), At.AddHours(1), 10)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_note_keeps_the_member_who_wrote_it_when_another_edits_it()
    {
        var written = await Repository(SignedIn(Anna)).CreateAsync(
            new Note { Timestamp = At, Text = "stressed", CreatedBySubjectId = Ben }, WriteOrigin.Live);
        written.CreatedBySubjectId.Should().Be(Anna);

        written.Text = "less stressed";
        written.CreatedBySubjectId = Ben;
        await Repository(SignedIn(Ben)).UpdateAsync(written.Id, written, WriteOrigin.Live);

        var stored = await Repository().GetByIdAsync(written.Id);
        stored!.Text.Should().Be("less stressed");
        stored.CreatedBySubjectId.Should().Be(Anna);
    }

    [Fact]
    public async Task A_note_from_an_app_or_a_job_names_no_member()
    {
        var app = new TestAuditActor { SubjectId = Anna, AuthType = nameof(AuthType.OAuthAccessToken), TokenId = Guid.NewGuid() };

        foreach (IAuditContext actor in new IAuditContext[] { app, SystemAuditContext.ForService("connector:test") })
        {
            var written = await Repository(actor).CreateAsync(new Note { Timestamp = At, Text = "sent" }, WriteOrigin.Live);
            written.CreatedBySubjectId.Should().BeNull();
        }
    }
}
