using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>The rule of <see cref="PersonEdits"/> for time spans, through every way a source writes onto a stored one.</summary>
[Trait("Category", "Integration")]
public sealed class StateSpanPersonEditsPostgresTests(StateSpanPersonEditsPostgresTests.Database database)
    : IClassFixture<StateSpanPersonEditsPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("state_span_person_edits");

    private const string Source = DataSources.GlookoConnector;
    private const string Key = "glooko_ride";
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TestAuditActor Connector = new() { IsSystem = true };

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"span-edits-{_tenant:N}", "span-edits-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static TestAuditActor Person() => new() { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) };

    private static TestAuditActor App() =>
        new() { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.DirectGrant), TokenId = Guid.NewGuid() };

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [], _ => { });

    private StateSpanRepository Spans(IAuditContext actor) => new(
        new SuppliedContextFactory(Context), Mock.Of<IDuplicateLinker>(), actor, NullLogger<StateSpanRepository>.Instance);

    private static StateSpan Ride(double start = 0, double? minutes = 60, string state = "Cycling", string source = Source) => new()
    {
        Category = StateSpanCategory.Exercise,
        State = state,
        StartTimestamp = Noon.AddHours(start),
        EndTimestamp = minutes is { } length ? Noon.AddHours(start).AddMinutes(length) : null,
        Source = source,
        OriginalId = Key,
        Metadata = new() { ["calories"] = 300, ["duration"] = minutes ?? 0 },
    };

    private async Task<StateSpanEntity> RowAsync(string key = Key)
    {
        await using var db = Context();
        return await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == key);
    }

    private async Task<StateSpanEntity> EditAsync(IAuditContext actor, Action<StateSpan> edit)
    {
        var span = (await Spans(actor).GetStateSpanByIdAsync(Key))!;
        edit(span);
        await Spans(actor).UpdateStateSpanAsync(Key, span, WriteOrigin.Live);
        return await RowAsync();
    }

    public enum Path
    {
        Span,
        Activity,
        Batch,
        Fold,
    }

    private async Task SyncAsync(Path path, StateSpan span)
    {
        switch (path)
        {
            case Path.Span: await Spans(Connector).UpsertStateSpanAsync(span, WriteOrigin.Live); break;
            case Path.Activity: await Spans(Connector).CreateActivitiesAsStateSpansAsync([span], WriteOrigin.Live); break;
            case Path.Batch: await Spans(Connector).BulkUpsertAsync([span], WriteOrigin.Live); break;
            default:
                span.Id = Key;
                await Spans(Connector).UpdateStateSpansAsync([span], WriteOrigin.Live);
                break;
        }
    }

    public static TheoryData<Path, string> Edits()
    {
        var data = new TheoryData<Path, string>();
        foreach (var path in Enum.GetValues<Path>())
            foreach (var field in new[] { "Timestamp", "EndTimestamp", "State", "Metadata/calories", "EndTimestamp,Timestamp" })
                data.Add(path, field);
        return data;
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task What_a_person_changed_stays_and_the_rest_follows_the_source(Path path, string edited)
    {
        await SyncAsync(Path.Span, Ride());
        var fields = edited.Split(',');
        var row = await EditAsync(Person(), span =>
        {
            if (fields.Contains("Timestamp"))
                span.StartTimestamp = span.StartTimestamp.AddMinutes(-20);
            if (fields.Contains("EndTimestamp"))
                span.EndTimestamp = span.EndTimestamp!.Value.AddMinutes(-15);
            if (fields.Contains("State"))
                span.State = "Running";
            if (fields.Contains("Metadata/calories"))
                span.Metadata!["calories"] = 450;
        });
        row.EditedFields.Should().Equal(fields);

        for (var i = 0; i < 2; i++)
        {
            var sent = Ride(start: 2, minutes: 90, state: "Swimming");
            (sent.Metadata!["calories"], sent.Metadata["reason"]) = (500, "race");
            await SyncAsync(path, sent);
        }

        var stored = await RowAsync();
        var start = fields.Contains("Timestamp") ? Noon.AddMinutes(-20) : Noon.AddHours(2);
        stored.StartTimestamp.Should().Be(start);
        stored.EndTimestamp.Should().Be(!fields.Contains("EndTimestamp") ? Noon.AddHours(2).AddMinutes(90)
            : fields.Contains("Timestamp") ? Noon.AddMinutes(45) : start.AddMinutes(45));
        stored.State.Should().Be(fields.Contains("State") ? "Running" : "Swimming");
        stored.MetadataJson.Should().Contain(fields.Contains("Metadata/calories") ? "450" : "500").And.Contain("race");
        stored.EditedFields.Should().Equal(fields);
    }

    /// <summary>v1 and v3 serve the uploaded length ahead of the span's own.</summary>
    [Fact]
    public async Task The_length_the_source_sent_does_not_come_back_over_the_one_a_person_set()
    {
        await SyncAsync(Path.Span, Ride());
        await EditAsync(Person(), span => span.EndTimestamp = Noon.AddMinutes(30));

        await SyncAsync(Path.Span, Ride());

        var stored = await RowAsync();
        stored.EndTimestamp.Should().Be(Noon.AddMinutes(30));
        stored.MetadataJson.Should().NotContain("duration").And.Contain("calories");
    }

    [Theory]
    [InlineData(-0.25, 0, -0.25, 2)]
    [InlineData(0.25, 0, 0.25, 2)]
    [InlineData(-0.25, -5, -0.25, 1.75)]
    public async Task A_span_of_which_a_person_set_the_start_alone_ends_where_the_source_ends_it(
        double start, double sentStart, double expectedStart, double expectedEnd)
    {
        await SyncAsync(Path.Span, Ride(minutes: null));
        (await EditAsync(Person(), span => span.StartTimestamp = Noon.AddHours(start))).EditedFields.Should().Equal("Timestamp");

        foreach (var path in Enum.GetValues<Path>())
        {
            await SyncAsync(path, Ride(start: sentStart, minutes: 120));

            var stored = await RowAsync();
            (stored.StartTimestamp, stored.EndTimestamp).Should().Be(
                (Noon.AddHours(expectedStart), Noon.AddHours(expectedEnd)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_later_edit_of_the_start_leaves_the_end_a_person_set_where_it_is(bool byPerson)
    {
        await SyncAsync(Path.Span, Ride());
        await EditAsync(Person(), span => span.EndTimestamp = Noon.AddMinutes(45));

        var row = await EditAsync(byPerson ? Person() : App(), span => span.StartTimestamp = Noon.AddMinutes(15));

        (row.StartTimestamp, row.EndTimestamp).Should().Be((Noon.AddMinutes(15), Noon.AddMinutes(45)));
        row.EditedFields.Should().Contain("EndTimestamp");
        await SyncAsync(Path.Span, Ride(start: byPerson ? 0 : 1));
        (await RowAsync()).EndTimestamp.Should().Be(byPerson ? Noon.AddMinutes(45) : Noon.AddMinutes(90));
    }

    [Fact]
    public async Task A_metadata_key_a_person_changed_does_not_follow_the_span_to_another_category()
    {
        await SyncAsync(Path.Span, Ride());
        await EditAsync(Person(), span => span.Metadata!["calories"] = 450);

        var row = await EditAsync(
            Person(), span => (span.Category, span.Metadata) = (StateSpanCategory.DataExclusion, new() { ["reason"] = "fell off" }));

        row.MetadataJson.Should().Contain("fell off").And.NotContain("calories");
        row.EditedFields.Should().Equal("Category");
    }

    /// <summary>A client that sends the metadata whole can leave out what it does not know.</summary>
    [Fact]
    public async Task A_metadata_key_an_edit_leaves_out_comes_back_with_the_source()
    {
        StateSpan Sent()
        {
            var ride = Ride();
            (ride.Metadata!["collection"], ride.Metadata["reason"]) = ("treatments", "race");
            return ride;
        }

        await SyncAsync(Path.Span, Sent());
        (await EditAsync(Person(), span => span.Metadata = new() { ["calories"] = 450, ["enteredBy"] = "me" }))
            .EditedFields.Should().Equal("Metadata/calories");

        await SyncAsync(Path.Span, Sent());

        (await RowAsync()).MetadataJson.Should().Contain("450").And.Contain("treatments").And.Contain("race");
    }

    /// <summary>A pump event a person records can end the suspension of a connector, which is the fold's work.</summary>
    [Fact]
    public async Task A_pump_mode_a_fold_writes_in_a_persons_request_is_no_edit()
    {
        StateSpan Suspension(double minutes) => new()
        {
            Category = StateSpanCategory.PumpMode,
            State = "Suspended",
            StartTimestamp = Noon,
            EndTimestamp = Noon.AddMinutes(minutes),
            Source = Source,
            OriginalId = Key,
        };
        await SyncAsync(Path.Batch, Suspension(10));

        await Spans(Person()).BulkUpsertAsync([Suspension(20)], WriteOrigin.Live);
        var span = Suspension(30);
        span.Id = Key;
        await Spans(Person()).UpdateStateSpansAsync([span], WriteOrigin.Live);

        var row = await RowAsync();
        (row.EndTimestamp, row.EditedFields).Should().Be((Noon.AddMinutes(30), null));
    }

    [Fact]
    public async Task An_edit_of_nothing_marks_nothing_and_the_source_is_followed_whole()
    {
        await SyncAsync(Path.Span, Ride());
        (await EditAsync(Person(), _ => { })).EditedFields.Should().BeNull();

        await SyncAsync(Path.Span, Ride(start: 1, minutes: 20, state: "Running"));

        var stored = await RowAsync();
        (stored.StartTimestamp, stored.EndTimestamp, stored.State).Should().Be((Noon.AddHours(1), Noon.AddMinutes(80), "Running"));
    }

    [Fact]
    public async Task A_span_a_person_moved_to_another_category_keeps_it_and_its_metadata()
    {
        await SyncAsync(Path.Span, Ride());
        (await EditAsync(Person(), span => (span.Category, span.Metadata) = (StateSpanCategory.DataExclusion, new() { ["reason"] = "fell off" })))
            .EditedFields.Should().Equal("Category");

        foreach (var path in Enum.GetValues<Path>().Except([Path.Fold]))
            await SyncAsync(path, Ride(start: 1));

        var stored = await RowAsync();
        (stored.Category, stored.StartTimestamp).Should().Be((nameof(StateSpanCategory.DataExclusion), Noon.AddHours(1)));
        stored.MetadataJson.Should().Contain("fell off");
    }

    [Fact]
    public async Task An_app_and_a_span_of_no_connector_leave_no_marks_and_an_app_takes_back_the_mark_of_what_it_changes()
    {
        await SyncAsync(Path.Span, Ride());
        (await EditAsync(App(), span => span.State = "Running")).EditedFields.Should().BeNull();
        await EditAsync(Person(), span => (span.State, span.EndTimestamp) = ("Swimming", Noon.AddMinutes(30)));
        var row = await EditAsync(App(), span => span.State = "Rowing");
        (row.State, row.EndTimestamp).Should().Be(("Rowing", Noon.AddMinutes(30)));
        row.EditedFields.Should().Equal("EndTimestamp");

        await using (var db = Context())
            await db.StateSpans.ExecuteDeleteAsync();
        await Spans(App()).UpsertStateSpanAsync(Ride(source: "manual"), WriteOrigin.Live);
        (await EditAsync(Person(), span => span.State = "Running")).EditedFields.Should().BeNull();
    }

    private static StateSpan Target(string key, double start, double minutes, string state = "Active") => new()
    {
        Category = StateSpanCategory.TemporaryTarget,
        State = state,
        StartTimestamp = Noon.AddHours(start),
        EndTimestamp = Noon.AddHours(start).AddMinutes(minutes),
        Source = Source,
        OriginalId = key,
    };

    /// <summary>The end a later span gave the row is not the person's, and stays where that span starts.</summary>
    [Fact]
    public async Task A_span_a_person_opened_that_a_later_span_ended_stays_ended_at_that_span()
    {
        await SyncAsync(Path.Span, Target(Key, 0, 60));
        (await EditAsync(Person(), span => span.EndTimestamp = null)).EditedFields.Should().Equal("EndTimestamp");
        await SyncAsync(Path.Span, Target("next", 1.5, 30));
        (await RowAsync()).EndTimestamp.Should().Be(Noon.AddMinutes(90));

        await SyncAsync(Path.Span, Target(Key, 0.25, 60));

        var stored = await RowAsync();
        (stored.StartTimestamp, stored.EndTimestamp).Should().Be((Noon.AddMinutes(15), Noon.AddMinutes(90)));
        stored.SupersededById.Should().Be((await RowAsync("next")).Id);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(3, -1)]
    public async Task A_span_a_person_moved_does_not_move_the_point_a_sync_resumes_from(int movedBy, int? earlier)
    {
        if (earlier is { } hours)
        {
            var before = Ride(start: hours);
            before.OriginalId = "before";
            await SyncAsync(Path.Span, before);
        }

        await SyncAsync(Path.Span, Ride());
        if (movedBy > 0)
            await EditAsync(Person(), span => (span.StartTimestamp, span.EndTimestamp) = (Noon.AddHours(movedBy), Noon.AddHours(movedBy + 1)));

        (await Spans(Connector).GetLatestActivityTimestampAsync(Source, Noon.AddDays(1))).Should().Be(Noon.AddHours(earlier ?? 0));
    }

    [Fact]
    public async Task With_every_span_moved_a_sync_resumes_from_the_first_of_them()
    {
        await SyncAsync(Path.Span, Ride());
        await EditAsync(Person(), span => (span.StartTimestamp, span.EndTimestamp) = (Noon.AddHours(3), Noon.AddHours(4)));

        (await Spans(Connector).GetLatestActivityTimestampAsync(Source, Noon.AddDays(1))).Should().Be(Noon.AddHours(3));
        (await Spans(Connector).GetLatestActivityTimestampAsync("other-connector", Noon.AddDays(1))).Should().BeNull();
    }

    /// <summary>Lets the rival edit in the first time a write saves the span it read.</summary>
    private sealed class BeforeTheSpanIsSaved(Func<Task> rival) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private Func<Task>? _rival = rival;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _rival, null) is { } edit)
                await edit();
            return result;
        }
    }

    /// <summary>Lets the rival edit in once the write has read the span, before it locks the row for its transaction.</summary>
    private sealed class BeforeTheTransaction(Func<Task> rival) : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private Func<Task>? _rival = rival;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _rival, null) is { } edit)
                await edit();
            return result;
        }
    }

    [Theory]
    [InlineData(Path.Span)]
    [InlineData(Path.Activity)]
    [InlineData(Path.Batch)]
    [InlineData(Path.Fold)]
    public async Task A_sync_an_edit_overtakes_keeps_the_edit_and_writes_the_rest(Path path)
    {
        await SyncAsync(Path.Span, Ride());
        Task Edit() => EditAsync(Person(), span => span.State = "Running");
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor rival =
            path is Path.Activity or Path.Batch ? new BeforeTheTransaction(Edit) : new BeforeTheSpanIsSaved(Edit);
        var sync = new StateSpanRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, _tenant, [rival], _ => { })),
            Mock.Of<IDuplicateLinker>(), Connector, NullLogger<StateSpanRepository>.Instance);
        var sent = Ride(start: 1, state: "Swimming");
        sent.Id = Key;

        if (path == Path.Span)
            await sync.UpsertStateSpanAsync(sent, WriteOrigin.Live);
        else if (path == Path.Activity)
            await sync.CreateActivitiesAsStateSpansAsync([sent], WriteOrigin.Live);
        else if (path == Path.Batch)
            await sync.BulkUpsertAsync([sent], WriteOrigin.Live);
        else
            await sync.UpdateStateSpansAsync([sent], WriteOrigin.Live);

        var stored = await RowAsync();
        (stored.State, stored.StartTimestamp).Should().Be(("Running", Noon.AddHours(1)));
        stored.EditedFields.Should().Equal("State");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_an_edit_overtakes_deletes_the_span(bool withdraw)
    {
        await SyncAsync(Path.Span, Ride());
        Task Edit() => EditAsync(Person(), span => span.State = "Running");
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor rival = withdraw ? new BeforeTheTransaction(Edit) : new BeforeTheSpanIsSaved(Edit);
        var spans = new StateSpanRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, _tenant, [rival], _ => { })),
            Mock.Of<IDuplicateLinker>(), Connector, NullLogger<StateSpanRepository>.Instance);

        (withdraw ? await spans.WithdrawStateSpanAsync(Key, StateSpanCategory.Exercise, WriteOrigin.Live) : await spans.DeleteStateSpanAsync(Key, WriteOrigin.Live))
            .Should().ContainSingle();
    }
}
