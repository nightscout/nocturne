using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V1;

/// <summary>
/// Nightscout's PUT /api/v1/treatments is an upsert keyed on the body's <c>_id</c>: Loop edits a
/// carb entry or replaces an override that way, and an unknown <c>_id</c> inserts. Loop sends a uuid in
/// upper case, which is matched and stored in lower case.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentsSaveTests
{
    private const string LoopId = "69F15FD2-8075-4DEB-AEA3-4352F455840D";
    private const string StoredLoopId = "69f15fd2-8075-4deb-aea3-4352f455840d";

    private readonly Mock<ITreatmentService> _service = new();
    private readonly TreatmentsController _controller;

    public TreatmentsSaveTests()
    {
        _controller = new TreatmentsController(
            _service.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        _service
            .Setup(s => s.CreateV1TreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> t, WriteOrigin _, bool _, CancellationToken _) =>
                new BulkWrite<Treatment>(t.ToList(), 0));
    }

    [Fact]
    public async Task Put_WithAStoredId_UpdatesThatRecord()
    {
        var stored = new Treatment { Id = LoopId, EventType = "Temporary Override", Duration = 30 };
        _service
            .Setup(s => s.UpdateV1TreatmentAsync(StoredLoopId, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        var result = await _controller.SaveTreatments(Body(Override(duration: 30)));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(stored);
        _service.Verify(s => s.UpdateV1TreatmentAsync(
            StoredLoopId, It.Is<Treatment>(t => t.Duration == 30), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingCreated();
    }

    [Fact]
    public async Task Put_WithAnUnknownId_InsertsUnderTheClientsId()
    {
        UnknownIds();

        var result = await _controller.SaveTreatments(Body(Override(duration: 30)));

        var saved = Saved(result);
        saved.Id.Should().Be(StoredLoopId);
        saved.Duration.Should().Be(30);
        _service.Verify(s => s.CreateV1TreatmentsAsync(
            It.Is<IEnumerable<Treatment>>(t => t.Single().Id == StoredLoopId), It.IsAny<WriteOrigin>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Loop resends after any other status, and the resend would store a second meal.</summary>
    [Fact]
    public async Task Put_OvertakenByAnotherEdit_AnswersThatNothingWasSaved()
    {
        _service
            .Setup(s => s.UpdateV1TreatmentAsync(StoredLoopId, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(RecreationBlockedException.ForSyncKey("CarbIntake", "source", "key"));

        var result = await _controller.SaveTreatments(Body(Override(duration: 30)));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(Array.Empty<Treatment>());
        VerifyNothingCreated();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"_id\":\"507f1f77bcf86cd799439011\",\"eventType\":\"Note\"}]")]
    [InlineData("\"note\"")]
    public async Task Put_WithAnythingButAnObject_IsRefused(string json)
    {
        var result = await _controller.SaveTreatments(JsonDocument.Parse(json).RootElement);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Put_WithAnIdentifier_MatchesOnItBeforeTheId()
    {
        const string identifier = "0E5B7B1C-6E5A-4E9B-9C55-0B8C0C3E2A11";
        UnknownIds();

        var result = await _controller.SaveTreatments(Body(new
        {
            identifier,
            _id = "507f1f77bcf86cd799439011",
            eventType = "Note",
            created_at = "2026-09-30T01:00:00.000Z",
        }));

        const string storedIdentifier = "0e5b7b1c-6e5a-4e9b-9c55-0b8c0c3e2a11";
        Saved(result).Id.Should().Be(storedIdentifier);
        _service.Verify(s => s.UpdateV1TreatmentAsync(
            storedIdentifier, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Put_WithABlankIdentifier_FallsBackToTheId()
    {
        const string storedId = "507f1f77bcf86cd799439011";
        UnknownIds();

        var result = await _controller.SaveTreatments(Body(new
        {
            identifier = " ",
            _id = storedId,
            eventType = "Note",
            created_at = "2026-09-30T01:00:00.000Z",
        }));

        Saved(result).Id.Should().Be(storedId);
    }

    [Fact]
    public async Task Put_KeepsTheClientsCreatedAt()
    {
        UnknownIds();

        var result = await _controller.SaveTreatments(Body(Override(duration: 30)));

        var saved = Saved(result);
        saved.CreatedAt.Should().Be("2026-09-30T01:45:00.000Z");
        saved.Mills.Should().Be(DateTimeOffset.Parse("2026-09-30T01:45:00Z").ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(1.5, 20.0, "Meal Bolus")]
    [InlineData(1.5, null, "Correction Bolus")]
    [InlineData(null, 20.0, "Carb Correction")]
    [InlineData(null, null, "Note")]
    public async Task Put_WithoutAnEventType_DefaultsItAsPostDoes(
        double? insulin, double? carbs, string expected)
    {
        var result = await _controller.SaveTreatments(
            Body(new { insulin, carbs, created_at = "2026-09-30T01:00:00.000Z" }));

        Saved(result).EventType.Should().Be(expected);
    }

    [Fact]
    public async Task Put_WhenTheStoreRefusesTheTreatment_Answers200WithTheRefusalOnItsEcho()
    {
        _service
            .Setup(s => s.CreateV1TreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> submitted, WriteOrigin _, bool _, CancellationToken _) => new BulkWrite<Treatment>([], 0)
            {
                Rejected = [new BulkWriteRejection<Treatment>(0, submitted.Single(), "value too long")],
            });

        var result = await _controller.SaveTreatments(
            Body(new { eventType = "Note", created_at = "2026-09-30T01:00:00.000Z" }));

        Saved(result).AdditionalProperties.Should().ContainKey(Nocturne.API.Helpers.TreatmentEcho.RefusalMember)
            .WhoseValue.Should().Be("value too long");
    }

    [Fact]
    public async Task Put_WhenTheServiceThrows_LeavesItToTheExceptionHandler()
    {
        _service
            .Setup(s => s.UpdateV1TreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store down"));

        var save = () => _controller.SaveTreatments(Body(Override(duration: 30)));

        await save.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Put_WithAnIdThatResolvesToNothing_UpdatesTheTreatmentItsSyncIdentifierNames()
    {
        const string echoedId = "3f0b8b54aa1c4f7d8e2a6c11";
        const string syncIdentifier = "3F0B8B54-AA1C-4F7D-8E2A-6C11D0E5F9A2";
        var stored = new Treatment { Id = Guid.CreateVersion7().ToString(), EventType = "Carb Correction", Carbs = 35 };
        UnknownIds();
        _service
            .Setup(s => s.UpdateV1TreatmentAsync(syncIdentifier, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        var result = await _controller.SaveTreatments(Body(new
        {
            _id = echoedId,
            syncIdentifier,
            eventType = "Carb Correction",
            carbs = 35,
            created_at = "2026-09-30T01:00:00.000Z",
        }));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(stored);
        _service.Verify(s => s.UpdateV1TreatmentAsync(
            echoedId, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingCreated();
    }

    [Fact]
    public async Task Put_WithoutAnId_ReplacesTheTreatmentStoredAtTheSameTimeWithTheSameEventType()
    {
        var mills = DateTimeOffset.Parse("2026-09-30T01:00:00Z").ToUnixTimeMilliseconds();
        var sameEvent = Guid.CreateVersion7().ToString();
        var replaced = new Treatment { Id = sameEvent, EventType = "Note", Notes = "edited" };
        _service
            .Setup(s => s.FindSameEventIdAsync(
                It.Is<Treatment>(t => t.Mills == mills && t.EventType == "Note"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sameEvent);
        _service
            .Setup(s => s.UpdateV1TreatmentAsync(sameEvent, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(replaced);

        var result = await _controller.SaveTreatments(
            Body(new { eventType = "Note", notes = "edited", created_at = "2026-09-30T01:00:00.000Z" }));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(replaced);
        _service.Verify(s => s.UpdateV1TreatmentAsync(
            sameEvent, It.Is<Treatment>(t => t.Notes == "edited"), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingCreated();
    }

    [Fact]
    public async Task Post_OfDocumentsWithoutAnIdAtTimesOfTheirOwn_IsOneWrite()
    {
        _service
            .Setup(s => s.FindSameEventIdsAsync(It.IsAny<IReadOnlyCollection<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Treatment, string>());

        await _controller.CreateTreatments(Body(Enumerable.Range(10, 5).Select(minute =>
            new { eventType = "Note", notes = $"{minute}", created_at = $"2026-09-30T01:{minute}:00.000Z" }).ToArray()));

        _service.Verify(s => s.CreateV1TreatmentsAsync(
            It.Is<IEnumerable<Treatment>>(t => t.Count() == 5), It.IsAny<WriteOrigin>(), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Post_WithAReplaceTheStoreRefuses_HasStoredTheNewDocumentBeforeIt()
    {
        _service
            .Setup(s => s.FindSameEventIdsAsync(It.IsAny<IReadOnlyCollection<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Treatment> sent, CancellationToken _) =>
                new Dictionary<Treatment, string> { [sent.Last()] = "stored" });
        _service
            .Setup(s => s.FindSameEventIdAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("stored");
        _service
            .Setup(s => s.ReplaceV1TreatmentAsync("stored", It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentRefusedException("refused", new InvalidOperationException()));

        try
        {
            await _controller.CreateTreatments(Body(new[]
            {
                new { eventType = "Note", notes = "new", created_at = "2026-09-30T01:00:00.000Z" },
                new { eventType = "Note", notes = "refused", created_at = "2026-09-30T01:05:00.000Z" },
            }));
        }
        catch (TreatmentRefusedException)
        {
            // How the request answers is not what is tested.
        }

        _service.Verify(s => s.CreateV1TreatmentsAsync(
            It.Is<IEnumerable<Treatment>>(t => t.Single().Notes == "new"), It.IsAny<WriteOrigin>(), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Put_WithoutAnId_CreatesWhenNothingIsStoredAtThatTimeWithThatEventType()
    {
        _service
            .Setup(s => s.FindSameEventIdAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var result = await _controller.SaveTreatments(
            Body(new { eventType = "Note", notes = "hello", created_at = "2026-09-30T01:00:00.000Z" }));

        Saved(result).Notes.Should().Be("hello");
        _service.Verify(s => s.UpdateV1TreatmentAsync(
            It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
        _service.Verify(s => s.CreateV1TreatmentsAsync(
            It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(LoopId, StoredLoopId)]
    [InlineData("3f0b8b54aa1c4f7d8e2a6c11", "3f0b8b54aa1c4f7d8e2a6c11")]
    public async Task Put_WithTheIdOfATreatmentTheUserDeleted_SavesNothing(string id, string storedId)
    {
        UnknownIds();
        _service
            .Setup(s => s.IsTreatmentDeletedByUserAsync(storedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _controller.SaveTreatments(Body(new
        {
            _id = id,
            eventType = "Carb Correction",
            carbs = 20,
            created_at = "2026-09-30T01:00:00.000Z",
        }));

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<Treatment[]>().Which.Should().BeEmpty();
        VerifyNothingCreated();
    }

    [Fact]
    public async Task Put_WhoseSyncIdentifierNamesATreatmentTheUserDeleted_SavesNothing()
    {
        const string syncIdentifier = "3F0B8B54-AA1C-4F7D-8E2A-6C11D0E5F9A2";
        UnknownIds();
        _service
            .Setup(s => s.IsTreatmentDeletedByUserAsync(syncIdentifier, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _controller.SaveTreatments(Body(new
        {
            _id = "3f0b8b54aa1c4f7d8e2a6c11",
            syncIdentifier,
            eventType = "Carb Correction",
            carbs = 20,
            created_at = "2026-09-30T01:00:00.000Z",
        }));

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<Treatment[]>().Which.Should().BeEmpty();
        VerifyNothingCreated();
    }

    [Fact]
    public async Task Put_WhenTheCreateSkipsATreatmentTheUserDeleted_SavesNothing()
    {
        UnknownIds();
        _service
            .Setup(s => s.CreateV1TreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> t, WriteOrigin _, bool _, CancellationToken _) => new BulkWrite<Treatment>(t.ToList(), 1));

        var result = await _controller.SaveTreatments(Body(Override(duration: 30)));

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<Treatment[]>().Which.Should().BeEmpty();
    }

    [Fact]
    public async Task PutById_WithAnUnknownId_InsertsUnderThatId()
    {
        UnknownIds();

        var result = await _controller.UpdateTreatment(
            LoopId, new Treatment { EventType = "Temporary Override", Duration = 30 });

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<Treatment>().Which.Id.Should().Be(StoredLoopId);
    }

    [Fact]
    public async Task PutById_WithoutABody_IsRefused()
    {
        var result = await _controller.UpdateTreatment(LoopId, null!);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _service.VerifyNoOtherCalls();
    }

    private static Treatment Saved(ActionResult<Treatment> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Treatment>().Subject;

    private void UnknownIds() => _service
        .Setup(s => s.UpdateV1TreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync((Treatment?)null);

    private void VerifyNothingCreated() => _service.Verify(s => s.CreateV1TreatmentsAsync(
        It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

    private static object Override(double duration) => new
    {
        _id = LoopId,
        eventType = "Temporary Override",
        created_at = "2026-09-30T01:45:00.000Z",
        duration,
    };

    private static JsonElement Body(object value) => JsonSerializer.SerializeToElement(value);
}
