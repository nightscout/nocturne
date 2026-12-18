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

        public void FailAuthentication(string reason) => TrackFailedAuthentication(reason);
        public void Succeed() => TrackSuccessfulRequest();
        public SyncResult Refused() => AuthenticationFailedResult();
        public void Refuse(string reason) => TrackRefusedRequest(new OutboundRefusedException(reason, isFinal: true), "A request");
    }

    [Fact]
    public void RecordedReason_IsWhatTheRefusalReports()
    {
        var service = new TestConnectorService();

        service.FailAuthentication("Could not reach the site");

        service.Refused().Message.Should().Be("Could not reach the site");
        service.Refused().Reason.Should().Be(ConnectorSyncReason.SignInFailed);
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

        service.FailAuthentication("Could not reach the site");
        service.Refuse("not sent");

        service.Refused().Reason.Should().Be(ConnectorSyncReason.SignInFailed);
    }

    [Fact]
    public void SuccessAfterRecordedReason_RefusalFallsBackToGenericWording()
    {
        var service = new TestConnectorService();

        service.FailAuthentication("Could not reach the site");
        service.Succeed();

        var result = service.Refused();
        result.Message.Should().Be("Authentication failed");
        result.Errors.Should().ContainSingle().Which.Should().Be("Authentication failed for test");
    }
}
