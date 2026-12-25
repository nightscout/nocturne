using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ChartData;

[Trait("Category", "Unit")]
public class ChartNotesTests
{
    private const long Start = 1_767_225_600_000;

    [Fact]
    public async Task A_note_goes_with_its_writer_and_the_start_of_a_long_text()
    {
        var alone = new Note { Id = Guid.NewGuid(), Timestamp = Start.ToUtcDateTime(), Text = " stressed\n" };
        var linked = new Note { Id = Guid.NewGuid(), Timestamp = (Start + 1).ToUtcDateTime(), Text = new string('a', 281) };
        var notes = new Mock<INoteRepository>();
        notes.Setup(n => n.GetForChartAsync(Start.ToUtcDateTime(), (Start + 5).ToUtcDateTime(), ChartNotes.Limit, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ChartNote(linked, false), new ChartNote(alone, true)]);
        var authors = new Mock<INoteAuthors>();
        authors.Setup(a => a.NameAsync(It.IsAny<IReadOnlyCollection<Note>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<Note> named, CancellationToken _) => named.Single(n => n == alone).Author = "Anna")
            .Returns(Task.CompletedTask);

        var read = await new ChartNotes(notes.Object, authors.Object).ReadAsync(Start, Start + 5, default);

        read.Should().BeEquivalentTo(
        [
            new ChartNoteDto { Id = linked.Id.ToString(), Time = Start + 1, Text = new string('a', 280) + "..." },
            new ChartNoteDto { Id = alone.Id.ToString(), Time = Start, Text = "stressed", Author = "Anna", StandsAlone = true },
        ], options => options.WithStrictOrdering());
    }
}
