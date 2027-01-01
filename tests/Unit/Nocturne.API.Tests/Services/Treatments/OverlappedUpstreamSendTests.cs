using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>What an edit, an upload and a delete send upstream when another write changes the treatment meanwhile.</summary>
[Trait("Category", "Unit")]
public sealed class OverlappedUpstreamSendTests
{
    private const string Key = "507f1f77bcf86cd799439011";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Row = Guid.Parse("0195f000-0000-7000-8000-000000000001");
    private static readonly Guid OtherRow = Guid.Parse("0195f000-0000-7000-8000-000000000002");

    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly Mock<ITreatmentStore> _store = new();
    private readonly Mock<IDataEventSink<Treatment>> _events = new();
    private readonly Mock<ITreatmentUpstreamDeletion> _upstream = new();
    private readonly List<string> _sent = [];
    private Action? _beforeTheSend;
    private Action? _duringTheSend;
    private Action? _duringTheDelete;

    public OverlappedUpstreamSendTests()
    {
        _store.Setup(s => s.UpdateAsync(Key, It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync(() => Dose(1));
        _store.Setup(s => s.ReadServedRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServedByRows(
                [], [], new HashSet<string>(), new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(),
                Array.Empty<Guid>().ToLookup(row => row)));
        _store.Setup(s => s.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _store.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _store.Setup(s => s.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StoredTreatment> stored, CancellationToken _) =>
                new TreatmentReadBack([.. stored.Select(s => s.Created)], new HashSet<Guid>()));

        _events.Setup(e => e.OnServedChangedAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => Once(ref _beforeTheSend)).Returns(Task.CompletedTask);
        _events.Setup(e => e.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment t, CancellationToken _) =>
            {
                _sent.Add($"edit {t.Insulin}");
                Once(ref _duringTheSend);
            }).Returns(Task.CompletedTask);
        _events.Setup(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Treatment> items, CancellationToken _) =>
            {
                _sent.Add($"create {string.Join(',', items.Select(t => t.Insulin))}");
                Once(ref _duringTheSend);
            }).Returns(Task.CompletedTask);
        _upstream.Setup(u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment _, IReadOnlyCollection<SentDocument> documents, CancellationToken _) =>
            {
                _sent.Add($"delete {string.Join(',', documents.Select(d => d.Id))}");
                Once(ref _duringTheDelete);
            })
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task An_edit_nothing_overlaps_is_sent_once_and_reads_nothing_for_it()
    {
        await EditAsync();

        _sent.Should().Equal("edit 1");
        VerifyNothingRead();
    }

    [Fact]
    public async Task An_edit_deleted_before_its_send_sends_nothing()
    {
        _beforeTheSend = Note;

        await EditAsync();

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_another_edit_overtakes_before_its_send_sends_what_reads_serve()
    {
        _beforeTheSend = () => Overwrite(Dose(2));

        await EditAsync();

        _sent.Should().Equal("edit 2");
    }

    [Fact]
    public async Task An_edit_another_edit_overtakes_during_its_send_is_sent_again_as_reads_serve_it()
    {
        _duringTheSend = () => Overwrite(Dose(2));

        await EditAsync();

        _sent.Should().Equal("edit 1", "edit 2");
    }

    [Fact]
    public async Task An_edit_deleted_during_its_send_removes_the_copy_it_left()
    {
        _duringTheSend = () =>
        {
            Accepted(Key);
            Note();
        };

        await EditAsync();

        _sent.Should().Equal("edit 1", $"delete {Key}");
    }

    /// <summary>Only a delete that goes upstream takes what another writer stored. It notes its rows once more for that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_deleted_during_its_send_leaves_the_original_a_local_delete_leaves(bool goesUpstream)
    {
        _duringTheSend = () =>
        {
            Accepted(Key, original: true);
            if (goesUpstream)
                Writes().NoteUpstreamDelete([Row]);
            Note();
        };

        await EditAsync();

        _sent.Should().Equal(goesUpstream ? ["edit 1", $"delete {Key}"] : ["edit 1"]);
    }

    /// <summary>One half of a meal went by itself, and a bulk delete took the other.</summary>
    [Fact]
    public async Task An_original_that_holds_a_row_deleted_only_here_stays()
    {
        _duringTheSend = () =>
        {
            Accepted(Key, original: true, Row, OtherRow);
            Writes().NoteUpstreamDelete([Row]);
            Note();
        };

        await EditAsync();

        _sent.Should().Equal("edit 1");
    }

    [Fact]
    public async Task An_upstream_delete_before_the_edit_says_nothing_of_a_local_one_during_it()
    {
        Writes().NoteUpstreamDelete([Row]);
        _duringTheSend = () =>
        {
            Accepted(Key, original: true);
            Note();
        };

        await EditAsync();

        _sent.Should().Equal("edit 1");
    }

    [Fact]
    public async Task A_single_delete_tells_overlapping_sends_that_it_goes_upstream_before_it_reads_what_was_sent()
    {
        var other = Writes();
        bool? told = null;
        _store.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => told = other.IsDeletedUpstream(Row, null)).ReturnsAsync([]);

        await DeleteAsync();

        told.Should().BeTrue();
    }

    /// <summary>The edit that overtook it stored the dose as carbs, in another row, which a third write then deletes.</summary>
    [Fact]
    public async Task An_edit_whose_treatment_changed_kind_is_watched_under_its_new_row()
    {
        var carbs = new Treatment { Id = Key, LegacyId = Key, RecordId = OtherRow, EventType = "Carb Correction", Insulin = 2 };
        _duringTheSend = () =>
        {
            Overwrite(carbs);
            _duringTheSend = () =>
            {
                _store.Setup(s => s.GetByIdAsync(Key, It.IsAny<CancellationToken>())).ReturnsAsync((Treatment?)null);
                _store.Setup(s => s.GetDeletedDocumentsAsync(
                        It.Is<IReadOnlyCollection<Guid>>(rows => rows.Contains(Row) && rows.Contains(OtherRow)), true, It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new DeletedDocument(OtherRow, new SentDocument(Key, IsNocturnes: true), HeldLive: false)]);
                Writes().Note([OtherRow]);
            };
        };

        await EditAsync();

        _sent.Should().Equal("edit 1", "edit 2", $"delete {Key}");
    }

    /// <summary>The store names no copy for a record another source still reports, nor for a send upstream did not accept.</summary>
    [Fact]
    public async Task An_edit_deleted_during_its_send_removes_nothing_the_store_does_not_name()
    {
        _duringTheSend = Note;

        await EditAsync();

        _sent.Should().Equal("edit 1");
    }

    /// <summary>A dose that may be deleted is not sent.</summary>
    [Fact]
    public async Task An_edit_that_cannot_be_read_again_is_not_sent()
    {
        _beforeTheSend = () =>
        {
            _store.Setup(s => s.GetByIdAsync(Key, It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException("the connection broke"));
            Note();
        };

        await EditAsync();

        _sent.Should().BeEmpty();
    }

    /// <summary>A bolus the carbs are served apart from holds their legacy id, and a read by it finds the bolus.</summary>
    [Fact]
    public async Task Carbs_another_edit_overtakes_are_read_by_their_row()
    {
        Treatment Carbs(double grams) => new() { Id = Row.ToString(), LegacyId = Key, RecordId = Row, EventType = "Carb Correction", Carbs = grams };
        _store.Setup(s => s.UpdateAsync(Key, It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync(() => Carbs(20));
        _store.Setup(s => s.GetByIdAsync(Row.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(Carbs(30));
        _beforeTheSend = () => Overwrite(new Treatment { Id = OtherRow.ToString(), LegacyId = Key, RecordId = OtherRow, Insulin = 2 });

        await Service().UpdateTreatmentAsync(Key, Carbs(20));

        _events.Verify(e => e.OnUpdatedAsync(It.Is<Treatment>(t => t.Carbs == 30 && t.Insulin == null), It.IsAny<CancellationToken>()), Times.Once);
        _sent.Should().ContainSingle();
    }

    /// <summary>A copy that is hidden is read as the record its group serves, whose content is not the copy's.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_whose_id_serves_another_record_is_sent_as_its_own_row_is_stored(bool stored)
    {
        _beforeTheSend = () =>
        {
            var other = Dose(9);
            (other.LegacyId, other.RecordId) = ("507f1f77bcf86cd799439012", OtherRow);
            _store.Setup(s => s.GetUploadAsync(Row.ToString(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(stored ? new StoredUpload(Dose(2), IsCopy: true) : null);
            Overwrite(other);
        };

        await EditAsync();

        _sent.Should().Equal(stored ? ["edit 2"] : []);
    }

    /// <summary>Sent under their own id again, they would count twice beside the meal's document.</summary>
    [Fact]
    public async Task Carbs_that_join_a_meal_during_their_send_are_sent_as_the_meal()
    {
        Treatment Carbs() => new() { Id = Row.ToString(), LegacyId = Key, RecordId = Row, EventType = "Carb Correction", Carbs = 20 };
        _store.Setup(s => s.UpdateAsync(Key, It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync(Carbs);
        _duringTheSend = () =>
        {
            _store.Setup(s => s.GetByIdAsync(Row.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(
                new Treatment { Id = OtherRow.ToString(), RecordId = OtherRow, CarbsRecordId = Row, Insulin = 4, Carbs = 20 });
            Note();
        };

        await Service().UpdateTreatmentAsync(Key, Carbs());

        _sent.Should().Equal("edit ", "edit 4");
    }

    /// <summary>Alone it would count its carbs beside the dose that has them.</summary>
    [Fact]
    public async Task A_calculation_a_dose_joins_during_its_send_is_sent_as_the_dose()
    {
        _duringTheSend = () => Overwrite(
            new Treatment { Id = OtherRow.ToString(), RecordId = OtherRow, DosePartIds = [Guid.NewGuid(), Row], Insulin = 4 });

        await EditAsync();

        _sent.Should().Equal("edit 1", "edit 4");
    }

    [Fact]
    public async Task An_upload_nothing_overlaps_is_sent_in_one_batch_and_reads_nothing_for_it()
    {
        await UploadAsync(Dose(1), Other(3));

        _sent.Should().Equal("create 1,3");
        VerifyNothingRead();
    }

    [Fact]
    public async Task An_upload_deleted_before_its_send_leaves_the_batch()
    {
        _beforeTheSend = Note;

        await UploadAsync(Dose(1), Other(3));

        _sent.Should().Equal("create 3");
    }

    [Fact]
    public async Task An_upload_deleted_during_its_send_removes_the_copy_it_left()
    {
        _duringTheSend = () =>
        {
            Accepted(Key);
            Note();
        };

        await UploadAsync(Dose(1), Other(3));

        _sent.Should().Equal("create 1,3", $"delete {Key}");
    }

    /// <summary>A delete that commits before the read-back leaves it nothing to find, and the upload names no row itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_upload_deleted_before_its_read_back_is_not_sent(bool readFails)
    {
        ReadsBackNothing(readFails, Note);

        await UploadUnreadAsync(new Treatment { Id = Row.ToString(), EventType = "Correction Bolus", Insulin = 1 });

        _sent.Should().BeEmpty();
    }

    /// <summary>The delete of a meal names the rows of both halves, and only one of them names the treatment.</summary>
    [Fact]
    public async Task An_upload_not_read_back_is_looked_for_under_every_row_it_wrote()
    {
        ReadsBackNothing(fails: false, () => Writes().Note([OtherRow]));

        await UploadUnreadAsync(new Treatment { Id = Row.ToString(), EventType = "Meal Bolus", Insulin = 1, Carbs = 30 }, OtherRow);

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_upload_not_read_back_is_sent_under_the_identity_of_its_record(bool readFails)
    {
        ReadsBackNothing(readFails, () => { });
        var dose = new Treatment { Id = Row.ToString(), EventType = "Correction Bolus", Insulin = 1 };
        _duringTheSend = () =>
        {
            Accepted(Key);
            Note();
        };

        await UploadUnreadAsync(dose);

        dose.LegacyId.Should().Be(Key);
        dose.RecordId.Should().Be(Row);
        _sent.Should().Equal("create 1", $"delete {Key}");
    }

    [Fact]
    public void An_upload_takes_the_legacy_id_of_the_record_it_is_served_as()
    {
        DecompositionResult Wrote(params object[] records)
        {
            var result = new DecompositionResult();
            result.CreatedRecords.AddRange(records);
            return result;
        }

        LegacyTreatmentStore.LegacyIdOf(Wrote(new Note { LegacyId = "note" }, new Bolus { LegacyId = Key })).Should().Be(Key);
        LegacyTreatmentStore.LegacyIdOf(Wrote(new TempBasal { LegacyId = Key })).Should().Be(Key);
        LegacyTreatmentStore.LegacyIdOf(Wrote(new StateSpan { Category = StateSpanCategory.Override, OriginalId = Key })).Should().Be(Key);
        LegacyTreatmentStore.LegacyIdOf(Wrote()).Should().BeNull();
    }

    [Fact]
    public async Task An_upload_edited_during_its_send_is_sent_again_as_an_edit()
    {
        _duringTheSend = () => Overwrite(Dose(2));

        await UploadAsync(Dose(1), Other(3));

        _sent.Should().Equal("create 1,3", "edit 2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_removes_the_copies_the_store_names_once_it_is_stored(bool named)
    {
        if (named)
            Accepted(Key);

        await DeleteAsync();

        _sent.Should().Equal(named ? [$"delete {Key}"] : []);
    }

    /// <summary>An app takes a dose back while its edit is sent, and sends it again while the copy the edit left is removed.</summary>
    [Fact]
    public async Task A_dose_stored_again_while_the_copy_of_an_overlapped_send_is_removed_is_sent_again()
    {
        _duringTheSend = () =>
        {
            Accepted(Key);
            Note();
        };
        _duringTheDelete = () => _store.Setup(s => s.GetByIdAsync(Key, It.IsAny<CancellationToken>())).ReturnsAsync(Dose(2));

        await EditAsync();

        _sent.Should().Equal("edit 1", $"delete {Key}", "edit 2");
    }

    /// <summary>The delete has committed, so a client that leaves does not stop its announcement or the removal.</summary>
    [Fact]
    public async Task A_delete_whose_request_ends_once_it_is_stored_is_still_told_and_removed_upstream()
    {
        using var request = new CancellationTokenSource();
        _store.Setup(s => s.DeleteAsync(Key, It.IsAny<CancellationToken>()))
            .Callback(() => request.Cancel()).ReturnsAsync(new TreatmentDeletion(Dose(1)));
        Accepted(Key);

        await Service().DeleteTreatmentAsync(Key, request.Token);

        _events.Verify(e => e.OnDeletedAsync(It.IsAny<Treatment>(), CancellationToken.None), Times.Once);
        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), CancellationToken.None), Times.Once);
    }

    private static void Once(ref Action? act)
    {
        var due = act;
        act = null;
        due?.Invoke();
    }

    /// <summary>Another request changed the dose. Its id serves nothing unless <see cref="Overwrite"/> says otherwise.</summary>
    private void Note() => Writes().Note([Row]);

    private void Overwrite(Treatment now)
    {
        _store.Setup(s => s.GetByIdAsync(Key, It.IsAny<CancellationToken>())).ReturnsAsync(now);
        Note();
    }

    private void Accepted(string legacyId, bool original = false, params Guid[] rows) =>
        _store.Setup(s => s.GetDeletedDocumentsAsync(
                It.Is<IReadOnlyCollection<Guid>>(rows => rows.Contains(Row)), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. rows.DefaultIfEmpty(Row).Select(row => new DeletedDocument(row, new SentDocument(legacyId, !original), HeldLive: false))]);

    private void VerifyNothingRead()
    {
        _store.Verify(s => s.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private Task EditAsync() => Service().UpdateTreatmentAsync(Key, Dose(1));

    /// <summary>The read-back finds nothing, or fails, after <paramref name="before"/>.</summary>
    private void ReadsBackNothing(bool fails, Action before) =>
        _store.Setup(s => s.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<StoredTreatment> stored, CancellationToken _) =>
            {
                before();
                return fails
                    ? Task.FromException<TreatmentReadBack>(new DbUpdateException("the connection broke"))
                    : Task.FromResult(new TreatmentReadBack([.. stored.Select(_ => (Treatment?)null)], new HashSet<Guid>()));
            });

    private Task UploadAsync(params Treatment[] doses) =>
        StoreAsync(doses, [.. doses.Select(dose => new StoredTreatment.Unnamed(dose) { InsertedRows = [dose.RecordId!.Value] })]);

    /// <summary>Uploads a dose as the create returns it: under its row's id, with no row and no legacy id of its own.</summary>
    private Task UploadUnreadAsync(Treatment dose, params Guid[] otherRows) =>
        StoreAsync([dose],
        [
            new StoredTreatment.Named(dose, 0)
            {
                NamedBy = new StoredTreatmentRow(typeof(Bolus), Row),
                LegacyId = Key,
                InsertedRows = [Row, .. otherRows],
            },
        ]);

    private Task StoreAsync(Treatment[] doses, StoredTreatment[] written)
    {
        _store.Setup(s => s.CreateAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, stored, _) =>
            {
                foreach (var treatment in written)
                    stored!.Add(treatment);
            })
            .ReturnsAsync(new BulkWrite<Treatment>(doses, 0));
        return Service().CreateTreatmentsAsync(doses);
    }

    private Task DeleteAsync()
    {
        _store.Setup(s => s.DeleteAsync(Key, It.IsAny<CancellationToken>())).ReturnsAsync(new TreatmentDeletion(Dose(1)));
        return Service().DeleteTreatmentAsync(Key);
    }

    private static Treatment Dose(double insulin) =>
        new() { Id = Key, LegacyId = Key, RecordId = Row, EventType = "Correction Bolus", Insulin = insulin };

    private static Treatment Other(double insulin) =>
        new() { Id = "507f1f77bcf86cd799439013", LegacyId = "507f1f77bcf86cd799439013", RecordId = OtherRow, EventType = "Correction Bolus", Insulin = insulin };

    private OverlappingWrites Writes() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);

    private TreatmentService Service() => new(
        _store.Object, Mock.Of<ITreatmentDecomposer>(), Mock.Of<ITreatmentCache>(), _events.Object,
        NullLogger<TreatmentService>.Instance,
        new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
        upstreamDeletion: _upstream.Object,
        overlapping: Writes());
}
