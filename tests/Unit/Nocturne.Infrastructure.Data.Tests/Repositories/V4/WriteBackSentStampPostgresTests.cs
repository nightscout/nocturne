using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// What write-back sent is kept on the live rows of the record it sent, or on a treatment's own row deleted during
/// the send, and on no others, on PostgreSQL under the runtime role: over the tables an entry, an activity and a treatment are stored in.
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
        foreach (var other in (IWriteBackFingerprinted[])[neighbour, unnamed, deleted])
            (await KeptAsync(table, other)).Should().BeNull();
        _statements.Sql.Should().Contain(s => s.Contains("pg_advisory_xact_lock", StringComparison.Ordinal),
            "two sends of one record would otherwise each write over what the other added");
    }

    public static TheoryData<string> KeyedTables => ["sgv", "mbg", "cal", "span", "heart rate", "steps", "sleep"];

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

        (await keys.GetSentKeysAsync(["named", uuid.Contains('-') ? uuid.ToUpperInvariant() : uuid, own.Id.ToString(), "never", "refused", "deleted"]))
            .Should().BeEquivalentTo(["named", uuid, own.Id.ToString()]);
        (await keys.GetSentKeysAsync([named.Id.ToString()])).Should().Equal(["named"], "a V4 delete names the row, and upstream its legacy id");
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    [InlineData("span")]
    [InlineData("heart rate")]
    [InlineData("steps")]
    [InlineData("sleep")]
    public async Task A_record_the_Nightscout_connector_pulled_has_no_key_to_delete(string table)
    {
        var row = Row(table, "pulled");
        row.WriteBackSentFingerprint = Sent;
        await StoreAsync(row);
        await using (var db = Context())
        {
            db.Attach(row);
            db.Entry(row).Property(table == "span" ? "Source" : "DataSource").CurrentValue = DataSources.NightscoutConnector;
            await db.SaveChangesAsync();
        }

        (await ((IWriteBackSentKeys)Keys(table)).GetSentKeysAsync(["pulled"])).Should().BeEmpty();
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
        (await KeptAsync("carbs", carbs)).Should().Be(Sent);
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
        var granted = Of("granted");
        await StoreAsync([own, refused, .. others, carbs, calculation, sentCalculation, grantedCalculation, granted]);
        await using (var db = await Contexts().CreateAsync())
        {
            await db.Boluses.Where(b => b.Id == granted.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.WriterGrantId, Guid.CreateVersion7()));
            await db.BolusCalculations.Where(c => c.Id == grantedCalculation.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.WriterGrantId, Guid.CreateVersion7()));
        }

        var answered = await new DecomposedTreatmentKeys(Contexts(), _time)
            .GetConnectorsOwnRowsAsync([own.Id, refused.Id, carbs.Id, calculation.Id, sentCalculation.Id, grantedCalculation.Id, granted.Id, .. others.Select(o => o.Id)]);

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
        (await new DecomposedTreatmentKeys(Contexts(), _time).GetDeletedSentKeysAsync([replaced.Id])).Should().BeEmpty();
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

    [Fact]
    public async Task The_copies_a_deleted_treatment_left_are_those_a_person_deleted_and_upstream_accepted()
    {
        var byPerson = Row("bolus", "by-person");
        var bySystem = Row("bolus", "by-system");
        var neverAccepted = Row("bolus", "never-accepted");
        var pulled = (BolusEntity)Row("bolus", "pulled");
        pulled.DataSource = Nocturne.Core.Constants.DataSources.NightscoutConnector;
        var unkeyed = Row("bolus", null);
        var storedAgain = Row("bolus", "stored-again");
        var notAsked = Row("bolus", "not-asked");
        foreach (var row in (IWriteBackFingerprinted[])[byPerson, bySystem, pulled, unkeyed, storedAgain, notAsked])
            row.WriteBackSentFingerprint = Sent;
        IWriteBackFingerprinted[] rows = [byPerson, bySystem, neverAccepted, pulled, unkeyed, storedAgain, notAsked];
        await StoreAsync(rows);
        foreach (var row in rows)
            await DeleteAsync(row, byPerson: row != bySystem);
        await StoreAsync(Row("bolus", "stored-again"));
        var keys = new DecomposedTreatmentKeys(Contexts(), _time);

        (await keys.GetDeletedSentKeysAsync([.. rows.Where(r => r != notAsked).Select(r => r.Id)]))
            .Should().BeEquivalentTo("by-person", unkeyed.Id.ToString());
        (await keys.GetDeletedSentKeysAsync([])).Should().BeEmpty();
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

        (await keys.GetDeletedSentKeysAsync([bolus.Id, carbs.Id])).Should().BeEmpty();
        (await keys.GetDeletedSentKeysAsync([bolus.Id])).Should().Equal("meal");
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

        (await keys.GetDeletedSentKeysAsync([span.Id])).Should().BeEquivalentTo(storedAgain ? [] : ["span"]);
    }

    /// <summary>The clamp can hide a live row that holds the id.</summary>
    [Fact]
    public async Task A_reader_whose_history_is_clamped_is_named_no_copy()
    {
        var deleted = Row("bolus", "record");
        ((BolusEntity)deleted).Timestamp = DateTime.UtcNow;
        deleted.WriteBackSentFingerprint = Sent;
        await StoreAsync(deleted);
        await DeleteAsync(deleted);
        var clamp = new CategoryReadContext();
        clamp.ClampMemberHistory();
        var clamped = new DecomposedTreatmentKeys(new SuppliedContextFactory(() => Context().ReadingFrom(reader: clamp)), _time);

        (await clamped.GetDeletedSentKeysAsync([deleted.Id])).Should().BeEmpty();
        (await new DecomposedTreatmentKeys(Contexts(), _time).GetDeletedSentKeysAsync([deleted.Id])).Should().Equal("record");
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
