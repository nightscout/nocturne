using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>What a delete notes for the writes that overlap it, and when an edit takes its row for deleted.</summary>
[Trait("Category", "Unit")]
public sealed class OverlappedDeleteTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Row = Guid.Parse("0195f000-0000-7000-8000-000000000001");
    private static readonly string Id = Row.ToString();

    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly Mock<ITreatmentStore> _store = new();
    private readonly Mock<IDataEventSink<Treatment>> _events = new();

    [Fact]
    public async Task A_delete_that_fails_notes_no_row()
    {
        _store.Setup(s => s.DeleteAsync(Id, true, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Service().Invoking(s => s.DeleteTreatmentAsync(Id)).Should().ThrowAsync<TimeoutException>();

        _recent.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_delete_notes_its_rows()
    {
        _store.Setup(s => s.DeleteAsync(Id, true, It.IsAny<CancellationToken>())).ReturnsAsync(new TreatmentDeletion(Dose()));

        await Service().DeleteTreatmentAsync(Id);

        _recent.Count.Should().Be(1);
    }

    /// <summary>The writer's history clamp hides a row that is still stored, so neither the row nor a deleted one is found.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task An_edit_removes_a_document_it_cannot_read_only_when_its_row_is_found_deleted(bool deleted, int removals)
    {
        IReadOnlyList<StoredTombstone> tombstones = deleted ? [new StoredTombstone("boluses", Row, null, true)] : [];
        _store.Setup(s => s.UpdateAsync(Id, It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Dose());
        _store.Setup(s => s.ReadServedRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServedRows([], []));
        _store.Setup(s => s.GetTombstonesAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tombstones);
        _events.Setup(e => e.OnServedChangedAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback(() => Writes().Note([Row]))
            .Returns(Task.CompletedTask);

        await Service().UpdateTreatmentAsync(Id, Dose());

        _events.Verify(
            e => e.OnDeletedAsync(It.Is<Treatment>(t => t.Id == Id), It.IsAny<CancellationToken>()), Times.Exactly(removals));
    }

    private static Treatment Dose() => new() { Id = Id, RecordId = Row, EventType = "Correction Bolus", Insulin = 2.35 };

    private OverlappingWrites Writes() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);

    private TreatmentService Service() => new(
        _store.Object, Mock.Of<ITreatmentDecomposer>(), Mock.Of<ITreatmentCache>(), _events.Object,
        NullLogger<TreatmentService>.Instance,
        new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
        overlapping: Writes());
}
