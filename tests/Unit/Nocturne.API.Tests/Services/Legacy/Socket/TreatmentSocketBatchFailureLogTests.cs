using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

[Trait("Category", "Unit")]
public class TreatmentSocketBatchFailureLogTests
{
    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly ListLogger<TreatmentSocketCollection> _logs = new();
    private readonly TreatmentSocketCollection _collection;

    public TreatmentSocketBatchFailureLogTests()
    {
        _treatments
            .Setup(t => t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments.Setup(t => t.GetUploadsAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _treatments
            .Setup(t => t.QueryTreatmentsAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _collection = new TreatmentSocketCollection(
            _treatments.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            _logs);
    }

    private void Fails(Exception inner) =>
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentBatchFailedException(
                new BulkWrite<Treatment>([], 0), failedIndex: 0, submitted: 1, failedOneStored: false, inner));

    private Task<IReadOnlyList<LegacySocketStored>> Add(CancellationToken ct) =>
        _collection.AddAsync(
            JsonNode.Parse("""{"created_at":"2026-09-30T10:00:00.000Z","eventType":"Note"}""")!.AsObject(), ct);

    [Fact]
    public async Task AnAddWhoseBatchFailsInTheStore_AnswersNothingAndLogsItOnce()
    {
        Fails(new NpgsqlException("connection broken"));

        var answer = await Add(CancellationToken.None);

        answer.Should().BeEmpty();
        _logs.Errors.Should().ContainSingle().Which.Should().Contain("Failed to store a batch of treatments");
    }
}
