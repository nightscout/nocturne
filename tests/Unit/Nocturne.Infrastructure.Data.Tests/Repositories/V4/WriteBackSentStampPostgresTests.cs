using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// What write-back sent is kept on the live rows of the record it sent, or on its rows deleted during the send, and on
/// no others, on PostgreSQL under the runtime role: over the tables an entry, an activity and a treatment are stored in.
/// </summary>
[Trait("Category", "Integration")]
public class WriteBackSentStampPostgresTests(WriteBackSentStampPostgresTests.Database database)
    : IClassFixture<WriteBackSentStampPostgresTests.Database>
{
    private const string Sent = "sent-document";
    private const string Earlier = "earlier-document";
    private const string Replaced = "replaced-document";

    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Statements _statements = new();
    private bool _seeded;

    public sealed class Database() : MigratedDatabase("write_back_sent_stamp");

    private sealed class Statements : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private NocturneDbContext Context(params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, _tenant, interceptors);

    private SuppliedContextFactory Contexts() => new(() => Context(_statements));

    private IWriteBackSends Keys(string table) => table switch
    {
        "bolus" => new DecomposedTreatmentKeys(Contexts(), _time),
        "span" or "heart rate" or "steps" or "sleep" => new DecomposedActivityKeys(Contexts(), _time),
        _ => new DecomposedEntryKeys(Contexts(), _time),
    };

    private static IWriteBackFingerprinted Row(string table, string? legacyId)
    {
        var at = Now.UtcDateTime;
        return table switch
        {
            "heart rate" => new HeartRateEntity { Id = Guid.CreateVersion7(), Timestamp = at, Bpm = 70, OriginalId = legacyId },
            "steps" => new StepCountEntity { Id = Guid.CreateVersion7(), Timestamp = at, Metric = 100, OriginalId = legacyId },
            "sleep" => new SleepSessionEntity
            {
                Id = Guid.CreateVersion7(),
                StartTime = at.AddHours(-8),
                EndTime = at,
                Type = "sleep",
                DetectionMethod = "manual",
                Source = ActivityStateSpanMapper.StoredSleepSessionSource,
                OriginalId = legacyId,
            },
            "sgv" => new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 120, LegacyId = legacyId },
            "mbg" => new MeterGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 120, LegacyId = legacyId },
            "cal" => new CalibrationEntity { Id = Guid.CreateVersion7(), Timestamp = at, Slope = 1, LegacyId = legacyId },
            "bolus" => new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = at, Insulin = 1, LegacyId = legacyId },
            _ => new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "Exercise",
                State = "exercise",
                StartTimestamp = at,
                Source = "app",
                LegacyId = legacyId,
            },
        };
    }

    private static IQueryable<IWriteBackFingerprinted> Rows(NocturneDbContext db, string table) => table switch
    {
        "heart rate" => db.HeartRates,
        "steps" => db.StepCounts,
        "sleep" => db.SleepSessions,
        "sgv" => db.SensorGlucose,
        "mbg" => db.MeterGlucose,
        "cal" => db.Calibrations,
        "bolus" => db.Boluses,
        "carbs" => db.CarbIntakes,
        _ => db.StateSpans,
    };

    private async Task StoreAsync(params IWriteBackFingerprinted[] rows)
    {
        if (!_seeded)
        {
            await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"sent-{_tenant:N}", "write-back-sent-test");
            _seeded = true;
        }

        await using var db = Context();
        foreach (var row in rows)
        {
            ((ITenantScoped)row).TenantId = _tenant;
            db.Add(row);
        }

        await db.SaveChangesAsync();
    }

    private async Task<string?> KeptAsync(string table, IWriteBackFingerprinted row)
    {
        await using var db = Context();
        return (await Rows(db, table).IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Single(r => r.Id == row.Id).WriteBackSentFingerprint;
    }

    public static TheoryData<string, bool> EachTableByEachName
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var table in (string[])["sgv", "mbg", "cal", "span", "bolus", "heart rate", "steps", "sleep"])
            {
                data.Add(table, true);
                data.Add(table, false);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EachTableByEachName))]
    public async Task A_send_is_kept_on_the_live_row_it_names_and_no_other(string table, bool byLegacyId)
    {
        var named = Row(table, byLegacyId ? "record" : null);
        var neighbour = Row(table, "neighbour");
        var unnamed = Row(table, null);
        var deleted = Row(table, "deleted");
        ((ISoftDeletable)deleted).DeletedAt = Now.UtcDateTime;
        await StoreAsync(named, neighbour, unnamed, deleted);

        await Keys(table).RecordSentAsync(
        [
            new WriteBackSentRecord(byLegacyId ? "record" : null, named.Id, [Sent]),
            new WriteBackSentRecord("deleted", null, [Sent]),
        ]);

        (await KeptAsync(table, named)).Should().Be(Sent);
        foreach (var other in (IWriteBackFingerprinted[])[neighbour, unnamed])
            (await KeptAsync(table, other)).Should().BeNull();
        (await KeptAsync(table, deleted)).Should().Be(table == "bolus" ? null : Sent, "a delete asks its deleted rows what was sent, and one of a treatment names the row");
        _statements.Sql.Should().Contain(s => s.Contains("pg_advisory_xact_lock", StringComparison.Ordinal),
            "two sends of one record would otherwise each write over what the other added");
    }

    public static TheoryData<string> KeyedTables => ["sgv", "mbg", "cal", "span", "heart rate", "steps", "sleep"];

    /// <summary>A row deleted earlier says nothing of a document that belongs to the live row under its id.</summary>
    [Theory]
    [MemberData(nameof(KeyedTables))]
    public async Task A_send_is_kept_on_a_deleted_row_only_once_accepted_and_with_no_live_one(string table)
    {
        // One id names one sleep session, deleted or not.
        var (live, before) = (Row(table, "again"), Row(table, table == "sleep" ? "before" : "again"));
        var (gone, own) = (Row(table, "gone"), Row(table, null));
        foreach (var row in (IWriteBackFingerprinted[])[before, gone, own])
            ((ISoftDeletable)row).DeletedAt = Now.UtcDateTime;
        await StoreAsync(before);
        await StoreAsync(live, gone, own);
        var keys = Keys(table);
        WriteBackSentRecord[] sent =
        [
            new("again", null, [Sent]), new("gone", null, [Sent]),
            new(own.Id.ToString(), null, [Sent]), new(null, own.Id, [Sent]),
        ];

        await keys.RecordSendingAsync(sent);
        await keys.RecordAppliedAsync(sent);
        (await KeptAsync(table, gone)).Should().BeNull();
        await keys.RecordSentAsync(sent);

        (await KeptAsync(table, live)).Should().Be(Sent);
        (await KeptAsync(table, before)).Should().BeNull();
        (await KeptAsync(table, gone)).Should().Be(Sent);
        (await KeptAsync(table, own)).Should().Be(Sent);
    }

    [Theory]
    [MemberData(nameof(KeyedTables))]
    public async Task A_record_upstream_accepted_a_send_of_is_named_by_the_key_it_went_under(string table)
    {
        // A heart rate and a step count keep an ObjectId of their own and nothing else.
        var uuid = table is "heart rate" or "steps" ? "65a1b2c3d4e5f60718293a4b" : "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var (named, inUuid, own) = (Row(table, "named"), Row(table, uuid), Row(table, null));
        var (never, refused, deleted) = (Row(table, "never"), Row(table, "refused"), Row(table, "deleted"));
        foreach (var row in (IWriteBackFingerprinted[])[named, inUuid, own, deleted])
            row.WriteBackSentFingerprint = Sent;
        refused.WriteBackSentFingerprint = WriteBackFingerprint.Sending(null, [Sent], Now, Replaced);
        ((ISoftDeletable)deleted).DeletedAt = Now.UtcDateTime;
        await StoreAsync(named, inUuid, own, never, refused, deleted);
        var keys = (IWriteBackSentKeys)Keys(table);

        var taken = await keys.GetRowsOfDeleteAsync(["named", uuid.Contains('-') ? uuid.ToUpperInvariant() : uuid, own.Id.ToString(), "never", "refused", "deleted"]);

        taken.Should().BeEquivalentTo(
        [
            new RowOfDelete(named.Id, "named"), new RowOfDelete(inUuid.Id, uuid), new RowOfDelete(own.Id, own.Id.ToString()),
            new RowOfDelete(never.Id, "never"), new RowOfDelete(refused.Id, "refused"),
        ]);
        (await keys.GetRowsOfDeleteAsync([named.Id.ToString()])).Should().Equal(
            [new RowOfDelete(named.Id, "named")], "a V4 delete names the row, and upstream its legacy id");
        (await keys.GetSentDocumentsOfDeletedAsync([.. taken.Select(row => row.Id)])).Should().BeEmpty("the delete is not committed");
        await DeleteAsync(named, inUuid, own, never, refused);
        (await keys.GetSentDocumentsOfDeletedAsync([.. taken.Select(row => row.Id)]))
            .Should().BeEquivalentTo([Own("named"), Own(uuid), Own(own.Id.ToString())]);
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    [InlineData("span")]
    [InlineData("heart rate")]
    [InlineData("steps")]
    [InlineData("sleep")]
    public async Task A_record_that_was_pulled_or_imported_names_its_original_once_upstream_accepted_a_send_of_it(string table)
    {
        foreach (var source in (string[])[DataSources.NightscoutConnector, DataSources.NightscoutApiImport, DataSources.MongoDbImport])
        {
            var (sentId, neverId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
            var (sent, never) = (Row(table, sentId), Row(table, neverId));
            sent.WriteBackSentFingerprint = Sent;
            await StoreAsync(sent, never);
            await SetSourceAsync(table, source, sent, never);

            await DeleteAsync(sent, never);

            (await ((IWriteBackSentKeys)Keys(table)).GetSentDocumentsOfDeletedAsync([sent.Id, never.Id]))
                .Should().Equal(Original(sentId));
        }
    }

    [Theory]
    [MemberData(nameof(KeyedTables))]
    public async Task A_send_a_persons_delete_overtook_names_the_original_and_one_the_source_took_back_does_not(string table)
    {
        var (byPerson, bySystem, live, refused, own) =
            (Row(table, "person"), Row(table, "system"), Row(table, "live"), Row(table, "refused"), Row(table, "own"));
        var carried = Row(table, "carried");
        carried.WriteBackSentFingerprint = WriteBackFingerprint.OnlyCarried + Sent;
        foreach (var row in (IWriteBackFingerprinted[])[byPerson, bySystem, live])
            row.WriteBackSentFingerprint = Sent;
        refused.WriteBackSentFingerprint = WriteBackFingerprint.Sending(null, [Sent], Now, Replaced);
        await StoreAsync(byPerson, bySystem, live, refused, own, carried);
        await SetSourceAsync(table, DataSources.NightscoutConnector, byPerson, bySystem, live, refused, carried);
        await DeleteAsync(byPerson, refused, own, carried);
        await DeleteAsync(byPerson: false, Now, bySystem);
        var keys = (IWriteBackSentKeys)Keys(table);

        (await keys.GetDocumentsOfOvertakenAsync("person")).Should().Equal(Original("person"));
        (await keys.GetDocumentsOfOvertakenAsync(byPerson.Id.ToString())).Should().Equal(Original("person"));
        (await keys.GetDocumentsOfOvertakenAsync("system")).Should().BeEmpty();
        (await keys.GetDocumentsOfOvertakenAsync("live")).Should().BeEmpty();
        (await keys.GetDocumentsOfOvertakenAsync("refused")).Should().BeEmpty();
        (await keys.GetDocumentsOfOvertakenAsync("carried")).Should().BeEmpty("no send wrote onto the original");
        (await keys.GetDocumentsOfOvertakenAsync("own")).Should().Equal([Own("own")], "the sender knows that upstream accepted it");
    }

    /// <summary>The send is stamped on every deleted row of its id, whoever deleted the earlier ones.</summary>
    [Theory]
    [InlineData("sgv", true)]
    [InlineData("sgv", false)]
    [InlineData("span", true)]
    [InlineData("span", false)]
    public async Task Who_deleted_a_record_last_decides_whether_its_original_goes(string table, bool lastByPerson)
    {
        var (earlier, last) = (Row(table, "again"), Row(table, "again"));
        await StoreAsync(earlier);
        await SetSourceAsync(table, DataSources.NightscoutConnector, earlier);
        await DeleteAsync(!lastByPerson, Now.AddHours(-1), earlier);
        await StoreAsync(last);
        await SetSourceAsync(table, DataSources.NightscoutConnector, last);
        await DeleteAsync(lastByPerson, Now, last);
        var keys = (IWriteBackSentKeys)Keys(table);
        await keys.RecordSentAsync([new("again", null, [Sent])]);

        (await keys.GetDocumentsOfOvertakenAsync("again")).Should().Equal(lastByPerson ? [Original("again")] : []);
    }

    /// <summary>A record of two kinds shares its id, or an edit changed the kind and stored it in another table.</summary>
    [Theory]
    [InlineData("sgv", "mbg")]
    [InlineData("mbg", "sgv")]
    [InlineData("heart rate", "steps")]
    [InlineData("steps", "heart rate")]
    public async Task The_rows_of_every_table_decide_whether_the_original_of_an_id_goes(string table, string other)
    {
        var (gone, kept) = (Row(table, "live"), Row(other, "live"));
        var (first, taken) = (Row(table, "taken back"), Row(other, "taken back"));
        var (retyped, last) = (Row(table, "retyped"), Row(other, "retyped"));
        foreach (var row in (IWriteBackFingerprinted[])[gone, first, taken, retyped, last])
            row.WriteBackSentFingerprint = Sent;
        await StoreAsync(gone, kept, first, taken, retyped, last);
        await SetSourceAsync(table, DataSources.NightscoutConnector, gone, first, retyped);
        await SetSourceAsync(other, DataSources.NightscoutConnector, kept, taken, last);
        await DeleteAsync(byPerson: true, Now.AddHours(-1), gone, first);
        await DeleteAsync(byPerson: false, Now.AddHours(-1), retyped);
        await DeleteAsync(byPerson: false, Now, taken);
        await DeleteAsync(byPerson: true, Now, last);
        var keys = (IWriteBackSentKeys)Keys(table);

        (await keys.GetDocumentsOfOvertakenAsync("live")).Should().BeEmpty();
        (await keys.GetDocumentsOfOvertakenAsync("taken back")).Should().BeEmpty();
        (await keys.GetDocumentsOfOvertakenAsync("retyped")).Should().Equal(Original("retyped"));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("span")]
    public async Task A_record_stored_here_under_the_id_of_a_deleted_original_names_its_own_document(string table)
    {
        var (pulled, own) = (Row(table, "again"), Row(table, "again"));
        await StoreAsync(pulled);
        await SetSourceAsync(table, DataSources.NightscoutConnector, pulled);
        await DeleteAsync(byPerson: true, Now.AddHours(-1), pulled);
        await StoreAsync(own);
        await DeleteAsync(byPerson: true, Now, own);
        var keys = (IWriteBackSentKeys)Keys(table);
        await keys.RecordSentAsync([new("again", null, [Sent])]);

        (await keys.GetDocumentsOfOvertakenAsync("again")).Should().Equal(Own("again"));
    }

    private Task DeleteAsync(params IWriteBackFingerprinted[] rows) => DeleteAsync(byPerson: true, Now, rows);

    private async Task DeleteAsync(bool byPerson, DateTimeOffset at, params IWriteBackFingerprinted[] rows)
    {
        await using var db = Context();
        foreach (var row in rows)
        {
            db.Attach(row);
            ((ISoftDeletable)row).DeletedAt = at.UtcDateTime;
            db.Entry(row).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = byPerson;
        }

        await db.SaveChangesAsync();
    }

    private static SentDocument Own(string key) => new(key, IsNocturnes: true);

    private static SentDocument Original(string key) => new(key, IsNocturnes: false);

    private async Task SetSourceAsync(string table, string source, params IWriteBackFingerprinted[] rows)
    {
        await using var db = Context();
        foreach (var row in rows)
        {
            db.Attach(row);
            db.Entry(row).Property(table == "span" ? "Source" : "DataSource").CurrentValue = source;
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_heart_rate_and_a_step_count_uploaded_under_one_id_are_both_named()
    {
        var (rate, steps) = (Row("heart rate", "shared"), Row("steps", "shared"));
        steps.Id = rate.Id;
        rate.WriteBackSentFingerprint = Sent;
        await StoreAsync(rate, steps);
        var keys = (IWriteBackSentKeys)Keys("steps");

        (await keys.GetRowsOfDeleteAsync(["shared"])).Should().Equal(new RowOfDelete(rate.Id, "shared"), new RowOfDelete(rate.Id, "shared"));
        await DeleteAsync(rate, steps);
        (await keys.GetSentDocumentsOfDeletedAsync([rate.Id])).Should().Equal(Own("shared"));
    }

    /// <summary>A person's delete takes the copies other sources reported, which lists do not show.</summary>
    [Theory]
    [InlineData("sgv", "sensorglucose")]
    [InlineData("span", "statespan")]
    public async Task A_delete_names_the_documents_of_the_copies_it_takes(string table, string recordType)
    {
        var (shown, hidden) = (Row(table, "shown"), Row(table, "hidden"));
        hidden.WriteBackSentFingerprint = Sent;
        await StoreAsync(shown, hidden);
        await LinkAsync(recordType, shown, hidden);

        (await ((IWriteBackSentKeys)Keys(table)).GetRowsOfDeleteAsync(["shown"])).Should().BeEquivalentTo(
            [new RowOfDelete(shown.Id, "shown"), new RowOfDelete(hidden.Id, "hidden")]);
    }

    /// <summary>What a connector deleted leaves upstream, whatever another source says of the same time.</summary>
    [Fact]
    public async Task The_ids_of_deleted_readings_upstream_holds_are_those_of_the_source_it_accepted_a_send_of()
    {
        SensorGlucoseEntity Reading(string id, string source = "sensor", string? kept = Sent, bool deleted = true)
        {
            var row = (SensorGlucoseEntity)Row("sgv", id);
            (row.DataSource, row.WriteBackSentFingerprint, row.DeletedAt) = (source, kept, deleted ? Now.UtcDateTime : null);
            return row;
        }

        var meter = (MeterGlucoseEntity)Row("mbg", "meter");
        (meter.DataSource, meter.WriteBackSentFingerprint, meter.DeletedAt) = ("sensor", Sent, Now.UtcDateTime);
        await StoreAsync(
            Reading("sent"), Reading("not-asked"), Reading("never-sent", kept: null),
            Reading("refused", kept: WriteBackFingerprint.NoSendAccepted + Sent), Reading("live", deleted: false),
            Reading("of-another", source: "other"), Reading("stored-again"), Reading("stored-again", source: "other", kept: null, deleted: false), meter);
        var keys = new DecomposedEntryKeys(Contexts(), _time);
        string[] asked = ["sent", "never-sent", "refused", "live", "of-another", "stored-again", "meter"];

        (await keys.GetSentIdsOfDeletedAsync("sensor", asked)).Should().BeEquivalentTo("sent", "meter");
        (await keys.GetSentIdsOfDeletedAsync(DataSources.NightscoutConnector, asked)).Should().BeEmpty();
    }

    private async Task LinkAsync(string recordType, params IWriteBackFingerprinted[] rows)
    {
        var group = Guid.CreateVersion7();
        await using var db = Context();
        db.LinkedRecords.AddRange(rows.Select((row, i) => new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            CanonicalId = group,
            RecordType = recordType,
            RecordId = row.Id,
            SourceTimestamp = Now.ToUnixTimeMilliseconds(),
            DataSource = "any",
            IsPrimary = i == 0,
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// What stands of a removal upstream answered: no document, and echoes for an hour. A send accepted while it ran may
    /// have stored the document again.
    /// </summary>
    [Theory]
    [InlineData("sgv", true, false)]
    [InlineData("span", true, false)]
    [InlineData("heart rate", true, false)]
    [InlineData("sleep", true, false)]
    [InlineData("bolus", true, false)]
    [InlineData("bolus", false, false)]
    [InlineData("bolus", true, true)]
    public async Task A_removal_is_kept_on_the_deleted_rows_once_upstream_answers_it(string table, bool answered, bool sentMeanwhile)
    {
        var (deleted, live) = (Row(table, "record"), Row(table, "live"));
        deleted.WriteBackSentFingerprint = live.WriteBackSentFingerprint = Sent;
        ((ISoftDeletable)deleted).DeletedAt = Now.UtcDateTime;
        await StoreAsync(deleted, live);
        var keys = Keys(table);

        (await keys.RecordRemovalAsync("record", async () =>
        {
            if (sentMeanwhile)
                await keys.RecordSentAsync([new WriteBackSentRecord("record", deleted.Id, [Earlier])]);
            return answered;
        })).Should().Be(answered);
        await keys.RecordRemovalAsync("live", () => Task.FromResult(true));

        var kept = (await KeptAsync(table, deleted))!;
        WriteBackFingerprint.SendAccepted(kept).Should().Be(!answered || sentMeanwhile);
        WriteBackFingerprint.MayBeSent(kept, Sent, Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(kept, Sent, Now + WriteBackFingerprint.EarlierSendLife).Should().Be(!answered);
        (await KeptAsync(table, live)).Should().Be(Sent);
    }

    /// <summary>An uploader may send a uuid in upper case, and the row stores it in lower case.</summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("span")]
    [InlineData("bolus")]
    [InlineData("sleep")]
    public async Task A_send_that_names_its_uuid_in_upper_case_is_kept_on_its_row(string table)
    {
        const string uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var row = Row(table, uuid);
        await StoreAsync(row);

        await Keys(table).RecordSentAsync([new WriteBackSentRecord(uuid.ToUpperInvariant(), null, [Sent])]);

        (await KeptAsync(table, row)).Should().Be(Sent);
    }

    [Fact]
    public async Task A_row_that_keeps_nothing_keeps_the_document_the_send_replaced_as_an_earlier_one()
    {
        var first = Row("sgv", "first");
        var later = Row("sgv", "later");
        later.WriteBackSentFingerprint = Earlier;
        await StoreAsync(first, later);

        await Keys("sgv").RecordSentAsync(
        [
            new WriteBackSentRecord("first", null, [Sent], Replaced),
            new WriteBackSentRecord("later", null, [Sent], Replaced),
        ]);

        (await KeptAsync("sgv", first)).Should().Be(WriteBackFingerprint.Accepted(Replaced, [Sent], Now));
        (await KeptAsync("sgv", later)).Should().Be(WriteBackFingerprint.Accepted(Earlier, [Sent], Now));
    }

    [Fact]
    public async Task A_send_begun_is_added_to_a_row_that_keeps_one_and_leaves_a_row_that_keeps_none()
    {
        var sentBefore = Row("span", "sent-before");
        var never = Row("span", "never");
        sentBefore.WriteBackSentFingerprint = Earlier;
        await StoreAsync(sentBefore, never);

        await Keys("span").RecordSendingAsync(
            [new WriteBackSentRecord("sent-before", null, [Sent]), new WriteBackSentRecord("never", null, [Sent])]);

        (await KeptAsync("span", sentBefore)).Should().Be(WriteBackFingerprint.Sending(Earlier, [Sent], Now));
        (await KeptAsync("span", never)).Should().BeNull();
    }

    /// <summary>
    /// An edit begun onto a held upstream document keeps that document on a row that kept nothing, so a pull
    /// of it before the send is accepted reads as an echo rather than undoing the edit.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("span")]
    [InlineData("bolus")]
    [InlineData("sleep")]
    public async Task A_send_begun_onto_a_document_it_replaces_keeps_that_document_on_a_row_that_keeps_none(string table)
    {
        var row = Row(table, "record");
        await StoreAsync(row);

        await Keys(table).RecordSendingAsync([new WriteBackSentRecord("record", null, [Sent], Replaced)]);

        var kept = await KeptAsync(table, row);
        kept.Should().Be(WriteBackFingerprint.Sending(null, [Sent], Now, Replaced));
        WriteBackFingerprint.MayBeSent(kept!, Replaced, Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(kept!, Sent, Now).Should().BeTrue();
    }

    /// <summary>
    /// The halves of a split meal each replace their own upstream document: the second half's send adds the
    /// document only it replaced to the row the first half began on.
    /// </summary>
    [Fact]
    public async Task A_second_send_begun_adds_the_document_only_it_replaces()
    {
        const string other = "other-replaced-document";
        var row = Row("bolus", "meal");
        await StoreAsync(row);
        var keys = Keys("bolus");

        await keys.RecordSendingAsync([new WriteBackSentRecord("meal", null, [Sent], Replaced)]);
        await keys.RecordSendingAsync([new WriteBackSentRecord("meal", null, [Sent], $"{Replaced} {other}")]);

        var kept = await KeptAsync("bolus", row);
        foreach (var document in (string[])[Replaced, other, Sent])
            WriteBackFingerprint.MayBeSent(kept!, document, Now).Should().BeTrue(document);
    }

    [Fact]
    public async Task A_row_that_already_keeps_the_send_is_not_written()
    {
        var row = Row("mbg", "record");
        row.WriteBackSentFingerprint = Sent;
        await StoreAsync(row);

        await Keys("mbg").RecordSentAsync([new WriteBackSentRecord("record", null, [Sent])]);

        _statements.Sql.Should().NotContain(s => s.Contains("UPDATE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("span")]
    [InlineData("bolus")]
    public async Task Nothing_sent_opens_nothing(string table)
    {
        await Keys(table).RecordSentAsync([]);

        _statements.Sql.Should().BeEmpty();
    }

    /// <summary>
    /// A meal's carbs carry no legacy id and belong to it by their group; a record of the group with a legacy
    /// id of its own went upstream on its own.
    /// </summary>
    [Fact]
    public async Task A_treatments_send_by_its_row_is_kept_on_the_rest_of_its_group()
    {
        var (group, otherGroup) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var bolus = new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Insulin = 1, CorrelationId = group };
        CarbIntakeEntity Carbs(Guid? correlation, string? legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Now.UtcDateTime,
            Carbs = 30,
            CorrelationId = correlation,
            LegacyId = legacyId,
        };
        var (own, named, other, alone) = (Carbs(group, null), Carbs(group, "named"), Carbs(otherGroup, null), Carbs(null, null));
        await StoreAsync(bolus, own, named, other, alone);

        await Keys("bolus").RecordSentAsync([new WriteBackSentRecord(null, bolus.Id, [Sent])]);

        (await KeptAsync("bolus", bolus)).Should().Be(Sent);
        (await KeptAsync("carbs", own)).Should().Be(Sent);
        foreach (var row in (CarbIntakeEntity[])[named, other, alone])
            (await KeptAsync("carbs", row)).Should().BeNull();
    }

    [Fact]
    public async Task A_half_sent_without_its_meal_leaves_nothing_on_the_other_half()
    {
        var group = Guid.CreateVersion7();
        var bolus = Row("bolus", "bolus");
        ((BolusEntity)bolus).LegacyId = null;
        ((BolusEntity)bolus).CorrelationId = group;
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, CorrelationId = group };
        await StoreAsync(bolus, carbs);

        await Keys("bolus").RecordSentAsync([new WriteBackSentRecord(null, bolus.Id, [Sent]) { Rows = [bolus.Id] }]);

        (await KeptAsync("bolus", bolus)).Should().Be(Sent);
        (await KeptAsync("carbs", carbs)).Should().BeNull();
    }

    [Fact]
    public async Task A_send_is_kept_on_each_row_it_carried_whatever_its_legacy_id()
    {
        var bolus = Row("bolus", "bolus");
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, LegacyId = "carbs" };
        await StoreAsync(bolus, carbs);

        await Keys("bolus").RecordSentAsync([new WriteBackSentRecord("bolus", bolus.Id, [Sent]) { Rows = [bolus.Id, carbs.Id] }]);

        (await KeptAsync("bolus", bolus)).Should().Be(Sent);
        (await KeptAsync("carbs", carbs)).Should().Be(WriteBackFingerprint.OnlyCarried + Sent, "its own document took nothing");
    }

    /// <summary>The source of a half added to a connector's treatment is the connector's too.</summary>
    [Fact]
    public async Task A_connectors_own_dose_is_one_no_one_else_wrote_changed_or_sent()
    {
        BolusEntity Of(string id, Action<BolusEntity>? change = null)
        {
            var bolus = (BolusEntity)Row("bolus", id);
            bolus.DataSource = "pump-connector";
            change?.Invoke(bolus);
            return bolus;
        }

        var own = Of("own");
        var refused = Of("refused", b => b.WriteBackSentFingerprint = WriteBackFingerprint.NoSendAccepted + Sent);
        BolusEntity[] others =
        [
            Of("sent", b => b.WriteBackSentFingerprint = Sent),
            Of("edited", b => b.EditedFields = [nameof(BolusEntity.Insulin)]),
            Of("app", b => b.DataSource = "app"),
            Of("pulled", b => b.DataSource = DataSources.NightscoutConnector),
        ];
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, DataSource = "pump-connector" };
        BolusCalculationEntity Calculation(string? sent) =>
            new() { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, DataSource = "pump-connector", WriteBackSentFingerprint = sent };
        var (calculation, sentCalculation, grantedCalculation) = (Calculation(null), Calculation(Sent), Calculation(null));
        var editedCalculation = Calculation(null);
        editedCalculation.EditedFields = [nameof(BolusCalculationEntity.CarbRatio)];
        var granted = Of("granted");
        await StoreAsync([own, refused, .. others, carbs, calculation, sentCalculation, grantedCalculation, editedCalculation, granted]);
        await using (var db = await Contexts().CreateAsync())
        {
            await db.Boluses.Where(b => b.Id == granted.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.WriterGrantId, Guid.CreateVersion7()));
            await db.BolusCalculations.Where(c => c.Id == grantedCalculation.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.WriterGrantId, Guid.CreateVersion7()));
        }

        var answered = await new DecomposedTreatmentKeys(Contexts(), _time)
            .GetConnectorsOwnRowsAsync([own.Id, refused.Id, carbs.Id, calculation.Id, sentCalculation.Id, grantedCalculation.Id, editedCalculation.Id, granted.Id, .. others.Select(o => o.Id)]);

        answered.Should().BeEquivalentTo([own.Id, refused.Id, carbs.Id, calculation.Id]);
    }

    [Fact]
    public async Task A_treatment_span_keeps_its_send()
    {
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = DecomposedTreatmentKeys.TreatmentSpanCategories[0],
            State = "Active",
            StartTimestamp = Now.UtcDateTime,
            Source = "app",
            LegacyId = "target",
            MetadataJson = StateSpanMetadataExtensions.TreatmentsCollectionJson,
        };
        await StoreAsync(span);

        await Keys("bolus").RecordSentAsync([new WriteBackSentRecord("target", null, [Sent])]);

        (await KeptAsync("span", span)).Should().Be(Sent);
    }

    /// <summary>
    /// A row that keeps only the copy an edit was to replace holds no send upstream accepted, so a delete of its
    /// record removes nothing upstream. A pull of that copy is still an echo.
    /// </summary>
    [Fact]
    public async Task A_treatment_row_is_sent_upstream_only_once_upstream_accepted_a_send()
    {
        var accepted = Row("bolus", "accepted");
        var replacedOnly = Row("bolus", "replaced-only");
        var none = Row("bolus", "none");
        var notAsked = Row("bolus", "not-asked");
        await StoreAsync(accepted, replacedOnly, none, notAsked);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);
        await keys.RecordSentAsync([new WriteBackSentRecord("accepted", null, [Sent]), new WriteBackSentRecord("not-asked", null, [Sent])]);
        await keys.RecordSendingAsync([new WriteBackSentRecord("replaced-only", null, [Sent], Replaced)]);

        WriteBackFingerprint.MayBeSent((await KeptAsync("bolus", replacedOnly))!, Replaced, Now).Should().BeTrue();
        (await keys.GetSentRowsAsync([accepted.Id, replacedOnly.Id, none.Id])).Should().BeEquivalentTo([accepted.Id]);
    }

    /// <summary>Deletes a stored bolus as a person does or, when <paramref name="byPerson"/> is false, as the system does.</summary>
    private async Task DeleteAsync(IWriteBackFingerprinted row, bool byPerson = true)
    {
        await using var db = Context();
        (await db.Boluses.Where(b => b.Id == row.Id).ExecuteUpdateAsync(u => u
            .SetProperty(b => b.DeletedAt, Now.UtcDateTime)
            .SetProperty(b => EF.Property<bool>(b, NocturneDbContext.DeletedByUserProperty), byPerson))).Should().Be(1);
    }

    /// <summary>An older deleted row under the same id is another record's, and its send was its own.</summary>
    [Fact]
    public async Task A_send_accepted_after_its_treatment_was_deleted_is_kept_on_the_deleted_row_it_was_sent_from()
    {
        var older = Row("bolus", "record");
        await StoreAsync(older);
        await DeleteAsync(older);
        var deleted = Row("bolus", "record");
        await StoreAsync(deleted);
        await DeleteAsync(deleted);

        await Keys("bolus").RecordSentAsync([new WriteBackSentRecord("record", deleted.Id, [Sent])]);

        (await KeptAsync("bolus", deleted)).Should().Be(Sent);
        (await KeptAsync("bolus", older)).Should().BeNull();
    }

    [Fact]
    public async Task A_deleted_row_keeps_no_send_under_another_id_and_names_no_copy_while_a_live_row_holds_its_id()
    {
        var replaced = Row("bolus", "record");
        await StoreAsync(replaced);
        await DeleteAsync(replaced);
        var live = Row("bolus", "record");
        var rekeyed = Row("bolus", "rekeyed");
        await StoreAsync(live, rekeyed);
        await DeleteAsync(rekeyed);

        await Keys("bolus").RecordSentAsync(
            [new WriteBackSentRecord("record", replaced.Id, [Sent]), new WriteBackSentRecord("sent-as", rekeyed.Id, [Sent])]);

        (await KeptAsync("bolus", live)).Should().Be(Sent);
        (await DeletedAsync(replaced)).Should().BeEmpty();
        (await KeptAsync("bolus", rekeyed)).Should().BeNull();
    }

    [Fact]
    public async Task A_send_only_begun_is_not_kept_on_a_deleted_row()
    {
        var deleted = Row("bolus", "record");
        await StoreAsync(deleted);
        await DeleteAsync(deleted);

        await Keys("bolus").RecordSendingAsync([new WriteBackSentRecord("record", deleted.Id, [Sent], Replaced)]);

        (await KeptAsync("bolus", deleted)).Should().BeNull();
    }

    private Task<IReadOnlyList<DeletedDocument>> DeletedAsync(params IWriteBackFingerprinted[] rows) =>
        new DecomposedTreatmentKeys(Contexts(), _time).GetDeletedDocumentsAsync([.. rows.Select(r => r.Id)]);

    private static IWriteBackFingerprinted BolusFrom(string? source, string? legacyId, string? kept = Sent)
    {
        var row = (BolusEntity)Row("bolus", legacyId);
        (row.DataSource, row.WriteBackSentFingerprint) = (source, kept);
        return row;
    }

    [Fact]
    public async Task The_documents_deleted_treatments_leave_are_those_upstream_accepted_a_send_onto()
    {
        var byPerson = BolusFrom("app", "by-person");
        var bySystem = BolusFrom("app", "by-system");
        var neverAccepted = BolusFrom("app", "never-accepted", kept: null);
        var pulled = BolusFrom(DataSources.NightscoutConnector, "pulled");
        var pulledCarried = BolusFrom(DataSources.NightscoutConnector, "pulled-carried", WriteBackFingerprint.OnlyCarried + Sent);
        var pulledBySystem = BolusFrom(DataSources.NightscoutConnector, "pulled-by-system");
        var imported = BolusFrom(DataSources.NightscoutApiImport, "imported");
        var importedCarried = BolusFrom(DataSources.MongoDbImport, "imported-carried", WriteBackFingerprint.OnlyCarried + Sent);
        var unkeyed = BolusFrom(null, null);
        var storedAgain = BolusFrom("app", "stored-again");
        var live = BolusFrom("app", "live");
        IWriteBackFingerprinted[] bySystems = [bySystem, pulledBySystem];
        IWriteBackFingerprinted[] rows =
            [byPerson, bySystem, neverAccepted, pulled, pulledCarried, pulledBySystem, imported, importedCarried, unkeyed, storedAgain, live];
        await StoreAsync(rows);
        foreach (var row in rows.Where(r => r != live))
            await DeleteAsync(row, byPerson: !bySystems.Contains(row));
        await StoreAsync(Row("bolus", "stored-again"));

        (await DeletedAsync(rows)).Should().BeEquivalentTo(
        [
            new DeletedDocument(byPerson.Id, Own("by-person"), false),
            new DeletedDocument(bySystem.Id, Own("by-system"), false),
            new DeletedDocument(pulled.Id, Original("pulled"), false),
            new DeletedDocument(imported.Id, Original("imported"), false),
            new DeletedDocument(importedCarried.Id, Own("imported-carried"), false),
            new DeletedDocument(unkeyed.Id, Own(unkeyed.Id.ToString()), false),
            new DeletedDocument(storedAgain.Id, Own("stored-again"), HeldLive: true),
        ]);
        (await DeletedAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A row stored before a carried send said so reads as sent, so of two such originals of one dose neither is certain.
    /// </summary>
    [Theory]
    [InlineData(Sent, new string[0])]
    [InlineData(WriteBackFingerprint.OnlyCarried + Sent, new[] { "first" })]
    [InlineData(null, new[] { "first" })]
    public async Task Of_two_originals_of_one_dose_only_one_that_surely_took_a_send_goes(string? keptBySecond, string[] gone)
    {
        var first = BolusFrom(DataSources.NightscoutConnector, "first");
        var second = BolusFrom(DataSources.NightscoutConnector, "second", keptBySecond);
        await StoreAsync(first, second);
        await LinkAsync("bolus", first, second);
        await DeleteAsync(first);
        await DeleteAsync(second);

        (await DeletedAsync(first, second)).Select(d => d.Document).Should().Equal(gone.Select(Original));
    }

    /// <summary>
    /// An app takes back a dose a pump still reports, by an upload or, as its person's delete, over the socket. Its document
    /// stays for the pump's record: an edit of that goes to it, and it goes with the last record of the dose.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_document_that_stayed_for_another_copy_is_that_copys(bool overSocket, bool lastByPerson)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: overSocket);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await DeletedAsync(app)).Should().BeEmpty("the pump still reports the dose");
        (await keys.GetHeldCopyKeyAsync(pump.Id)).Should().Be("app-1");
        (await keys.GetStayedDocumentsAsync([pump.Id, app.Id])).Should().ContainSingle().Which.Should().Match<KeyValuePair<Guid, IReadOnlyList<SentDocument>>>(
            stayed => stayed.Key == pump.Id && stayed.Value.Single() == Own("app-1"));
        (await keys.GetSentRowsAsync([pump.Id])).Should().Equal(pump.Id);

        await keys.RecordSentAsync([new WriteBackSentRecord("app-1", pump.Id, [Earlier]) { Rows = [pump.Id] }]);
        WriteBackFingerprint.Sends((await KeptAsync("bolus", app))!).First().Should().Equal(Earlier);
        (await KeptAsync("bolus", pump)).Should().StartWith(WriteBackFingerprint.OnlyCarried);
        (await keys.GetHeldCopyKeyAsync(pump.Id)).Should().Be("app-1", "the pump's record still has no document of its own");

        await DeleteAsync(pump, lastByPerson);
        (await DeletedAsync(pump)).Select(d => d.Document).Should().BeEquivalentTo([Own("pump-1"), Own("app-1")]);

        await keys.RecordRemovalAsync("app-1", () => Task.FromResult(true));
        (await DeletedAsync(pump)).Select(d => d.Document).Should().Equal(Own("pump-1"));
    }

    /// <summary>
    /// An app takes back a dose that a pump still reports and sends it again under its id, as the same dose or as another one.
    /// </summary>
    [Theory]
    [InlineData("not sent again")]
    [InlineData("as the same dose")]
    [InlineData("as another dose")]
    public async Task What_a_document_had_stayed_for_is_named_by_its_key(string sent)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var again = BolusFrom("app", "app-1", kept: null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", sent == "as the same dose" ? [app, pump, again] : [app, pump]);
        await DeleteAsync(app, byPerson: false);
        if (sent != "not sent again")
            await StoreAsync(again);

        var copies = await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesOfTakenBackAsync(["app-1", "never-stored"]);

        TakenBackCopy left = new(app.Id, "app-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.NoOther);
        copies.Should().BeEquivalentTo(sent == "as the same dose" ? [left, left with { Of = again.Id, IsSentAgain = true, HadDocument = false }] : new[] { left });
    }

    /// <summary>A pump's row was never sent, a carried one went in the document of another, and a deleted one has none to write.</summary>
    [Fact]
    public async Task Only_a_live_row_whose_own_document_upstream_accepted_has_one()
    {
        var own = BolusFrom("app", "app-1");
        var carried = BolusFrom("loop", "loop-1", kept: WriteBackFingerprint.OnlyCarried + Sent);
        var unsent = BolusFrom("pump", "pump-1", kept: null);
        var deleted = BolusFrom("app", "app-2");
        await StoreAsync(own, carried, unsent, deleted);
        await DeleteAsync(deleted, byPerson: false);
        await LinkAsync("bolus", own, carried);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetRowsInTheirDocumentAsync([own.Id, carried.Id, unsent.Id, deleted.Id]))
            .Should().Equal(own.Id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(Sent, true)]
    [InlineData(Sent + " " + WriteBackFingerprint.UnsentHalf, false)]
    public async Task A_dose_is_not_in_its_document_once_the_other_half_went_alone(string? ofCarbs, bool isIn)
    {
        var bolus = BolusFrom("app", "app-1");
        var carbs = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = Now.UtcDateTime,
            Carbs = 30,
            LegacyId = "app-1",
            DataSource = "app",
            WriteBackSentFingerprint = ofCarbs,
        };
        await StoreAsync(bolus, carbs);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetRowsInTheirDocumentAsync([bolus.Id])).Contains(bolus.Id).Should().Be(isIn);
    }

    [Fact]
    public async Task A_deleted_row_that_was_only_carried_was_sent_and_had_no_document()
    {
        var own = BolusFrom("app", "app-1");
        var carried = BolusFrom("loop", "loop-1", kept: WriteBackFingerprint.OnlyCarried + Sent);
        await StoreAsync(own, carried);
        await DeleteAsync(own, byPerson: false);
        await DeleteAsync(carried, byPerson: false);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await keys.GetSentDeletedRowsAsync([own.Id, carried.Id])).Should().BeEquivalentTo([own.Id, carried.Id]);
        (await keys.GetDeletedRowsWithADocumentAsync([own.Id, carried.Id])).Should().Equal(own.Id);
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("a pump's own dose", true)]
    [InlineData("the dose of an app that was sent", false)]
    [InlineData("a pulled dose", false)]
    public async Task Only_its_document_holds_a_dose_beside(string beside, bool alone)
    {
        var row = BolusFrom("app", "app-1");
        var other = BolusFrom("other", "other-1", kept: beside == "the dose of an app that was sent" ? Sent : null);
        await StoreAsync(row, other);
        if (beside != "nothing")
            await LinkAsync("bolus", row, other);
        if (beside == "a pulled dose")
        {
            await using var db = Context();
            await db.LinkedRecords.Where(l => l.RecordId == other.Id).ExecuteUpdateAsync(u => u.SetProperty(l => l.DataSource, DataSources.NightscoutConnector));
        }

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetRowsOnlyTheirDocumentHoldsAsync([row.Id])).Contains(row.Id).Should().Be(alone);
    }

    [Theory]
    [InlineData("nothing", false)]
    [InlineData("a pump's own dose", false)]
    [InlineData("the dose of an app that was sent", true)]
    public async Task A_row_has_a_sent_copy(string beside, bool sent)
    {
        var row = BolusFrom("app", "app-1", kept: null);
        var other = BolusFrom("other", "other-1", kept: beside == "the dose of an app that was sent" ? Sent : null);
        await StoreAsync(row, other);
        if (beside != "nothing")
            await LinkAsync("bolus", row, other);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetRowsWithASentCopyAsync([row.Id])).Contains(row.Id).Should().Be(sent);
    }

    /// <param name="group">What is special in the duplicate group of the pump's dose and the app's.</param>
    /// <param name="isSent">Whether the app's was sent; null when it is not one behind the pump's.</param>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("the app's was not sent", false)]
    [InlineData("the app's went in the document of its meal", true)]
    [InlineData("the app's is shown", null)]
    [InlineData("the pump's has a document", null)]
    [InlineData("the app's is deleted", null)]
    [InlineData("a pulled copy", null)]
    public async Task A_dose_is_hidden_behind_a_connectors(string group, bool? isSent)
    {
        var pump = (BolusEntity)BolusFrom(DataSources.GlookoConnector, "pump-1", kept: group == "the pump's has a document" ? Sent : null);
        var app = (BolusEntity)BolusFrom("app", "app-1", kept: group switch
        {
            "the app's was not sent" => null,
            "the app's went in the document of its meal" => WriteBackFingerprint.OnlyCarried + Sent,
            _ => Sent,
        });
        var third = (BolusEntity)BolusFrom(DataSources.NightscoutConnector, "pulled-1", kept: null);
        await StoreAsync(pump, app, third);
        await LinkAsync("bolus", [.. group == "the app's is shown" ? new[] { app, pump } : [pump, app], .. group == "a pulled copy" ? new[] { third } : []]);
        await using (var db = Context())
        {
            foreach (var row in new[] { pump, app, third })
                await db.LinkedRecords.Where(l => l.RecordId == row.Id).ExecuteUpdateAsync(u => u.SetProperty(l => l.DataSource, row.DataSource!));
        }

        if (group == "the app's is deleted")
            await DeleteAsync(app, byPerson: true);

        var copies = await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesBehindConnectorsAsync([app.Id]);

        copies.Should().Equal(isSent is { } sent ? [new CopyBehindAConnectors(pump.Id, app.Id, sent)] : []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_of_a_meal_is_found_behind_a_connectors_by_the_other_half(bool withTheirMeals)
    {
        var meal = Guid.CreateVersion7();
        var pump = (BolusEntity)BolusFrom(DataSources.GlookoConnector, "pump-1", kept: null);
        var app = (BolusEntity)BolusFrom("app", "app-1");
        app.CorrelationId = meal;
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, CorrelationId = meal };
        await StoreAsync(pump, app, carbs);
        await LinkAsync("bolus", pump, app);
        await using (var db = Context())
            await db.LinkedRecords.Where(l => l.RecordId == pump.Id).ExecuteUpdateAsync(u => u.SetProperty(l => l.DataSource, pump.DataSource!));

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesBehindConnectorsAsync([carbs.Id], withTheirMeals))
            .Select(copy => copy.Copy).Should().Equal(withTheirMeals ? [app.Id] : []);
    }

    [Fact]
    public async Task The_live_carbs_of_a_meal_are_those_of_its_group()
    {
        var (meal, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var bolus = new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Insulin = 2, CorrelationId = meal };
        CarbIntakeEntity Carbs(Guid? group) => new() { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, CorrelationId = group };
        var (own, gone) = (Carbs(meal), Carbs(meal));
        gone.DeletedAt = Now.UtcDateTime;
        await StoreAsync(bolus, own, gone, Carbs(other), Carbs(null));

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCarbsOfMealAsync(bolus.Id)).Should().Equal(own.Id);
    }

    [Fact]
    public async Task The_live_rows_under_a_key_come_with_their_kind()
    {
        var (live, gone, elsewhere) = (BolusFrom("app", "app-1"), BolusFrom("app", "app-2"), BolusFrom("other", "app-3"));
        await StoreAsync(live, gone, elsewhere);
        await DeleteAsync(gone, byPerson: true);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await keys.GetLiveRowsUnderAsync("app-1")).Should().Equal(new Dictionary<Guid, Type> { [live.Id] = typeof(Core.Models.V4.Bolus) });
        (await keys.GetLiveRowsUnderAsync("app-2")).Should().BeEmpty();
        (await keys.GetLegacyIdAsync(live.Id)).Should().Be("app-1");
        (await keys.GetLegacyIdAsync(gone.Id)).Should().BeNull();
    }

    [Fact]
    public async Task What_was_taken_back_unsent_had_no_document()
    {
        var app = BolusFrom("app", "app-1", kept: null);
        var pump = BolusFrom("pump", "pump-1", kept: null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesOfTakenBackAsync(["app-1"])).Should().ContainSingle()
            .Which.HadDocument.Should().BeFalse();
    }

    /// <summary>Its source corrected the pump's dose, which left the group for it.</summary>
    [Fact]
    public async Task What_a_document_had_stayed_for_is_named_when_it_left_the_group()
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);
        await LeaveAsync(pump);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesOfTakenBackAsync(["app-1"])).Should().Equal(
            new TakenBackCopy(app.Id, "app-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.NoOther));
    }

    /// <summary>Another app's report of the dose has a document, so upstream still holds it, in whatever group the pump's is now.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dose_that_another_copy_was_sent_of_is_held_in_that_copys_document(bool left)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var other = BolusFrom("other-app", "other-1");
        await StoreAsync(app, pump, other);
        await LinkAsync("bolus", left ? [app, pump] : [app, pump, other]);
        await DeleteAsync(app, byPerson: false);
        if (left)
        {
            await LeaveAsync(pump);
            await LinkAsync("bolus", pump, other);
        }

        TakenBackCopy ofPump = new(app.Id, "app-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.AnotherCopys);
        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesOfTakenBackAsync(["app-1"])).Should().BeEquivalentTo(
            left ? new[] { ofPump } : [ofPump, ofPump with { Row = other.Id, HeldIn = CopyHeldIn.ItsOwn }]);
    }

    [Theory]
    [InlineData("was not taken back")]
    [InlineData("is held in the document of another app")]
    [InlineData("is the only report")]
    public async Task A_record_names_no_copy_when_it(string otherwise)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var pulled = BolusFrom(DataSources.NightscoutConnector, "pulled-1", kept: null);
        await StoreAsync(app, pump, pulled);
        await LinkAsync("bolus", otherwise == "is held in the document of another app" ? [app, pump, pulled] : [app, pump]);
        await using (var db = Context())
            await db.LinkedRecords.Where(l => l.RecordId == pulled.Id).ExecuteUpdateAsync(u => u.SetProperty(l => l.DataSource, DataSources.NightscoutConnector));
        if (otherwise != "was not taken back")
            await DeleteAsync(app, byPerson: false);
        if (otherwise == "is the only report")
            await DeleteAsync(pump, byPerson: false);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetCopiesOfTakenBackAsync(["app-1"])).Should().BeEmpty();
    }

    /// <summary>Of two pumps that report the dose, one corrects it. The document is the other's then.</summary>
    [Fact]
    public async Task A_document_that_stayed_for_two_copies_is_not_that_of_one_alone()
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var second = BolusFrom("second-pump", "second-1", kept: null);
        await StoreAsync(app, pump, second);
        await LinkAsync("bolus", app, pump, second);
        await DeleteAsync(app, byPerson: false);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await keys.GetStayedDocumentsAsync([pump.Id])).Should().BeEmpty();
        (await keys.GetStayedDocumentsAsync([pump.Id, second.Id])).Keys.Should().BeEquivalentTo([pump.Id, second.Id]);
    }

    /// <summary>Takes <paramref name="rows"/> out of their groups, as a correction of their source does.</summary>
    private async Task LeaveAsync(params IWriteBackFingerprinted[] rows)
    {
        await using var db = Context();
        await db.ExecuteInTransactionAsync(async ct =>
            await DuplicateGroupPrimaries.LeaveGroupsAsync(db, RecordType.Bolus, [.. rows.Select(r => r.Id)], ct));
    }

    /// <summary>A correction takes the pump's dose out of the group that names the app's document, and whatever group it joins.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_document_that_stayed_for_a_copy_follows_it_out_of_its_group(bool joinsAnother, bool leavesThatToo)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var second = BolusFrom("second-pump", "second-1", kept: null);
        await StoreAsync(app, pump, second);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);
        await LeaveAsync(pump);
        if (joinsAnother)
            await LinkAsync("bolus", second, pump);
        if (leavesThatToo)
            await LeaveAsync(pump);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await StayedForAsync(keys, pump)).Should().Equal("app-1");
        (await StayedForAsync(keys, second)).Should().Equal(joinsAnother && !leavesThatToo ? ["app-1"] : []);
        (await keys.GetSentRowsAsync([pump.Id])).Should().Equal(pump.Id);
        (await keys.GetHeldCopyKeyAsync(pump.Id)).Should().BeNull("the app can send its own dose again, which is another one now");

        await DeleteAsync(pump, byPerson: false);
        (await DeletedAsync(pump)).Select(d => d.Document).Should().Equal(joinsAnother && !leavesThatToo ? [] : [Own("app-1")]);
        await keys.RecordRemovalAsync("app-1", () => Task.FromResult(true));
        (await DeletedAsync(pump)).Should().BeEmpty();
    }

    /// <summary>The pump's dose is corrected onto that of another app, which upstream holds. The document it had left is of neither.</summary>
    [Theory]
    [InlineData(Sent, true)]
    [InlineData(WriteBackFingerprint.OnlyCarried + Sent, false)]
    [InlineData(null, false)]
    public async Task A_document_left_behind_goes_with_its_row_when_the_copy_that_stays_has_its_own(string? keptByOther, bool goes)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var other = BolusFrom("other-app", "other-1", keptByOther);
        await StoreAsync(app, pump, other);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);
        await LeaveAsync(pump);
        await LinkAsync("bolus", other, pump);
        (await DeletedAsync(pump, other)).Should().BeEmpty("both are live");

        await DeleteAsync(pump, byPerson: false);

        (await DeletedAsync(other)).Should().BeEmpty();
        (await DeletedAsync(pump)).Select(d => d.Document).Should().Equal(goes ? [Own("app-1")] : []);
    }

    /// <summary>A new report of the dose is written in place of a document whose copies the writer's clamp hides.</summary>
    [Fact]
    public async Task A_document_stayed_for_a_dose_that_a_clamped_writer_reports_again()
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var again = BolusFrom("app", "app-2", kept: null);
        await StoreAsync(app, pump, again);
        await LinkAsync("bolus", app, pump, again);
        await DeleteAsync(app, byPerson: false);
        var clamp = new CategoryReadContext();
        clamp.ClampMemberHistory();
        var clamped = new DecomposedTreatmentKeys(new SuppliedContextFactory(() => Context().ReadingFrom(reader: clamp)), _time);

        (await clamped.GetSentRowsAsync([again.Id])).Should().Equal(again.Id);
    }

    /// <summary>The app's document stays that of the copy left in the group, and two that leave together are not both written onto it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_document_that_stayed_for_two_copies_follows_one_of_them(bool bothLeave)
    {
        var app = BolusFrom("app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: null);
        var second = BolusFrom("second-pump", "second-1", kept: null);
        await StoreAsync(app, pump, second);
        await LinkAsync("bolus", app, pump, second);
        await DeleteAsync(app, byPerson: false);

        await LeaveAsync(bothLeave ? [second, pump] : [pump]);

        var keys = new DecomposedTreatmentKeys(Contexts(), _time);
        string[] ofThePump = await StayedForAsync(keys, pump);
        string[] ofTheSecond = await StayedForAsync(keys, second);
        ofThePump.Concat(ofTheSecond).Should().Equal("app-1");
        if (!bothLeave)
            ofTheSecond.Should().Equal("app-1");
    }

    private static async Task<string[]> StayedForAsync(DecomposedTreatmentKeys keys, IWriteBackFingerprinted row) =>
        [.. (await keys.GetStayedDocumentsAsync([row.Id])).Values.SelectMany(stayed => stayed).Select(document => document.Id)];

    [Theory]
    [InlineData("never sent")]
    [InlineData("pulled")]
    [InlineData("its key is live again")]
    [InlineData("restored")]
    public async Task A_copy_left_behind_leaves_no_document_when(string otherwise)
    {
        var app = BolusFrom(otherwise == "pulled" ? DataSources.NightscoutConnector : "app", "app-1", otherwise == "never sent" ? null : Sent);
        var pump = BolusFrom("pump", "pump-1", kept: null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);
        await LeaveAsync(pump);
        if (otherwise == "its key is live again")
            await StoreAsync(BolusFrom("app", "app-1", kept: null));
        if (otherwise == "restored")
        {
            await using var db = Context();
            await db.Boluses.IncludingDeleted().Where(b => b.Id == app.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.DeletedAt, (DateTime?)null));
        }

        (await StayedForAsync(new DecomposedTreatmentKeys(Contexts(), _time), pump)).Should().BeEmpty();
        await DeleteAsync(pump, byPerson: false);
        (await DeletedAsync(pump)).Select(d => d.Document).Should().Equal(
            otherwise == "its key is live again" ? [Own("app-1")] : Array.Empty<SentDocument>());
    }

    /// <summary>What Nocturne inferred beside a change a person logged stays when they delete it, and was never sent.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, DataSources.SensorSessionInference)]
    [InlineData(false, "pump")]
    public async Task An_inferred_copy_keeps_no_document(bool inferred, string? source)
    {
        DeviceEventEntity Change(string? legacyId) =>
            new() { Id = Guid.CreateVersion7(), TenantId = _tenant, Timestamp = Now.UtcDateTime, EventType = "SensorStart", LegacyId = legacyId };
        var logged = Change("logged");
        logged.WriteBackSentFingerprint = Sent;
        var beside = Change(null);
        (beside.IsInferred, beside.DataSource) = (inferred, source);
        await StoreAsync(logged, beside);
        await LinkAsync("deviceevent", logged, beside);
        await using (var db = Context())
        {
            await db.DeviceEvents.Where(e => e.Id == logged.Id).ExecuteUpdateAsync(u => u
                .SetProperty(e => e.DeletedAt, Now.UtcDateTime)
                .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), true));
        }

        var reported = source == "pump";

        (await DeletedAsync(logged)).Select(d => d.Document).Should().Equal(reported ? [] : [Own("logged")]);
        (await new DecomposedTreatmentKeys(Contexts(), _time).GetRowsWithLiveCopiesAsync([logged.Id])).Should().Equal(reported ? [logged.Id] : Array.Empty<Guid>());
    }

    [Theory]
    [InlineData("sent by its own send")]
    [InlineData("its key is live again")]
    [InlineData("pulled")]
    public async Task A_document_does_not_stay_for_a_copy_when(string otherwise)
    {
        var app = BolusFrom(otherwise == "pulled" ? DataSources.NightscoutConnector : "app", "app-1");
        var pump = BolusFrom("pump", "pump-1", kept: otherwise == "sent by its own send" ? Sent : null);
        await StoreAsync(app, pump);
        await LinkAsync("bolus", app, pump);
        await DeleteAsync(app, byPerson: false);
        if (otherwise == "its key is live again")
            await StoreAsync(BolusFrom("app", "app-1", kept: null));

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetHeldCopyKeyAsync(pump.Id)).Should().BeNull();
    }

    /// <summary>The halves of a meal can hold different ids and be sent as one document, which still holds the live half.</summary>
    [Fact]
    public async Task A_deleted_bolus_names_no_copy_while_the_carbs_asked_about_with_it_are_live()
    {
        var bolus = Row("bolus", "meal");
        bolus.WriteBackSentFingerprint = Sent;
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, LegacyId = "carbs" };
        await StoreAsync(bolus, carbs);
        await DeleteAsync(bolus);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await keys.GetDeletedDocumentsAsync([bolus.Id, carbs.Id], asOneDocument: true)).Should().BeEmpty();
        (await keys.GetDeletedDocumentsAsync([bolus.Id], asOneDocument: true)).Select(d => d.Document).Should().Equal(Own("meal"));
    }

    /// <summary>
    /// The document of a meal is found by its bolus, so the bolus keeps the send while the carbs it carried are live. One
    /// sent as half of its id names no legacy id.
    /// </summary>
    [Theory]
    [InlineData("meal")]
    [InlineData(null)]
    public async Task A_bolus_deleted_during_the_send_of_its_meal_keeps_the_send_beside_its_live_carbs(string? sentUnder)
    {
        var bolus = Row("bolus", "meal");
        var carbs = new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Carbs = 30, LegacyId = "carbs" };
        await StoreAsync(bolus, carbs);
        await DeleteAsync(bolus);
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        await keys.RecordSentAsync([new WriteBackSentRecord(sentUnder, bolus.Id, [Sent]) { Rows = [bolus.Id, carbs.Id] }]);

        (await keys.GetSentRowsAsync([carbs.Id])).Should().Equal(carbs.Id);
        (await keys.GetSentDeletedRowsAsync([bolus.Id])).Should().Equal(bolus.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_span_deleted_during_its_send_names_the_copy_unless_a_live_span_holds_its_id(bool storedAgain)
    {
        StateSpanEntity Span() => new()
        {
            Id = Guid.CreateVersion7(),
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = Now.UtcDateTime,
            LegacyId = "span",
        };
        var span = Span();
        await StoreAsync(span);
        await using (var db = Context())
        {
            await db.StateSpans.Where(s => s.Id == span.Id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.DeletedAt, Now.UtcDateTime)
                .SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), true));
        }
        if (storedAgain)
            await StoreAsync(Span());
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        await keys.RecordSentAsync([new WriteBackSentRecord("span", span.Id, [Sent])]);

        (await keys.GetDeletedDocumentsAsync([span.Id])).Select(d => d.Document).Should().Equal(storedAgain ? [] : [Own("span")]);
    }

    /// <summary>A person's delete reports none of the copies that the history clamp hid from them.</summary>
    [Theory]
    [InlineData(DataSources.NightscoutConnector, Sent, true)]
    [InlineData(DataSources.NightscoutConnector, WriteBackFingerprint.OnlyCarried + Sent, false)]
    [InlineData("app", Sent, true)]
    public async Task A_delete_names_the_documents_of_the_copies_it_does_not_report(string source, string kept, bool goes)
    {
        var shown = BolusFrom("pump", "shown", kept: null);
        var unreported = BolusFrom(source, "unreported", kept);
        await StoreAsync(shown, unreported);
        await LinkAsync("bolus", shown, unreported);
        await DeleteAsync(shown);
        await DeleteAsync(unreported);

        (await DeletedAsync(shown)).Should().Equal(
            goes ? [new DeletedDocument(shown.Id, source == "app" ? Own("unreported") : Original("unreported"), false)] : Array.Empty<DeletedDocument>());
    }

    /// <summary>Carbs entered in Nocturne can hold an empty legacy id. They count as sent, and name no document.</summary>
    [Fact]
    public async Task A_sent_row_with_an_empty_legacy_id_is_sent_and_names_no_document()
    {
        var row = BolusFrom("app", "");
        await StoreAsync(row);

        (await new DecomposedTreatmentKeys(Contexts(), _time).GetSentRowsAsync([row.Id])).Should().Equal(row.Id);
        await DeleteAsync(row);
        (await DeletedAsync(row)).Should().BeEmpty();
    }

    /// <summary>What the clamp hides decides here, and none of it is answered to the reader.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reader_whose_history_is_clamped_is_named_the_same_documents(bool heldLiveBeforeTheClamp)
    {
        var deleted = BolusFrom("app", "record");
        await StoreAsync(deleted);
        await DeleteAsync(deleted);
        if (heldLiveBeforeTheClamp)
            await StoreAsync(BolusFrom("app", "record", kept: null));
        var clamp = new CategoryReadContext();
        clamp.ClampMemberHistory();
        var clamped = new DecomposedTreatmentKeys(new SuppliedContextFactory(() => Context().ReadingFrom(reader: clamp)), _time);

        (await clamped.GetDeletedDocumentsAsync([deleted.Id])).Should().Equal(new DeletedDocument(deleted.Id, Own("record"), heldLiveBeforeTheClamp));
    }

    /// <summary>
    /// An upstream edit a pull applies is kept as what upstream holds, but Nocturne wrote none of it, so a row
    /// whose edit upstream refused still holds no send upstream accepted, and one that held one still does. A row
    /// that held nothing, as one the edit wrote in another table, takes what the record held.
    /// </summary>
    [Theory]
    [InlineData("sgv")]
    [InlineData("span")]
    [InlineData("bolus")]
    [InlineData("sleep")]
    public async Task An_applied_upstream_edit_leaves_whether_upstream_accepted_a_send(string table)
    {
        const string applied = "applied-upstream-edit";
        var refused = Row(table, "refused");
        var accepted = Row(table, "accepted");
        var written = Row(table, "written");
        await StoreAsync(refused, accepted, written);
        var keys = Keys(table);
        await keys.RecordSendingAsync([new WriteBackSentRecord("refused", null, [Sent], Replaced)]);
        await keys.RecordSentAsync([new WriteBackSentRecord("accepted", null, [Sent])]);

        await keys.RecordAppliedAsync(
        [
            new WriteBackSentRecord("refused", null, [applied]),
            new WriteBackSentRecord("accepted", null, [applied], RecordAccepted: true),
            new WriteBackSentRecord("written", null, [applied], RecordAccepted: true),
        ]);

        var keptRefused = await KeptAsync(table, refused);
        WriteBackFingerprint.SendAccepted(keptRefused).Should().BeFalse();
        WriteBackFingerprint.Sends(keptRefused!).First().Should().Equal(applied);
        var keptAccepted = await KeptAsync(table, accepted);
        WriteBackFingerprint.SendAccepted(keptAccepted).Should().BeTrue();
        WriteBackFingerprint.Sends(keptAccepted!).First().Should().Equal(applied);
        var keptWritten = await KeptAsync(table, written);
        WriteBackFingerprint.SendAccepted(keptWritten).Should().BeTrue();
        WriteBackFingerprint.Sends(keptWritten!).Should().ContainSingle().Which.Should().Equal(applied);
    }

    /// <summary>
    /// A sleep session is replaced by a delete and an insert that carries over what it keeps. A stamp under way
    /// when it is replaced commits first, so what the stamp writes is what is carried over.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sleep_session_replaced_while_a_stamp_is_under_way_carries_over_what_the_stamp_writes(bool byUpdate)
    {
        var row = (SleepSessionEntity)Row("sleep", "night");
        row.WriteBackSentFingerprint = Earlier;
        await StoreAsync(row);

        Task<SleepSession?> replace;
        await using (var stamp = Context())
        {
            await using var transaction = await stamp.Database.BeginTransactionAsync();
            await WriteBackSentStamp.LockAsync(stamp, CancellationToken.None);
            await stamp.SleepSessions.Where(s => s.Id == row.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.WriteBackSentFingerprint, Sent));
            var repository = new SleepSessionRepository(Contexts(), _time);
            var session = new SleepSession
            {
                Id = row.Id.ToString(),
                StartTime = row.StartTime,
                EndTime = row.EndTime.AddMinutes(30),
                Source = Nocturne.Core.Models.V4.ActivityRouting.SleepSessionSource,
                OriginalId = "night",
            };
            replace = byUpdate ? repository.UpdateSessionAsync(row.Id, session) : Upsert(repository, session);
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await transaction.CommitAsync();
        }

        (await replace).Should().NotBeNull();
        (await KeptAsync("sleep", row)).Should().Be(Sent);

        static async Task<SleepSession?> Upsert(SleepSessionRepository repository, SleepSession session) =>
            await repository.UpsertSessionAsync(session);
    }

    private static NoteEntity Note(string legacyId) =>
        new() { Id = Guid.CreateVersion7(), Timestamp = Now.UtcDateTime, Text = "note", LegacyId = legacyId };

    private static LegacyIdHandover Handover(IWriteBackFingerprinted bolus, string from, string to) =>
        new(typeof(Nocturne.Core.Models.V4.Bolus), bolus.Id, from, to);

    /// <summary>
    /// A stamp of the record a row leaves is under way when the row is handed over. It commits first, so what it
    /// writes on the row is cleared with the rest.
    /// </summary>
    [Fact]
    public async Task A_row_handed_over_while_a_stamp_is_under_way_keeps_nothing_the_stamp_writes()
    {
        var row = Row("bolus", "old");
        await StoreAsync(row, Note("old"));

        Task<IReadOnlySet<Guid>> handOver;
        await using (var stamp = Context())
        {
            await using var transaction = await stamp.Database.BeginTransactionAsync();
            await WriteBackSentStamp.LockAsync(stamp, CancellationToken.None);
            await stamp.Boluses.Where(b => b.Id == row.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.WriteBackSentFingerprint, Sent));
            handOver = new DecomposedTreatmentKeys(Contexts(), _time).HandOverAsync([Handover(row, "old", "new")]);
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await transaction.CommitAsync();
        }

        (await handOver).Should().Equal(row.Id);
        (await KeptAsync("bolus", row)).Should().BeNull();
    }

    /// <summary>
    /// Another writer stores a row under a new id between the read and the save. The row that was to take that id
    /// stays, and the other row is handed over, unless its id is taken in the same way before the second save.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_new_id_taken_before_the_save_leaves_its_row_under_the_old_id(int taken)
    {
        var (first, second) = (Row("bolus", "old-1"), Row("bolus", "old-2"));
        await StoreAsync(first, second, Note("old-1"), Note("old-2"));
        var stored = 0;
        var rival = new BeforeStatement(BeforeStatement.WriteOf("boluses"), taken, async () =>
        {
            var row = (BolusEntity)Row("bolus", $"new-{++stored}");
            row.TenantId = _tenant;
            await using var db = Context();
            db.Add(row);
            await db.SaveChangesAsync();
        }, readers: true);
        var keys = new DecomposedTreatmentKeys(new SuppliedContextFactory(() => Context(rival)), _time);

        var moved = await keys.HandOverAsync([Handover(first, "old-1", "new-1"), Handover(second, "old-2", "new-2")]);

        rival.Fired.Should().Be(taken);
        moved.Should().BeEquivalentTo(taken == 1 ? [second.Id] : Array.Empty<Guid>());
        await using var check = Context();
        var ids = await check.Boluses.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.LegacyId);
        ids[first.Id].Should().Be("old-1");
        ids[second.Id].Should().Be(taken == 1 ? "new-2" : "old-2");
    }
}
