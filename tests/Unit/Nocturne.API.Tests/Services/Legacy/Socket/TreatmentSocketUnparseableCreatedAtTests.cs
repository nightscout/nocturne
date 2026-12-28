using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

[Trait("Category", "Unit")]
public class TreatmentSocketUnparseableCreatedAtTests
{
    private const string StoredId = "5f0c00000000000000000001";
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 34, 56, 789, TimeSpan.Zero);
    private static readonly long Stored = DateTimeOffset.Parse("2026-12-03T04:00:00Z").ToUnixTimeMilliseconds();

    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly TreatmentSocketCollection _collection;
    private Treatment? _saved;

    public TreatmentSocketUnparseableCreatedAtTests()
    {
        _treatments
            .Setup(t => t.GetWholeTreatmentToEditAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Treatment
            {
                Id = StoredId,
                LegacyId = "legacy-carb",
                RecordId = Guid.Parse("0197f3a0-0000-7000-8000-000000000001"),
                Mills = Stored,
                EventType = "Carb Correction",
                Carbs = 20,
            });
        _treatments
            .Setup(t => t.UpdateTreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Treatment moved, CancellationToken _) => _saved = moved);

        _treatments
            .Setup(t => t.GetCurrentTreatmentIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => id);
        _collection = new TreatmentSocketCollection(
            _treatments.Object,
            new DocumentProcessingService(new FakeTimeProvider(Now), NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);
    }

    private async Task<string> DbUpdate(string data)
    {
        var service = new LegacySocketWriteService(
            [_collection], new DocumentProcessingService(new FakeTimeProvider(Now), NullLogger<DocumentProcessingService>.Instance),
            new FakeTimeProvider(Now), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            LegacySocketEvent.DbUpdate,
            JsonDocument.Parse($$"""{"collection":"treatments","_id":"{{StoredId}}","data":{{data}}}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true),
            CancellationToken.None);
        return answer.ToJsonString();
    }

    [Theory]
    [InlineData("x+1")]
    [InlineData("2026-13-45T10:00:00-05:00")]
    public async Task A_dbUpdate_naming_an_unparseable_created_at_dates_the_treatment_now(string createdAt)
    {
        await DbUpdate($$"""{"created_at":"{{createdAt}}"}""");

        _saved!.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        _saved.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        _saved.UtcOffset.Should().Be(0);
    }

    [Fact]
    public async Task The_ack_of_an_unparseable_created_at_has_the_shape_of_the_ack_of_a_parseable_one()
    {
        var parseable = await DbUpdate("""{"created_at":"2026-12-03T05:00:00.000Z"}""");
        var unparseable = await DbUpdate("""{"created_at":"x+1"}""");

        unparseable.Should().Be(parseable);
    }
}
