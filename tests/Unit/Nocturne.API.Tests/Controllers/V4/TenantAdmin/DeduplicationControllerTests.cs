using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using OpenApi.Remote.Attributes;
using Nocturne.API.Controllers.V4.TenantAdmin;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

[Trait("Category", "Unit")]
public class DeduplicationControllerTests
{
    private readonly Mock<IDeduplicationAdmin> _deduplication = new();

    private DeduplicationController BuildController() => new(
        _deduplication.Object,
        new Mock<ILogger<DeduplicationController>>().Object);

    [Fact]
    public async Task StartDeduplicationJob_Returns403WhenTheServiceRefusesAHistoryClampedCaller()
    {
        _deduplication
            .Setup(s => s.StartRunAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeduplicationHistoryLimitedException());

        var result = await BuildController().StartDeduplicationJob();

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(403);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().Match<ProblemDetails>(
            p => p.Title == "Forbidden" && p.Detail == "Deduplication reads the tenant's whole history, which a history-limited caller cannot.");
    }

    [Fact]
    public async Task GetCurrentJobStatus_Returns403WhenTheServiceRefusesAHistoryClampedCaller()
    {
        _deduplication
            .Setup(s => s.GetCurrentRunStatusAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeduplicationHistoryLimitedException());

        var result = await BuildController().GetCurrentJobStatus();

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(403);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().Match<ProblemDetails>(
            p => p.Title == "Forbidden" && p.Detail == "Deduplication reads the tenant's whole history, which a history-limited caller cannot.");
    }

    [Fact]
    public async Task GetJobStatus_Returns403WhenTheServiceRefusesAHistoryClampedCaller()
    {
        _deduplication
            .Setup(s => s.GetRunStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeduplicationHistoryLimitedException());

        var result = await BuildController().GetJobStatus(Guid.CreateVersion7());

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(403);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().Match<ProblemDetails>(
            p => p.Title == "Forbidden" && p.Detail == "Deduplication reads the tenant's whole history, which a history-limited caller cannot.");
    }

    [Fact]
    public async Task CancelJob_Returns403WhenTheServiceRefusesAHistoryClampedCaller()
    {
        _deduplication
            .Setup(s => s.CancelRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeduplicationHistoryLimitedException());

        var result = await BuildController().CancelJob(Guid.CreateVersion7());

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(403);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().Match<ProblemDetails>(
            p => p.Title == "Forbidden" && p.Detail == "Deduplication reads the tenant's whole history, which a history-limited caller cannot.");
    }

    [Fact]
    public async Task ADeniedAccessTheServiceDidNotMeanReachesTheErrorHandler()
    {
        _deduplication
            .Setup(s => s.StartRunAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("/var/lib/secret"));

        var act = () => BuildController().StartDeduplicationJob();

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task CancelJob_ReturnsOkWhenTheRunIsCancelled()
    {
        var id = Guid.CreateVersion7();
        _deduplication
            .Setup(s => s.CancelRunAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await BuildController().CancelJob(id);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should()
            .BeOfType<CancelJobResponse>().Which.Should().Match<CancelJobResponse>(
                r => r.Cancelled && r.JobId == id && r.Message == "Job cancellation requested");
    }

    [Fact]
    public async Task CancelJob_Returns404WhenThereIsNoRunToCancel()
    {
        _deduplication
            .Setup(s => s.CancelRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await BuildController().CancelJob(Guid.CreateVersion7());

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(404);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().Match<ProblemDetails>(
            p => p.Title == "Not Found" && p.Detail == "Job not found or already completed");
    }

    [Fact]
    public async Task GetJobStatus_ReturnsTheRunWhenItIsTheTenantsLatest()
    {
        var status = new DeduplicationJobStatus { JobId = Guid.CreateVersion7(), State = DeduplicationJobState.Running };
        _deduplication
            .Setup(s => s.GetRunStatusAsync(status.JobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(status);

        var result = await BuildController().GetJobStatus(status.JobId);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(status);
    }

    [Fact]
    public async Task GetJobStatus_Returns404WhenTheRunIsNotTheTenantsLatest()
    {
        _deduplication
            .Setup(s => s.GetRunStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DeduplicationJobStatus?)null);

        var result = await BuildController().GetJobStatus(Guid.CreateVersion7());

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetCurrentJobStatus_ReturnsTheTenantsLatestRunWithoutAnId()
    {
        var status = new DeduplicationJobStatus
        {
            JobId = Guid.CreateVersion7(),
            State = DeduplicationJobState.Running,
        };
        _deduplication
            .Setup(s => s.GetCurrentRunStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(status);

        var result = await BuildController().GetCurrentJobStatus();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CurrentDeduplicationRunResponse>()
            .Which.Run.Should().BeSameAs(status);
    }

    [Fact]
    public async Task GetCurrentJobStatus_AnswersOkWithANullRunWhenTheTenantHasHadNoRun()
    {
        _deduplication
            .Setup(s => s.GetCurrentRunStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((DeduplicationJobStatus?)null);

        var result = await BuildController().GetCurrentJobStatus();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CurrentDeduplicationRunResponse>()
            .Which.Run.Should().BeNull();
    }

    [Fact]
    public void StartAndCancelInvalidateTheCurrentStatusQuery()
    {
        foreach (var action in new[] { nameof(DeduplicationController.StartDeduplicationJob), nameof(DeduplicationController.CancelJob) })
        {
            var attribute = typeof(DeduplicationController).GetMethod(action)!
                .GetCustomAttributes(typeof(RemoteCommandAttribute), false)
                .Cast<RemoteCommandAttribute>().Single();

            attribute.Invalidates.Should().Contain(nameof(DeduplicationController.GetCurrentJobStatus), action);
        }
    }

    [Fact]
    public async Task GetRecordLinkedRecords_ReturnsTheWholeGroupForANonPrimaryMember()
    {
        var canonicalId = Guid.CreateVersion7();
        var primaryId = Guid.CreateVersion7();
        var nonPrimaryId = Guid.CreateVersion7();

        _deduplication
            .Setup(s => s.GetLinkedRecordAsync(RecordType.Bolus, nonPrimaryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LinkedRecord
            {
                CanonicalId = canonicalId,
                // Deliberately not the requested type, so the assertion below pins the response
                // to the route value rather than to whatever the link row happens to carry.
                RecordType = RecordType.Note,
                RecordId = nonPrimaryId,
                IsPrimary = false
            });
        _deduplication
            .Setup(s => s.GetLinkedRecordsAsync(canonicalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new LinkedRecord { CanonicalId = canonicalId, RecordId = primaryId, IsPrimary = true },
                new LinkedRecord { CanonicalId = canonicalId, RecordId = nonPrimaryId, IsPrimary = false }
            ]);

        var result = await BuildController()
            .GetRecordLinkedRecords(RecordType.Bolus, nonPrimaryId.ToString());

        var response = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<LinkedRecordsResponse>().Subject;
        response.CanonicalId.Should().Be(canonicalId);
        response.RecordType.Should().Be(RecordType.Bolus);
        response.LinkedRecords.Select(r => r.RecordId).Should().Equal(primaryId, nonPrimaryId);
    }

    [Fact]
    public async Task GetRecordLinkedRecords_Returns404ForAnUnlinkedRecord()
    {
        _deduplication
            .Setup(s => s.GetLinkedRecordAsync(
                It.IsAny<RecordType>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((LinkedRecord?)null);

        var result = await BuildController()
            .GetRecordLinkedRecords(RecordType.Bolus, Guid.CreateVersion7().ToString());

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetRecordLinkedRecords_Returns400ForAnIdThatIsNotAGuid()
    {
        var result = await BuildController()
            .GetRecordLinkedRecords(RecordType.Bolus, "not-a-guid");

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(400);
        _deduplication.Verify(
            s => s.GetLinkedRecordAsync(
                It.IsAny<RecordType>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
