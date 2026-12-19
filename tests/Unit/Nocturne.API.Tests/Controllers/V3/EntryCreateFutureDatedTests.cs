using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Services.Entries;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 create of one entry that <see cref="FutureDatedReadings"/> refuses is answered 400 and
/// writes nothing.
/// </summary>
[Trait("Category", "Unit")]
public class EntryCreateFutureDatedTests
{
    private static readonly DateTimeOffset ServerTime = new(2026, 12, 15, 17, 28, 8, TimeSpan.Zero);

    private readonly Mock<IEntryDecomposer> _decomposer = new();
    private readonly EntriesController _controller;

    public EntryCreateFutureDatedTests()
    {
        _decomposer
            .Setup(x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvalidatingDecomposition<Entry>());
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessEntry(It.IsAny<Entry>())).Returns<Entry>(e => e);
        var entries = new EntryService(
            Mock.Of<IEntryStore>(), _decomposer.Object, Mock.Of<IEntryCache>(), processing.Object,
            new FakeTimeProvider(ServerTime), NullLogger<EntryService>.Instance);

        _controller = new EntriesController(processing.Object, entries, NullLogger<EntriesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task AnEntryDatedPastTheMarginIsRefusedWith400()
    {
        var result = await _controller.CreateEntry(
            new Entry { Id = "6b2177a5576f225474e518bf", Type = "sgv", Sgv = 400, Mills = 6031657831776 });

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _decomposer.Verify(
            x => x.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AnEntryDatedNowIsCreated()
    {
        var result = await _controller.CreateEntry(
            new Entry { Id = "6b2177a5576f225474e518c4", Type = "sgv", Sgv = 120, Mills = ServerTime.ToUnixTimeMilliseconds() });

        result.Should().BeOfType<CreatedAtActionResult>();
    }
}
