using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A treatment re-typed to or from an override or target changes between a record and a state span. Clients hold
/// neither the new one's id nor a reason to drop the old one, unless spans are kept as the records are.
/// </summary>
[Trait("Category", "Unit")]
public class HiddenTreatmentCopiesTests
{
    [Fact]
    public async Task A_live_write_is_told_by_the_spans_it_stored_and_deleted_as_by_its_records()
    {
        var copies = new HiddenTreatmentCopies();
        var note = new Note { Id = Guid.CreateVersion7() };
        var (stored, deleted) = (Target(), Target());

        await PublishAsync(copies, WriteOrigin.Live, note, stored, deleted);

        var taken = copies.Take();
        taken.Inserted[typeof(Note)].Should().Equal(note.Id);
        taken.Inserted[typeof(StateSpan)].Should().Equal(stored.RecordId!.Value);
        taken.Deleted[typeof(StateSpan)].Should().Equal(deleted.RecordId!.Value);
        copies.Take().Inserted.Should().BeEmpty("the next write is told by its own records alone");
    }

    [Fact]
    public async Task A_backfill_beside_the_write_is_not_part_of_it()
    {
        var copies = new HiddenTreatmentCopies();

        await PublishAsync(copies, WriteOrigin.Backfill, new Note { Id = Guid.CreateVersion7() }, Target(), Target());

        var taken = copies.Take();
        taken.Inserted.Should().BeEmpty();
        taken.Deleted.Should().BeEmpty();
    }

    private static Task PublishAsync(HiddenTreatmentCopies copies, WriteOrigin origin, Note note, StateSpan stored, StateSpan deleted) =>
        copies.OnChangedAsync(
            new RecordsChanged(
            [
                new RecordTypeChange(typeof(Note), origin, [note], [], []),
                new RecordTypeChange(typeof(StateSpan), origin, [stored], [], [deleted]),
            ]),
            CancellationToken.None);

    private static StateSpan Target() => new()
    {
        RecordId = Guid.CreateVersion7(),
        Category = StateSpanCategory.TemporaryTarget,
        State = "Active",
        StartTimestamp = new DateTime(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc),
    };
}
