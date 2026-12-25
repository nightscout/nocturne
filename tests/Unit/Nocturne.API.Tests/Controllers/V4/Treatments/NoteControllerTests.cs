using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Treatments;

[Trait("Category", "Unit")]
public class NoteControllerTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<INoteRepository> _notes = new();
    private readonly Mock<INoteAuthors> _authors = new();
    private readonly NoteController _controller;

    public NoteControllerTests()
    {
        _notes.As<IV4Repository<Note>>()
            .Setup(r => r.CreateAsync(It.IsAny<Note>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Note note, WriteOrigin _, CancellationToken _) => note);
        _notes.As<IV4Repository<Note>>()
            .Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<Note>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Note note, WriteOrigin _, CancellationToken _) => note);
        _authors.Setup(a => a.NameAsync(It.IsAny<IReadOnlyCollection<Note>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<Note> notes, CancellationToken _) => notes.ToList().ForEach(n => n.Author = "Anna"))
            .Returns(Task.CompletedTask);
        _controller = new NoteController(_notes.Object, _authors.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private async Task<Guid?> CreatedInAsync(Guid? group) =>
        (await _controller.Create(new UpsertNoteRequest { Timestamp = At, Text = "pizza", CorrelationId = group })).Result
            .Should().BeOfType<CreatedAtActionResult>().Which.Value.Should().BeOfType<Note>().Which.CorrelationId;

    [Fact]
    public async Task A_note_joins_the_group_it_is_sent_with_and_else_starts_one()
    {
        var group = Guid.NewGuid();

        (await CreatedInAsync(group)).Should().Be(group);
        (await CreatedInAsync(null)).Should().NotBeNull().And.NotBe(Guid.Empty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_moves_a_note_only_to_a_group_it_names(bool names)
    {
        var (stored, sent) = (Guid.NewGuid(), Guid.NewGuid());
        var id = Guid.NewGuid();
        _notes.As<IV4Repository<Note>>().Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Note { Id = id, CorrelationId = stored });

        var result = await _controller.Update(
            id, new UpsertNoteRequest { Timestamp = At, Text = "pizza", CorrelationId = names ? sent : null });

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Note>()
            .Which.CorrelationId.Should().Be(names ? sent : stored);
    }

    [Fact]
    public async Task A_search_answers_a_page_with_names_and_the_count_of_all()
    {
        _notes.Setup(n => n.SearchAsync("pizza", 1, 2, It.IsAny<CancellationToken>())).ReturnsAsync([new Note { Text = "pizza" }]);
        _notes.Setup(n => n.CountSearchAsync("pizza", It.IsAny<CancellationToken>())).ReturnsAsync(7);

        var page = (await _controller.Search("pizza", limit: 1, offset: 2, includeTotal: true)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PaginatedResponse<Note>>().Subject;

        page.Data.Should().ContainSingle().Which.Author.Should().Be("Anna");
        page.Pagination.Should().Be(new PaginationInfo(1, 2, 7));
    }

    [Fact]
    public void A_viewer_without_an_account_cannot_search() =>
        typeof(NoteController).GetMethod(nameof(NoteController.Search))
            .Should().BeDecoratedWith<API.Authorization.DenyNoAccountViewerAttribute>();
}
