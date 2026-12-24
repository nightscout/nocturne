using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Controllers.V1;

[Trait("Category", "Unit")]
public class TreatmentsBatchFailureLogTests
{
    private readonly Mock<ITreatmentService> _service = new();
    private readonly ListLogger<TreatmentsController> _logs = new();
    private readonly TreatmentsController _controller;

    public TreatmentsBatchFailureLogTests()
    {
        var processing = new Mock<IDocumentProcessingService>();
        processing
            .Setup(p => p.ProcessDocuments(It.IsAny<IEnumerable<Treatment>>()))
            .Returns((IEnumerable<Treatment> sent) => sent);
        _controller = new TreatmentsController(
            _service.Object, processing.Object, new FakeTimeProvider(DateTimeOffset.UnixEpoch), _logs)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static TreatmentBatchFailedException Failure(Exception inner) =>
        new(new BulkWrite<Treatment>([], 0), failedIndex: 0, submitted: 1, failedOneStored: false, inner);

    private static JsonElement Body() => JsonDocument.Parse("""{"_id":"a","eventType":"Note"}""").RootElement;

    private void Fails(Exception inner) =>
        _service
            .Setup(s => s.CreateV1TreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Failure(inner));

    [Fact]
    public async Task APostWhoseBatchFailsInTheStore_AnswersAMongoErrorAndLogsItOnce()
    {
        _service
            .Setup(s => s.GetSyncIdentifierResendsAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Treatment>());
        Fails(new NpgsqlException("connection broken"));

        var result = await _controller.CreateTreatments(Body(), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(500);
        _logs.Errors.Should().ContainSingle().Which.Should().Contain("Failed to store a batch of treatments");
    }
}
