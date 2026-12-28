using Nocturne.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.NotificationActionHandlers;

/// <summary>
/// The Acknowledge action on an in-app alert notification reaches the one acknowledgement decision
/// with the authority the run was admitted with, so it cannot acknowledge for everyone on behalf of a
/// member who could only mute from the HTTP endpoint.
/// </summary>
[Trait("Category", "Unit")]
public class AlertActionHandlerTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly Mock<IAlertAcknowledgementService> _acknowledgement = new();

    private AlertActionHandler CreateHandler(ITenantAccessor? tenant = null) => new(
        _acknowledgement.Object,
        tenant ?? SettableTenantAccessor.Resolved(Tenant),
        NullLogger<AlertActionHandler>.Instance);

    private static AlertAcknowledgementAuthority Caller(Guid subjectId, params string[] grantedScopes) =>
        new(subjectId, grantedScopes.ToHashSet());

    [Theory]
    [InlineData(AlertAcknowledgementOutcome.Muted, Scope.DeviceNotify)]
    [InlineData(AlertAcknowledgementOutcome.Acknowledged, Scope.AlertsReadWrite)]
    public async Task Ack_passes_the_admitted_authority_to_the_decision(
        AlertAcknowledgementOutcome decided, string grantedScope)
    {
        var excursionId = Guid.NewGuid();
        var subjectId = Guid.NewGuid();
        var caller = Caller(subjectId, grantedScope);
        _acknowledgement
            .Setup(s => s.AcknowledgeExcursionAsync(
                Tenant, excursionId, It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(), true,
                It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync(decided);

        var result = await CreateHandler().HandleAsync(
            Guid.NewGuid(), NotificationActionId.Ack.ToWireString(), subjectId.ToString(), caller,
            excursionId.ToString(), null);

        result.Should().Be(NotificationActionResult.Completed);
        _acknowledgement.Verify(
            s => s.AcknowledgeExcursionAsync(Tenant, excursionId, $"user:{subjectId}", caller, true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task Ack_without_a_request_acknowledges_with_the_admitted_authority()
    {
        var subjectId = Guid.NewGuid();
        var excursionId = Guid.NewGuid();
        var caller = Caller(subjectId, Scope.DeviceNotify);

        var result = await CreateHandler().HandleAsync(
            Guid.NewGuid(), NotificationActionId.Ack.ToWireString(), subjectId.ToString(), caller,
            excursionId.ToString(), null);

        result.Should().Be(NotificationActionResult.Completed);
        _acknowledgement.Verify(
            s => s.AcknowledgeExcursionAsync(Tenant, excursionId, $"user:{subjectId}", caller, true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task Ack_without_a_tenant_is_not_handled()
    {
        var subjectId = Guid.NewGuid();

        var result = await CreateHandler(Mock.Of<ITenantAccessor>()).HandleAsync(
            Guid.NewGuid(), NotificationActionId.Ack.ToWireString(), subjectId.ToString(),
            Caller(subjectId, Scope.AlertsReadWrite), Guid.NewGuid().ToString(), null);

        result.Should().Be(NotificationActionResult.NotHandled);
        _acknowledgement.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Dismiss_archives_without_acknowledging()
    {
        var subjectId = Guid.NewGuid();

        var result = await CreateHandler().HandleAsync(
            Guid.NewGuid(), NotificationActionId.Dismiss.ToWireString(), subjectId.ToString(),
            Caller(subjectId, Scope.AlertsReadWrite), Guid.NewGuid().ToString(), null);

        result.Should().Be(NotificationActionResult.Dismissed);
        _acknowledgement.VerifyNoOtherCalls();
    }
}
