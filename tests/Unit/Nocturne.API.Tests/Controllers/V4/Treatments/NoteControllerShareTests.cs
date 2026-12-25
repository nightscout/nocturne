using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Treatments;

[Trait("Category", "Unit")]
public class NoteControllerShareTests
{
    private readonly Mock<INoteRepository> _notes = new();

    private async Task<PaginatedResponse<Note>> ListAsync(bool isShare, IEnumerable<Note> stored)
    {
        _notes.As<IV4Repository<Note>>().Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var httpContext = new DefaultHttpContext();
        if (isShare)
            httpContext.SetShareAccess();
        var controller = new NoteController(_notes.Object, Mock.Of<INoteAuthors>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };

        var result = await controller.GetAll(null, null, includeTotal: isShare);
        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PaginatedResponse<Note>>().Subject;
    }

    [Fact]
    public async Task AShare_IsToldThatNotesAreWithheld_WhetherOrNotThereAreAny()
    {
        var full = await ListAsync(isShare: true, [new Note { Text = "Changed the site" }]);
        var empty = await ListAsync(isShare: true, []);

        full.Withheld.Should().BeTrue();
        full.Data.Should().BeEmpty();
        full.Pagination.Total.Should().BeNull();
        full.Should().BeEquivalentTo(empty);
        _notes.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMember_GetsTheNotes_AndNoMark()
    {
        var page = await ListAsync(isShare: false, [new Note { Text = "Changed the site" }]);

        page.Data.Should().ContainSingle();
        page.Withheld.Should().BeFalse();
        JsonSerializer.Serialize(page, JsonSerializerOptions.Web).Should().NotContain("withheld");
    }
}
