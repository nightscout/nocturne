using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A record its source reports with other values under another sync key, written onto its stored row. A change that
/// does not name one row, or whose new key is taken, changes nothing.
/// </summary>
/// <remarks>SQLite, whose partial unique index on the sync key covers live rows only, as the one in PostgreSQL does.</remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "Deduplication")]
public sealed class ReplaceChangedRecordsTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private const string OldKey = "glooko_old";
    private const string NewKey = "glooko_new";

    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Noon = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly NocturneDbContext _linkerContext;
    private readonly RecordingRecordChanges _changes = new();
    private readonly Commits _commits = new();
    private readonly BolusRepository _boluses;
    private readonly CarbIntakeRepository _carbs;

    public ReplaceChangedRecordsTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant, interceptors: _commits);
        _context = _db.CreateContext();
        _context.TenantId = Tenant;
        _linkerContext = _db.CreateContext();
        _linkerContext.TenantId = Tenant;
        DuplicateLinker linker = DeduplicationModules.Linker(_linkerContext.AsFactory());
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new SystemAuditContext();
        _boluses = new BolusRepository(factory, linker, audit, NullLogger<BolusRepository>.Instance, _changes);
        _carbs = new CarbIntakeRepository(factory, linker, audit, NullLogger<CarbIntakeRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _linkerContext.Dispose();
        _db.Dispose();
    }

    private static Bolus Bolus(string key, double insulin, string? source = Source, Guid? correlationId = null) => new()
    {
        Timestamp = Noon,
        Insulin = insulin,
        DataSource = source,
        LegacyId = key,
        SyncIdentifier = key,
        CorrelationId = correlationId,
        Device = source is null ? "Trio" : null,
    };

    /// <summary>A change of a row that held 6 units when it was read.</summary>
    private static ChangedRecord<Bolus> Change(Bolus record, params string[] storedKeys) => new(storedKeys, 6, record);

    private Task StoreAsync(params Bolus[] boluses) => _boluses.BulkCreateAsync(boluses, WriteOrigin.Backfill);

    private Task<BulkWrite<Bolus>> ReplaceAsync(params ChangedRecord<Bolus>[] changes) =>
        _boluses.ReplaceChangedAsync(Source, changes, WriteOrigin.Live);

    private Task<List<BolusEntity>> RowsAsync() =>
        _context.Boluses.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Insulin).ToListAsync();

    private async Task<IEnumerable<double>> ShownAsync() =>
        (await _boluses.GetAsync(Noon.AddHours(-1), Noon.AddHours(1), null, null)).Select(bolus => bolus.Insulin);

    private Task DeleteAsync(string key, bool byUser) =>
        _context.Boluses.Where(row => row.SyncIdentifier == key).ExecuteUpdateAsync(row => row
            .SetProperty(r => r.DeletedAt, Noon.AddDays(1))
            .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), byUser));

    [Fact]
    public async Task The_row_keeps_its_id_legacy_id_and_correlation_and_takes_the_amount_and_the_new_key()
    {
        var correlationId = Guid.CreateVersion7();
        await StoreAsync(Bolus(OldKey, 6, correlationId: correlationId));
        var stored = (await RowsAsync()).Single();

        var changed = await ReplaceAsync(Change(Bolus(NewKey, 1.5, correlationId: Guid.CreateVersion7()), OldKey));

        changed.Select(bolus => (bolus.Id, bolus.Insulin)).Should().Equal((stored.Id, 1.5));
        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        (row.Id, row.LegacyId, row.SyncIdentifier, row.Insulin, row.CorrelationId)
            .Should().Be((stored.Id, OldKey, NewKey, 1.5, (Guid?)correlationId));
    }

    /// <summary>The new record names no group when the dose is 0 or unknown now, and the meal stays one treatment.</summary>
    [Fact]
    public async Task The_carbs_of_a_bolus_take_the_new_key_too_and_stay_in_its_group()
    {
        var correlationId = Guid.CreateVersion7();
        CarbIntake Carbs(string key, Guid? group = null) => new()
        {
            Timestamp = Noon,
            Carbs = 30,
            DataSource = Source,
            LegacyId = key,
            SyncIdentifier = key,
            CorrelationId = group,
        };
        await _carbs.BulkCreateAsync([Carbs(OldKey, correlationId)], WriteOrigin.Backfill);

        await _carbs.ReplaceChangedAsync(
            Source, [new ChangedRecord<CarbIntake>([OldKey], 30, Carbs(NewKey))], WriteOrigin.Backfill);
        await _carbs.BulkCreateAsync([Carbs(NewKey)], WriteOrigin.Backfill);

        var row = (await _context.CarbIntakes.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        (row.LegacyId, row.SyncIdentifier, row.CorrelationId).Should().Be((OldKey, NewKey, (Guid?)correlationId));
    }

    [Fact]
    public async Task A_row_from_before_the_sync_key_is_found_by_its_legacy_id()
    {
        var old = Bolus(OldKey, 6);
        old.SyncIdentifier = null;
        await StoreAsync(old);

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().ContainSingle();

        (await RowsAsync()).Should().ContainSingle().Which.SyncIdentifier.Should().Be(NewKey);
    }

    /// <summary>The publish of the same answer follows the change, and holds the changed bolus and a new one.</summary>
    [Fact]
    public async Task A_publish_of_the_same_key_after_the_change_adds_only_the_new_bolus()
    {
        await StoreAsync(Bolus(OldKey, 6));
        var changed = Bolus(NewKey, 1.5);
        await ReplaceAsync(Change(changed, OldKey));

        await StoreAsync(changed, Bolus("glooko_other", 4));

        (await RowsAsync()).Select(row => (row.SyncIdentifier, row.Insulin))
            .Should().Equal((NewKey, 1.5), ("glooko_other", 4));
    }

    [Fact]
    public async Task A_new_key_that_a_live_row_holds_leaves_both_rows()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus(NewKey, 1.5));

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();

        (await RowsAsync()).Select(row => (row.SyncIdentifier, row.Insulin)).Should().Equal((NewKey, 1.5), (OldKey, 6));
    }

    /// <summary>
    /// The unique index would let the change through, since it covers live rows only. A person deleted the bolus with
    /// that amount, so neither the change nor the publish after it brings the bolus back.
    /// </summary>
    [Fact]
    public async Task A_new_key_that_a_person_deleted_leaves_the_stored_row_as_it_was()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus(NewKey, 1.5));
        await DeleteAsync(NewKey, byUser: true);

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();
        await StoreAsync(Bolus(NewKey, 1.5));

        (await RowsAsync()).Select(row => (row.SyncIdentifier, row.Insulin, Live: row.DeletedAt == null))
            .Should().Equal((NewKey, 1.5, false), (OldKey, 6, true));
    }

    [Fact]
    public async Task A_new_key_on_a_row_the_system_deleted_does_not_stop_the_change()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus(NewKey, 1.5));
        await DeleteAsync(NewKey, byUser: false);

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().ContainSingle();

        (await RowsAsync()).Where(row => row.DeletedAt == null).Should().ContainSingle()
            .Which.LegacyId.Should().Be(OldKey);
    }

    [Fact]
    public async Task A_row_that_a_person_deleted_is_not_changed()
    {
        await StoreAsync(Bolus(OldKey, 6));
        await DeleteAsync(OldKey, byUser: true);

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();

        (await RowsAsync()).Should().ContainSingle().Which.Insulin.Should().Be(6);
    }

    /// <summary>The row was read with 6 units, and a person corrected it before the change was written.</summary>
    [Fact]
    public async Task An_edit_between_the_read_and_the_write_stays()
    {
        await StoreAsync(Bolus(OldKey, 6));
        await _context.Boluses.ExecuteUpdateAsync(row => row.SetProperty(r => r.Insulin, 4d));
        _context.ChangeTracker.Clear();

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();

        (await RowsAsync()).Select(row => (row.SyncIdentifier, row.Insulin)).Should().Equal((OldKey, 4));
    }

    [Fact]
    public async Task A_carbs_row_edited_since_it_was_read_stays()
    {
        CarbIntake Carbs(string key, double carbs) => new()
        {
            Timestamp = Noon,
            Carbs = carbs,
            DataSource = Source,
            LegacyId = key,
            SyncIdentifier = key,
        };
        await _carbs.BulkCreateAsync([Carbs(OldKey, 45)], WriteOrigin.Backfill);

        (await _carbs.ReplaceChangedAsync(
            Source, [new ChangedRecord<CarbIntake>([OldKey], 30, Carbs(NewKey, 30))], WriteOrigin.Backfill)).Should().BeEmpty();

        var row = (await _context.CarbIntakes.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        (row.SyncIdentifier, row.Carbs).Should().Be((OldKey, 45d));
    }

    [Fact]
    public async Task A_row_of_another_source_is_not_changed()
    {
        await StoreAsync(Bolus(OldKey, 6, DataSources.TidepoolConnector));

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();

        (await RowsAsync()).Should().ContainSingle().Which.Insulin.Should().Be(6);
    }

    [Fact]
    public async Task A_change_that_names_two_rows_changes_neither()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus("glooko_other", 4));

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey, "glooko_other"))).Should().BeEmpty();

        (await RowsAsync()).Select(row => row.Insulin).Should().Equal(4, 6);
    }

    [Fact]
    public async Task Two_changes_of_one_row_change_nothing()
    {
        await StoreAsync(Bolus(OldKey, 6));

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey), Change(Bolus("glooko_other", 4), OldKey)))
            .Should().BeEmpty();

        (await RowsAsync()).Should().ContainSingle().Which.Insulin.Should().Be(6);
    }

    [Fact]
    public async Task Two_changes_to_one_new_key_change_neither_row()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus("glooko_other", 4));

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey), Change(Bolus(NewKey, 1.5), "glooko_other") with { StoredAmount = 4 }))
            .Should().BeEmpty();

        (await RowsAsync()).Select(row => row.Insulin).Should().Equal(4, 6);
    }

    [Fact]
    public async Task The_audit_log_names_the_source_as_the_one_that_changed_the_rows()
    {
        await StoreAsync(Bolus(OldKey, 6));
        await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey));

        var entry = (await _context.Set<MutationAuditLogEntity>().AsNoTracking()
                .Where(row => row.Action == "source_change").ToListAsync())
            .Should().ContainSingle().Subject;
        entry.AuthType.Should().Be(SystemAuditContext.SystemAuthType);
        entry.EntityId.Should().BeNull();
        entry.ChangesJson.Should().Contain($"data_source={Source}").And.Contain("\"count\":1");
    }

    [Fact]
    public async Task A_new_key_that_the_block_of_an_erased_record_holds_leaves_the_stored_row_as_it_was()
    {
        await StoreAsync(Bolus(OldKey, 6));
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = Tenant,
            RecordTable = _context.Model.FindEntityType(typeof(BolusEntity))!.GetTableName()!,
            KeyKind = RecreationBlockKind.SyncKey,
            Key = SoftDeleteDedupExtensions.SyncKey(Source, NewKey)!,
            DataSource = Source,
            DeletedAt = Noon,
        });
        await _context.SaveChangesAsync();

        (await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey))).Should().BeEmpty();

        (await RowsAsync()).Should().ContainSingle().Which.SyncIdentifier.Should().Be(OldKey);
    }

    /// <summary>A client holds the upload as the one dose until the change parts the two.</summary>
    [Fact]
    public async Task Clients_are_told_of_the_changed_row_and_of_the_copy_that_shows_again()
    {
        await StoreAsync(Bolus(OldKey, 6));
        await StoreAsync(Bolus("upload", 6, source: null));
        var rows = await RowsAsync();
        _changes.Clear();

        await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey));

        _changes.Changes.SelectMany(change => change.Updated).Cast<Bolus>().Select(bolus => (bolus.Id, bolus.Insulin))
            .Should().BeEquivalentTo(rows.Select(row => (row.Id, row.SyncIdentifier == OldKey ? 1.5 : 6)));
    }

    /// <summary>The upload was deleted with nothing shown in its place, and the changed row still matches it.</summary>
    [Fact]
    public async Task A_deleted_copy_does_not_keep_a_changed_row_hidden_in_its_group()
    {
        await StoreAsync(Bolus("upload", 2.5, source: null));
        await StoreAsync(Bolus(OldKey, 2.5));
        await DeleteAsync("upload", byUser: true);
        (await ShownAsync()).Should().BeEmpty();

        await ReplaceAsync(Change(Bolus(NewKey, 2.48), OldKey) with { StoredAmount = 2.5 });

        (await ShownAsync()).Should().Equal(2.48);
    }

    /// <summary>The upload is a copy of the first amount, so it was hidden or hid the bolus of Glooko.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_from_another_source_that_no_longer_matches_shows_again(bool uploadFirst)
    {
        var upload = Bolus("upload", 6, source: null);
        await StoreAsync(uploadFirst ? upload : Bolus(OldKey, 6));
        await StoreAsync(uploadFirst ? Bolus(OldKey, 6) : upload);
        (await ShownAsync()).Should().Equal(6);

        await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey));

        (await ShownAsync()).Should().BeEquivalentTo(new[] { 1.5, 6 });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_from_another_source_that_matches_now_is_shown_once(bool uploadFirst)
    {
        var upload = Bolus("upload", 1.5, source: null);
        await StoreAsync(uploadFirst ? upload : Bolus(OldKey, 6));
        await StoreAsync(uploadFirst ? Bolus(OldKey, 6) : upload);
        (await ShownAsync()).Should().HaveCount(2);

        await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey));

        (await ShownAsync()).Should().Equal(1.5);
    }

    [Fact]
    public async Task A_copy_from_another_source_that_still_matches_stays_one_dose()
    {
        await StoreAsync(Bolus("upload", 2.5, source: null));
        await StoreAsync(Bolus(OldKey, 2.5));

        await ReplaceAsync(Change(Bolus(NewKey, 2.48), OldKey) with { StoredAmount = 2.5 });

        (await ShownAsync()).Should().ContainSingle();
        (await RowsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_removed_bolus_stays_in_the_database_and_is_stored_again_when_its_source_sends_it_again()
    {
        await StoreAsync(Bolus(OldKey, 4), Bolus("glooko_other", 9));
        var read = (await _boluses.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();

        (await _boluses.DeleteUnchangedAsync(Source, read, WriteOrigin.Backfill)).Should().BeTrue();

        (await ShownAsync()).Should().Equal(9);
        (await RowsAsync()).Should().HaveCount(2);
        await StoreAsync(Bolus(OldKey, 4));
        (await ShownAsync()).Should().BeEquivalentTo(new double[] { 4, 9 });
    }

    [Theory]
    [InlineData(Source, 5)]
    [InlineData(DataSources.TidepoolConnector, 4)]
    public async Task A_bolus_that_was_edited_since_it_was_read_or_is_of_another_source_is_not_removed(string source, double readAs)
    {
        await StoreAsync(Bolus(OldKey, 4));
        var read = (await _boluses.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();
        read.Insulin = readAs;

        (await _boluses.DeleteUnchangedAsync(source, read, WriteOrigin.Backfill)).Should().BeFalse();

        (await ShownAsync()).Should().Equal(4);
    }

    [Theory]
    [InlineData(Source, 30, false, true)]
    [InlineData(Source, 35, false, false)]
    [InlineData(Source, 30, true, false)]
    [InlineData(DataSources.TidepoolConnector, 30, false, false)]
    public async Task Carbs_are_removed_when_they_are_as_they_were_read_and_no_person_added_a_food(
        string source, double readAs, bool withFood, bool removed)
    {
        CarbIntake Carbs(string key) =>
            new() { Timestamp = Noon, Carbs = 30, DataSource = Source, LegacyId = key, SyncIdentifier = key };
        await _carbs.BulkCreateAsync([Carbs(OldKey), Carbs("glooko_other")], WriteOrigin.Backfill);
        var read = (await _carbs.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();
        var other = (await _carbs.GetLiveBySyncIdentifierAsync(Source, ["glooko_other"])).Single();
        _context.TreatmentFoods.Add(new TreatmentFoodEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            CarbIntakeId = withFood ? read.Id : other.Id,
            Portions = 1,
            Carbs = 5,
        });
        await _context.SaveChangesAsync();
        read.Carbs = readAs;

        (await _carbs.DeleteUnchangedAsync(source, read, WriteOrigin.Backfill)).Should().Be(removed);

        var left = (await _carbs.GetLiveFromSourceAsync(Source, Noon, Noon)).Select(row => row.LegacyId);
        left.Should().BeEquivalentTo(removed ? ["glooko_other"] : new[] { OldKey, "glooko_other" });
        await _carbs.BulkCreateAsync([Carbs(OldKey)], WriteOrigin.Backfill);
        (await _carbs.GetLiveFromSourceAsync(Source, Noon, Noon)).Should().HaveCount(2, "the source can send it again");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_first_edit_since_the_read_keeps_a_row(bool readWithAnEdit, bool removed)
    {
        await StoreAsync(Bolus(OldKey, 4));
        await _carbs.BulkCreateAsync(
            [new CarbIntake { Timestamp = Noon, Carbs = 30, DataSource = Source, LegacyId = OldKey, SyncIdentifier = OldKey }],
            WriteOrigin.Backfill);
        string[] edited = [nameof(IV4Record.Timestamp)];
        await _context.Boluses.ExecuteUpdateAsync(row => row.SetProperty(r => r.EditedFields, edited));
        await _context.CarbIntakes.ExecuteUpdateAsync(row => row.SetProperty(r => r.EditedFields, edited));
        var bolus = (await _boluses.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();
        var carbs = (await _carbs.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();
        if (!readWithAnEdit)
            bolus.EditedFields = carbs.EditedFields = null;

        (await _boluses.DeleteUnchangedAsync(Source, bolus, WriteOrigin.Backfill)).Should().Be(removed);
        (await _carbs.DeleteUnchangedAsync(Source, carbs, WriteOrigin.Backfill)).Should().Be(removed);
    }

    [Fact]
    public async Task A_changed_row_is_read_by_its_new_key()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus("glooko_other", 4));
        await StoreAsync(Bolus("foreign", 3, DataSources.TidepoolConnector));
        await ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey));

        (await _boluses.GetLiveBySyncIdentifierAsync(Source, [NewKey, OldKey, "foreign"]))
            .Should().ContainSingle().Which.Insulin.Should().Be(1.5);
    }

    [Fact]
    public async Task The_read_of_a_sources_rows_holds_its_hidden_copies_and_no_other_source()
    {
        await StoreAsync(Bolus("upload", 6, source: null));
        await StoreAsync(Bolus(OldKey, 6));
        await StoreAsync(Bolus("glooko_deleted", 4));
        await DeleteAsync("glooko_deleted", byUser: true);

        var stored = await _boluses.GetLiveFromSourceAsync(Source, Noon.AddMinutes(-1), Noon.AddMinutes(1));

        stored.Should().ContainSingle().Which.SyncIdentifier.Should().Be(OldKey);
        (await _boluses.GetLiveFromSourceAsync(Source, Noon.AddMinutes(1), Noon.AddMinutes(2))).Should().BeEmpty();
    }

    /// <summary>The next sync finds nothing changed, so the failure is the only one that can say what was.</summary>
    [Fact]
    public async Task A_change_whose_announcement_fails_says_which_rows_it_committed()
    {
        await StoreAsync(Bolus(OldKey, 6), Bolus("glooko_other", 4));
        var stored = (await RowsAsync()).Single(row => row.SyncIdentifier == OldKey);
        ChangedRecord<Bolus>[] changes = [Change(Bolus(NewKey, 1.5), OldKey), Change(Bolus("glooko_unheld", 2), "glooko_gone")];
        _changes.Failure = () => new TimeoutException();

        var thrown = (await FluentActions.Awaiting(() => ReplaceAsync(changes)).Should().ThrowAsync<TimeoutException>()).Which;

        CommittedWrite.TryGet<BulkWrite<Bolus>>(thrown, out var committed).Should().BeTrue();
        committed!.Updated.Select(bolus => (bolus.Id, bolus.Insulin)).Should().Equal((stored.Id, 1.5));
        _changes.Failure = null;
        (await ReplaceAsync(changes)).Should().BeEmpty();
    }

    /// <summary>The API can stop between the commit and the relink, which is the one step that a cancellation ends.</summary>
    [Fact]
    public async Task A_change_that_is_cancelled_once_it_has_committed_says_which_rows_it_committed()
    {
        await StoreAsync(Bolus(OldKey, 6));
        using var stopping = new CancellationTokenSource();
        _commits.Next = stopping.Cancel;

        var thrown = (await FluentActions.Awaiting(() => _boluses.ReplaceChangedAsync(
            Source, [Change(Bolus(NewKey, 1.5), OldKey)], WriteOrigin.Live, stopping.Token)).Should().ThrowAsync<OperationCanceledException>()).Which;

        CommittedWrite.TryGet<BulkWrite<Bolus>>(thrown, out var committed).Should().BeTrue();
        committed!.Updated.Should().ContainSingle().Which.Insulin.Should().Be(1.5);
        _changes.Changes.Should().NotContain(change => change.Updated.Count > 0, "it was cancelled before it was announced");
    }

    /// <summary>What a connector deleted is known from the announcement alone, and the next sync finds nothing left to delete.</summary>
    [Fact]
    public async Task A_delete_that_is_cancelled_once_it_has_committed_is_announced_with_the_copy_that_took_its_place()
    {
        await StoreAsync(Bolus(OldKey, 6));
        await StoreAsync(Bolus("foreign", 6, DataSources.TidepoolConnector));
        (await ShownAsync()).Should().ContainSingle("the two are one dose");
        var shown = (await _boluses.GetAsync(Noon.AddHours(-1), Noon.AddHours(1), null, null)).Single();
        _changes.Clear();
        using var stopping = new CancellationTokenSource();
        _commits.Next = stopping.Cancel;

        await FluentActions.Awaiting(() => _boluses.DeleteFromSourceAsync(
            shown.DataSource!, [shown.LegacyId!], WriteOrigin.Live, stopping.Token)).Should().NotThrowAsync();

        var change = _changes.Changes.Should().ContainSingle(announced => announced.Deleted.Count > 0).Subject;
        change.Deleted.Should().ContainSingle().Which.Should().BeOfType<Bolus>().Which.Id.Should().Be(shown.Id);
        change.Updated.Should().ContainSingle().Which.Should().BeOfType<Bolus>().Which.Id.Should().NotBe(shown.Id);
    }

    /// <summary>Runs <see cref="Next"/> after the next commit, once.</summary>
    private sealed class Commits : DbTransactionInterceptor
    {
        public Action? Next { get; set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            var next = Next;
            Next = null;
            next?.Invoke();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_change_that_did_not_commit_names_no_rows()
    {
        await StoreAsync(Bolus(OldKey, 6));
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var thrown = (await FluentActions.Awaiting(() => _boluses.ReplaceChangedAsync(
            Source, [Change(Bolus(NewKey, 1.5), OldKey)], WriteOrigin.Live, stopped.Token)).Should().ThrowAsync<OperationCanceledException>()).Which;

        CommittedWrite.TryGet<BulkWrite<Bolus>>(thrown, out _).Should().BeFalse();
        (await RowsAsync()).Should().ContainSingle().Which.Insulin.Should().Be(6);
    }

    /// <summary>A write that lost a race with a person's edit is made again, but not one that has committed.</summary>
    [Fact]
    public async Task A_conflict_after_the_commit_does_not_make_the_write_again()
    {
        await StoreAsync(Bolus(OldKey, 6));
        _changes.Failure = ConflictOverABolus;

        var thrown = (await FluentActions.Awaiting(() => ReplaceAsync(Change(Bolus(NewKey, 1.5), OldKey)))
            .Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;

        CommittedWrite.TryGet<BulkWrite<Bolus>>(thrown, out var committed).Should().BeTrue();
        committed!.Updated.Should().ContainSingle();
    }

    private DbUpdateConcurrencyException ConflictOverABolus()
    {
        using var reaction = _db.CreateContext();
        reaction.TenantId = Tenant;
        reaction.Update(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = Tenant });
        return FluentActions.Invoking(() => reaction.SaveChanges()).Should().Throw<DbUpdateConcurrencyException>().Which;
    }

    [Theory]
    [InlineData(1.5, true)]
    [InlineData(6, false)]
    public async Task An_update_whose_announcement_fails_says_whether_it_changed_the_row(double insulin, bool changes)
    {
        await StoreAsync(Bolus(OldKey, 6));
        var stored = (await _boluses.GetLiveBySyncIdentifierAsync(Source, [OldKey])).Single();
        stored.Insulin = insulin;
        _changes.Failure = () => new TimeoutException();

        var thrown = (await FluentActions.Awaiting(() => _boluses.UpdateAsync(stored.Id, stored, WriteOrigin.Backfill))
            .Should().ThrowAsync<TimeoutException>()).Which;

        CommittedWrite.TryGet<BulkWrite<Bolus>>(thrown, out var committed).Should().BeTrue();
        committed!.Should().ContainSingle().Which.Id.Should().Be(stored.Id);
        committed!.Updated.Select(bolus => bolus.Insulin).Should().Equal(changes ? [insulin] : []);
    }
}
