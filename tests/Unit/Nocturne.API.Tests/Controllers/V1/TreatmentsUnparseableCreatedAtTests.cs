using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.Controllers.V1;

[Trait("Category", "Unit")]
public class TreatmentsUnparseableCreatedAtTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 34, 56, 789, TimeSpan.Zero);

    private readonly List<Treatment> _created = [];
    private readonly TreatmentsController _controller;

    public TreatmentsUnparseableCreatedAtTests()
    {
        var service = new Mock<ITreatmentService>();
        service
            .Setup(s => s.CreateV1TreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, CancellationToken _) =>
            {
                var batch = sent.ToList();
                _created.AddRange(batch);
                return new BulkWrite<Treatment>(batch, 0);
            });

        var clock = new FakeTimeProvider(Now);
        _controller = new TreatmentsController(
            service.Object,
            new DocumentProcessingService(clock, NullLogger<DocumentProcessingService>.Instance),
            clock,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Theory]
    [InlineData("x+1")]
    [InlineData("2026-13-45T10:00:00-05:00")]
    public async Task Post_WithAnUnparseableCreatedAt_DatesTheTreatmentNow(string createdAt)
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            identifier = "client-1",
            eventType = "Carb Correction",
            carbs = 30,
            created_at = createdAt,
        });

        var result = await _controller.CreateTreatments(body);

        result.Result.Should().BeOfType<OkObjectResult>();
        var stored = _created.Should().ContainSingle().Subject;
        stored.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        stored.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        stored.UtcOffset.Should().Be(0);
    }
}
