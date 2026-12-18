using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class AuthenticationFailureReasonTests
{
    private sealed class TestConfig : BaseConnectorConfiguration;

    private sealed class TestConnectorService : BaseConnectorService<TestConfig>
    {
        public TestConnectorService()
            : base(new HttpClient(),
                new ConnectorServerResolver<TestConfig>(null, null, null),
                NullLogger<TestConnectorService>.Instance,
                new RecordingRetryDelayStrategy(), timeProvider: TimeProvider.System)
        {
        }

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request,
            TestConfig config,
            CancellationToken cancellationToken)
            => Task.FromResult(new SyncResult { Success = true });

        public void FailAuthentication(ConnectorSyncReason reason, string? detail = null) =>
            TrackFailedAuthentication(reason, detail);
        public void Succeed() => TrackSuccessfulRequest();
        public SyncResult Refused() => AuthenticationFailedResult();
        public void Refuse(string reason) => TrackRefusedRequest(new OutboundRefusedException(reason, isFinal: true), "A request");
    }

    [Fact]
    public void RecordedReason_IsWhatTheRefusalReports()
    {
        var service = new TestConnectorService();

        service.FailAuthentication(ConnectorSyncReason.SignInAccountLocked, "locked for 30 minutes");

        var result = service.Refused();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountLocked);
        result.Message.Should().Be("locked for 30 minutes");
    }

    [Fact]
    public void ARefusalWithNoRecordedSignInFailure_IsARefusedRequestNotASignInFailure()
    {
        var service = new TestConnectorService();

        service.Refuse("not sent");

        var result = service.Refused();
        result.Reason.Should().Be(ConnectorSyncReason.RequestRefused);
        result.Message.Should().Be("not sent");
    }

    [Fact]
    public void ARecordedSignInFailure_WinsOverARefusedRequest()
    {
        var service = new TestConnectorService();

        service.FailAuthentication(ConnectorSyncReason.SignInCredentialsRefused);
        service.Refuse("not sent");

        service.Refused().Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    /// <summary>
    ///     A sign-in that failed with nothing recorded proves nothing about the credentials, so it is
    ///     never worded as a refusal of them.
    /// </summary>
    [Fact]
    public void SuccessAfterRecordedReason_RefusalSaysNothingAboutTheCredentials()
    {
        var service = new TestConnectorService();

        service.FailAuthentication(ConnectorSyncReason.SignInCredentialsRefused, "refused");
        service.Succeed();

        var result = service.Refused();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        result.Message.Should().Be("Sign-in failed: SignInUnavailable");
        result.Errors.Should().ContainSingle().Which.Should().Be(result.Message);
        ConnectorErrorCategory.Classify(false, null, result.Message).Should().Be(
            ConnectorErrorCategory.Upstream, "the stored message is classified as the outage it is");
    }
}
