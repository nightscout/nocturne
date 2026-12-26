using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     The reason a failed run stores is read off the failure's status code and exception kind
///     (<see cref="ConnectorFaults.ReasonOf(Exception)"/>), wherever the base catches it.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorFailureReasonTests
{
    private sealed class StoreException : DbException
    {
        public StoreException(Exception inner) : base("store failed", inner) { }
    }

    private static HttpRequestException Status(HttpStatusCode status) => new("refused", null, status);

    public static TheoryData<string, Exception, ConnectorSyncReason?> Kinds() => new()
    {
        { "401", Status(HttpStatusCode.Unauthorized), ConnectorSyncReason.AccessRefused },
        { "403", Status(HttpStatusCode.Forbidden), ConnectorSyncReason.AccessRefused },
        { "429", Status(HttpStatusCode.TooManyRequests), ConnectorSyncReason.RateLimited },
        { "408", Status(HttpStatusCode.RequestTimeout), ConnectorSyncReason.SourceUnavailable },
        { "500", Status(HttpStatusCode.InternalServerError), ConnectorSyncReason.SourceUnavailable },
        { "503", Status(HttpStatusCode.ServiceUnavailable), ConnectorSyncReason.SourceUnavailable },
        { "520", Status((HttpStatusCode)520), ConnectorSyncReason.SourceUnavailable },
        { "400", Status(HttpStatusCode.BadRequest), null },
        { "404", Status(HttpStatusCode.NotFound), null },
        { "refused again", new SourceRefusedAccessException("no access", Status(HttpStatusCode.Forbidden)), ConnectorSyncReason.AccessRefused },
        { "DNS", new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"), ConnectorSyncReason.SourceUnreachable },
        { "TLS", new HttpRequestException(HttpRequestError.SecureConnectionError, "ssl"), ConnectorSyncReason.SourceUnreachable },
        { "socket in a request", new HttpRequestException("reset", new SocketException((int)SocketError.ConnectionReset)), ConnectorSyncReason.SourceUnreachable },
        { "socket in a read", new IOException("read", new SocketException((int)SocketError.ConnectionReset)), ConnectorSyncReason.SourceUnreachable },
        { "cut off body", new HttpIOException(HttpRequestError.ResponseEnded), ConnectorSyncReason.SourceUnreachable },
        { "request timeout", new TaskCanceledException("timeout", new TimeoutException()), ConnectorSyncReason.SourceUnreachable },
        { "resilience timeout", new TimeoutRejectedException("timeout", new OperationCanceledException()), ConnectorSyncReason.SourceUnreachable },
        { "open circuit", new BrokenCircuitException(), ConnectorSyncReason.SourceUnavailable },
        { "unknown host refused", new OutboundRefusedException("Could not find 'x'"), ConnectorSyncReason.SourceUnreachable },
        { "final refusal", new OutboundRefusedException("link-local", isFinal: true), ConnectorSyncReason.RequestRefused },
        { "bad address", new UnusableConnectorAddressException("must be http"), ConnectorSyncReason.RequestRefused },
        { "JSON", new JsonException("'<' is invalid"), ConnectorSyncReason.AnswerUnreadable },
        { "JSON in a request", new HttpRequestException("Request failed", new JsonException()), ConnectorSyncReason.AnswerUnreadable },
        { "named by its thrower", new SourceFetchException("422", ConnectorSyncReason.RateLimited), ConnectorSyncReason.RateLimited },
        { "a run Nocturne stopped", new OperationCanceledException(), null },
        { "store over a socket", new InvalidOperationException("transient", new StoreException(new SocketException())), null },
        { "store the connector holds", new ConnectorStoreUnavailableException("down", new TimeoutException()), null },
        { "a request without a kind", new HttpRequestException("?"), null },
        { "a defect", new InvalidOperationException("?"), null },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AFailureNamesItsCauseByItsKind(string kind, Exception ex, ConnectorSyncReason? expected) =>
        ConnectorFaults.ReasonOf(ex).Should().Be(expected, kind);

    [Theory]
    [InlineData(400)]
    [InlineData(503)]
    public void ARefusedRequestKeepsItsStatus(int status)
    {
        var refused = Status((HttpStatusCode)status);

        ConnectorFaults.StatusOf(refused).Should().Be(status);
        ConnectorFaults.StatusOf(new SourceRefusedAccessException("no access", refused)).Should().Be(status);
        ConnectorFaults.StatusOf(new SourceFetchException("failed", FetchFailure.Of(refused))).Should().Be(status);
        ConnectorFaults.StatusOf(new InvalidOperationException("transient", new StoreException(refused))).Should().BeNull();
        ConnectorFaults.StatusOf(new TimeoutException("no answer", refused)).Should().BeNull("the cause is the timeout");
    }

    [Fact]
    public void EveryDataTypeIsARead() =>
        Enum.GetNames<ConnectorRead>().Should().BeEquivalentTo(
            [.. Enum.GetNames<SyncDataType>(), nameof(ConnectorRead.Treatments)]);

    [ConnectorRegistration("Probe", "probe", "PROBE", "Probe", Manufacturer = null, Relay = false)]
    private sealed class TestConfig : BaseConnectorConfiguration;

    private sealed class Probe(Func<Probe, SyncResult, Task> body) : BaseConnectorService<TestConfig>(
        new HttpClient(),
        new ConnectorServerResolver<TestConfig>(null, null, null),
        NullLogger<Probe>.Instance,
        new RecordingRetryDelayStrategy(),
        TimeProvider.System)
    {
        public static readonly HashSet<SyncDataType> Active = [SyncDataType.Glucose, SyncDataType.Boluses];

        protected override string ConnectorSource => "probe-source";
        public override string ServiceName => "Probe";

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            var result = new SyncResult { Success = true };
            await body(this, result);
            return result;
        }

        public Task<string?> Fetch(Func<Task<string?>> operation, Func<Task<bool>>? signIn = null) =>
            ExecuteWithRetryAsync(operation, signIn, maxRetries: 2);

        /// <summary>A fetch as a connector makes it: a null answer is a failed fetch.</summary>
        public async Task FetchType(
            SyncResult result, Func<Task<string?>> operation, Func<Task<bool>>? signIn = null,
            SyncDataType type = SyncDataType.Glucose)
        {
            if (await Fetch(operation, signIn) is null)
                RecordFetchFailure(result, type, Active);
        }

        public async Task FetchOrThrow(Func<Task<string?>> operation)
        {
            if (await Fetch(operation) is null)
                throw FetchFailed("Probe");
        }

        public void SignInRefused() => TrackFailedAuthentication(ConnectorSyncReason.SignInCredentialsRefused);
        public void PublishFailed(SyncResult result) => RecordPublishOutcome(result, SyncDataType.Glucose, 1, success: false);
        public void TypeError(SyncResult result, Exception ex) => RecordTypeSyncError(result, SyncDataType.Glucose, ex);
        public void TypeError(SyncResult result, ConnectorRead read, Exception ex) => RecordTypeSyncError(result, read, ex);
        public void StepError(SyncResult result, Exception ex) => RecordStepSyncError(result, "comparison", ex);
        public void RunError(SyncResult result, Exception ex) => RecordSyncError(result, ex);
        public void Named(SyncResult result, ConnectorSyncReason reason) => RecordNamedFailure(result, reason, "named");
        public void FetchWithoutARequest(SyncResult result) => RecordFetchFailure(result, SyncDataType.Glucose, Active);
        public void FetchError(SyncResult result, ConnectorSyncReason reason) => RecordFetchFailure(result, "fetch", reason);
    }

    private static Task<SyncResult> RunAsync(Func<Probe, SyncResult, Task> body) =>
        new Probe(body).SyncDataAsync(new TestConfig { Enabled = true });

    private static Task<SyncResult> RunAsync(Action<Probe, SyncResult> body) =>
        RunAsync((probe, result) =>
        {
            body(probe, result);
            return Task.CompletedTask;
        });

    private static Func<Task<string?>> Throws(Exception ex) => () => Task.FromException<string?>(ex);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.Unauthorized, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    public async Task ARequestRefusedForGoodNamesTheFetch(HttpStatusCode status, ConnectorSyncReason expected) =>
        (await RunAsync((probe, result) => probe.FetchType(result, Throws(Status(status))))).Reason.Should().Be(expected);

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, ConnectorSyncReason.RateLimited)]
    [InlineData(HttpStatusCode.BadGateway, ConnectorSyncReason.SourceUnavailable)]
    public async Task ARequestThatSpentItsAttemptsEndsTheRunWithItsCause(
        HttpStatusCode status, ConnectorSyncReason expected) =>
        (await RunAsync((probe, result) => probe.FetchType(result, Throws(Status(status))))).Reason.Should().Be(expected);

    private static async Task<ConnectorFailedRead?> FailedReadOf(Action<Probe, SyncResult> body) =>
        (await RunAsync(body)).FailedRead;

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ARefusedReadKeepsWhatWasReadAndTheNumber(HttpStatusCode status)
    {
        var expected = new ConnectorFailedRead(ConnectorRead.Boluses, (int)status);

        (await RunAsync(async (probe, result) =>
        {
            try
            {
                await probe.FetchType(result, Throws(Status(status)), type: SyncDataType.Boluses);
            }
            catch (HttpRequestException ex)
            {
                probe.TypeError(result, ConnectorRead.Boluses, ex);
            }
        })).FailedRead.Should().Be(expected);
        (await FailedReadOf((probe, result) => probe.TypeError(result, ConnectorRead.Boluses, Status(status)))).Should().Be(expected);
    }

    [Fact]
    public async Task AReadWithNoUsableAnswerHasNoNumber()
    {
        var onlyTheRead = new ConnectorFailedRead(ConnectorRead.Treatments);

        (await FailedReadOf((probe, result) => probe.TypeError(
            result, ConnectorRead.Treatments, new TaskCanceledException("timeout", new TimeoutException())))).Should().Be(onlyTheRead);
        (await FailedReadOf((probe, result) => probe.TypeError(result, ConnectorRead.Treatments, new JsonException()))).Should().Be(onlyTheRead);
    }

    [Fact]
    public async Task ANumberOfAnEarlierRequestIsNotKept() =>
        (await RunAsync(async (probe, result) =>
        {
            await probe.Fetch(Throws(Status(HttpStatusCode.BadRequest)));
            await probe.FetchType(result, () => Task.FromResult<string?>(null));
        })).FailedRead.Should().Be(new ConnectorFailedRead(ConnectorRead.Glucose));

    [Fact]
    public async Task AFailureThatIsNoReadNamesNone()
    {
        (await FailedReadOf((probe, result) => probe.TypeError(result, new InvalidOperationException("?")))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.TypeError(result, new ConnectorStoreUnavailableException("down", new TimeoutException())))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.TypeError(result, new OutboundRefusedException("link-local", isFinal: true)))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.PublishFailed(result))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.RunError(result, Status(HttpStatusCode.BadGateway)))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.FetchError(result, ConnectorSyncReason.RateLimited))).Should().BeNull();
        (await FailedReadOf((probe, result) => probe.StepError(result, Status(HttpStatusCode.BadGateway)))).Should().BeNull();
        (await RunAsync((probe, result) => probe.FetchType(
            result, Throws(Status(HttpStatusCode.Unauthorized)), () =>
            {
                probe.SignInRefused();
                return Task.FromResult(false);
            }))).FailedRead.Should().BeNull();
        (await FailedReadOf((probe, result) =>
        {
            probe.FetchWithoutARequest(result);
            probe.Named(result, ConnectorSyncReason.GlookoGlucoseUnitUnknown);
        })).Should().BeNull();
    }

    [Fact]
    public async Task TheFailedReadBelongsToTheFailureThatNamedTheRun()
    {
        (await FailedReadOf((probe, result) =>
        {
            probe.TypeError(result, ConnectorRead.Glucose, new SourceFetchException("?", new(ConnectorSyncReason.FetchFailed, 400)));
            probe.TypeError(result, ConnectorRead.Profiles, new SourceFetchException("?", new(ConnectorSyncReason.FetchFailed, 404)));
        })).Should().Be(new ConnectorFailedRead(ConnectorRead.Glucose, 400));
        (await FailedReadOf((probe, result) =>
        {
            probe.TypeError(result, ConnectorRead.Glucose, new SourceFetchException("?", new(ConnectorSyncReason.FetchFailed, 400)));
            probe.TypeError(result, ConnectorRead.Profiles, Status(HttpStatusCode.TooManyRequests));
            probe.PublishFailed(result);
        })).Should().Be(new ConnectorFailedRead(ConnectorRead.Profiles, 429));
        (await FailedReadOf((probe, result) =>
        {
            probe.PublishFailed(result);
            probe.TypeError(result, ConnectorRead.Profiles, Status(HttpStatusCode.TooManyRequests));
        })).Should().BeNull();
    }

    [Fact]
    public async Task ARequestThatTimedOutNamesASourceThatDidNotAnswer() =>
        (await RunAsync((probe, result) => probe.FetchType(result, Throws(new TaskCanceledException("timeout", new TimeoutException())))))
        .Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);

    [Fact]
    public async Task AnAnswerThatDoesNotParseNamesTheFetch() =>
        (await RunAsync((probe, result) => probe.FetchType(result, Throws(new JsonException()))))
        .Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);

    [Fact]
    public async Task AConnectionThatFailedNamesTheFetch() =>
        (await RunAsync((probe, result) => probe.FetchType(
            result, Throws(new HttpRequestException(HttpRequestError.ConnectionError)))))
        .Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);

    [Fact]
    public async Task ARefusalWhoseNewSignInFailedNamesTheSignIn() =>
        (await RunAsync((probe, result) => probe.FetchType(
            result, Throws(Status(HttpStatusCode.Unauthorized)), () =>
            {
                probe.SignInRefused();
                return Task.FromResult(false);
            })))
        .Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);

    [Fact]
    public async Task ARefusalOnEveryNewSessionNamesTheAccess() =>
        (await RunAsync((probe, result) => probe.FetchType(
            result, Throws(Status(HttpStatusCode.Unauthorized)), () => Task.FromResult(true))))
        .Reason.Should().Be(ConnectorSyncReason.AccessRefused);

    [Fact]
    public async Task AFetchRaisedByItsCallerKeepsTheCauseOfItsRequest() =>
        (await RunAsync((probe, _) => probe.FetchOrThrow(Throws(new JsonException()))))
        .Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);

    [Fact]
    public async Task AnAnswerOfNothingDoesNotTakeTheCauseOfAnEarlierRequest() =>
        (await RunAsync(async (probe, result) =>
        {
            await probe.Fetch(Throws(new JsonException()));
            await probe.FetchType(result, () => Task.FromResult<string?>(null));
        })).Reason.Should().Be(ConnectorSyncReason.FetchFailed);

    [Fact]
    public async Task ARunDoesNotTakeTheCauseOfAnEarlierRun()
    {
        var first = true;
        var probe = new Probe(async (probe, result) =>
        {
            if (first)
                await probe.FetchType(result, Throws(new JsonException()));
            else
                probe.FetchWithoutARequest(result);
            first = false;
        });
        (await probe.SyncDataAsync(new TestConfig { Enabled = true })).Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        (await probe.SyncDataAsync(new TestConfig { Enabled = true })).Reason.Should().Be(ConnectorSyncReason.FetchFailed);
    }

    [Fact]
    public async Task AnExceptionThatStopsATypeNamesTheRun() =>
        (await RunAsync((probe, result) => probe.TypeError(result, Status(HttpStatusCode.TooManyRequests))))
        .Reason.Should().Be(ConnectorSyncReason.RateLimited);

    [Fact]
    public async Task AnExceptionThatStopsTheRunNamesIt() =>
        (await RunAsync((probe, result) => probe.RunError(result, Status(HttpStatusCode.ServiceUnavailable))))
        .Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);

    [Fact]
    public async Task AnExceptionThatLeavesTheRunNamesIt() =>
        (await RunAsync((_, _) => Task.FromException(Status(HttpStatusCode.TooManyRequests))))
        .Reason.Should().Be(ConnectorSyncReason.RateLimited);

    [Fact]
    public async Task ADefectNamesNoCause() =>
        (await RunAsync((probe, result) => probe.TypeError(result, new InvalidOperationException("?"))))
        .Reason.Should().Be(ConnectorSyncReason.Failed);

    [Fact]
    public async Task TheFirstNamedCauseNamesTheRun() =>
        (await RunAsync((probe, result) =>
        {
            probe.TypeError(result, Status(HttpStatusCode.TooManyRequests));
            probe.PublishFailed(result);
            probe.TypeError(result, new JsonException());
        })).Reason.Should().Be(ConnectorSyncReason.RateLimited);

    [Fact]
    public async Task ARejectedPublishDoesNotNameARunAFailedFetchStarted() =>
        (await RunAsync((probe, result) =>
        {
            probe.FetchError(result, ConnectorSyncReason.FetchFailed);
            probe.PublishFailed(result);
        })).Reason.Should().Be(ConnectorSyncReason.FetchFailed);

    [Fact]
    public async Task AFailedFetchDoesNotNameARunARejectedPublishStarted() =>
        (await RunAsync((probe, result) =>
        {
            probe.PublishFailed(result);
            probe.FetchError(result, ConnectorSyncReason.RateLimited);
        })).Reason.Should().Be(ConnectorSyncReason.PublishFailed);

    [Fact]
    public async Task ACauseOutranksAnEarlierFailureThatNamesNone() =>
        (await RunAsync((probe, result) =>
        {
            probe.TypeError(result, new InvalidOperationException("?"));
            probe.FetchError(result, ConnectorSyncReason.FetchFailed);
            probe.TypeError(result, new JsonException());
        })).Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);

    [Theory]
    [InlineData(ConnectorSyncReason.FetchFailed)]
    [InlineData(ConnectorSyncReason.AccessRefused)]
    [InlineData(ConnectorSyncReason.RateLimited)]
    [InlineData(ConnectorSyncReason.SourceUnreachable)]
    [InlineData(ConnectorSyncReason.SourceUnavailable)]
    [InlineData(ConnectorSyncReason.AnswerUnreadable)]
    public async Task AFailureAPersonCanActOnNamesTheRunOverAFailedFetch(ConnectorSyncReason fetch) =>
        (await RunAsync((probe, result) =>
        {
            probe.FetchError(result, fetch);
            probe.Named(result, ConnectorSyncReason.GlookoGlucoseUnitUnknown);
        })).Reason.Should().Be(ConnectorSyncReason.GlookoGlucoseUnitUnknown);
}
