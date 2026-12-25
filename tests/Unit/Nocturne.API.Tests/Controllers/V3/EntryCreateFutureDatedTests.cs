using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 create of one entry the entry service refuses for its date (<see cref="FutureDatedReadings"/>)
/// is answered 400 with the reason, not 201 for an entry that was never stored.
/// </summary>
[Trait("Category", "Unit")]
public class EntryCreateFutureDatedTests
{
    [Fact]
    public async Task AnEntryTheServiceRefusesForItsDateIsAnswered400()
    {
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessEntry(It.IsAny<Entry>())).Returns<Entry>(e => e);
        var entryService = new Mock<IEntryService>();
        entryService
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Entry> entries, WriteOrigin _, CancellationToken _) =>
                new BulkWrite<Entry>([], 0)
                {
                    Rejected = [new BulkWriteRejection<Entry>(0, entries.Single(), FutureDatedReadings.Message)],
                });
        var controller = new EntriesController(processing.Object, entryService.Object, NullLogger<EntriesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Request = { Body = new MemoryStream("{}"u8.ToArray()) } } },
        };

        var result = await controller.CreateEntry(
            new Entry { Id = "6b2177a5576f225474e518bf", Type = "sgv", Sgv = 400, Mills = 6031657831776 });

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }
}
