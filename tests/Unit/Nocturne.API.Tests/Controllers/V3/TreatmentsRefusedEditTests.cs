using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 create or edit the store refuses for a value it can never keep answers 400 with the reason, so a client
/// such as AAPS drops it instead of retrying a 500.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentsRefusedEditTests
{
    private const string Reason = "A text value is longer than Nocturne can store; parts of the treatment may be stored";

    private const long At = 1_790_000_000_000;

    private readonly Mock<ITreatmentService> _treatments = new();

    private TreatmentsController CreateController(string? body = null)
    {
        var documents = new Mock<IDocumentProcessingService>();
        documents.Setup(d => d.ProcessTreatment(It.IsAny<Treatment>())).Returns((Treatment t) => t);
        _treatments
            .Setup(s => s.GetTreatmentToEditAsync("abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = "abc", EventType = "Note", Notes = "short", Mills = At });
        var context = new DefaultHttpContext();
        if (body is not null)
        {
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        }

        return new TreatmentsController(documents.Object, _treatments.Object, NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private static void ShouldBeRefusedWithTheReason(ActionResult result)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(400);
        JsonSerializer.Serialize(refused.Value).Should().Be(JsonSerializer.Serialize(new { status = 400, message = Reason }));
    }

    [Fact]
    public async Task A_bulk_create_answers_a_refused_treatment_at_its_place_with_the_reason()
    {
        _treatments
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, CancellationToken _) =>
                new BulkWrite<Treatment>([.. sent.Skip(1)], 0)
                {
                    Rejected = [new BulkWriteRejection<Treatment>(0, sent.First(), Reason)],
                });

        var result = await CreateController("""[{"eventType":"Note","notes":"long"},{"eventType":"Correction Bolus","insulin":1}]""").CreateTreatments(
        [
            new Treatment { EventType = "Note", Notes = "long" },
            new Treatment { EventType = "Correction Bolus", Insulin = 1 },
        ]);

        var answered = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeAssignableTo<Treatment[]>().Subject;
        answered.Select(t => t.EventType).Should().Equal("Note", "Correction Bolus");
        answered[0].AdditionalProperties.Should().Contain(Nocturne.API.Helpers.TreatmentEcho.RefusalMember, Reason);
        answered[1].AdditionalProperties.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_create_the_store_refuses_answers_400_with_the_reason()
    {
        _treatments
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, CancellationToken _) =>
                new BulkWrite<Treatment>([], 0)
                {
                    Rejected = [new BulkWriteRejection<Treatment>(0, sent.Single(), Reason)],
                });

        var result = await CreateController("""{"eventType":"Note","notes":"long"}""")
            .CreateTreatment(new Treatment { EventType = "Note", Notes = "long" });

        ShouldBeRefusedWithTheReason(result);
    }

    [Fact]
    public async Task A_put_the_store_refuses_answers_400_with_the_reason()
    {
        _treatments
            .Setup(s => s.UpdateTreatmentAsync("abc", It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentRefusedException(Reason, new InvalidOperationException()));

        var result = await CreateController($$"""{"eventType":"Note","notes":"long","date":{{At}}}""")
            .UpdateTreatment("abc", new Treatment { EventType = "Note", Notes = "long" });

        ShouldBeRefusedWithTheReason(result);
    }

    [Fact]
    public async Task A_patch_the_store_refuses_answers_400_with_the_reason()
    {
        using var patch = JsonDocument.Parse("""{"notes":"long"}""");
        _treatments
            .Setup(s => s.PatchTreatmentAsync("abc", It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentRefusedException(Reason, new InvalidOperationException()));

        var result = await CreateController().PatchTreatment("abc", patch.RootElement);

        ShouldBeRefusedWithTheReason(result);
    }
}
