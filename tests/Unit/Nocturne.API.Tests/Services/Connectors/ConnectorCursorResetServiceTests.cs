using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// <see cref="ConnectorCursorResetService.ResetConnectorAsync"/> forces a full re-pull of one connector
/// in a scope opened on its tenant, and answers with a failure instead of throwing one.
/// </summary>
public class ConnectorCursorResetServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IConnectorSyncService> _sync = new();

    private ConnectorCursorResetService Service(bool scoped = true) => new(
        Mock.Of<IConnectorConfigurationRepository>(),
        Mock.Of<ITenantRepository>(),
        _sync.Object,
        scoped
            ? new SettableTenantAccessor(new TenantContext(Guid.CreateVersion7(), "home", "Home", true, false))
            : new SettableTenantAccessor(),
        Mock.Of<IServiceProvider>(),
        new FakeTimeProvider(Now),
        NullLogger<ConnectorCursorResetService>.Instance);

    [Fact]
    public async Task AReset_RePullsTheWindowUpToNow()
    {
        SyncRequest? sent = null;
        _sync.Setup(s => s.TriggerSyncAsync("nightscout", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, SyncRequest, CancellationToken>((_, request, _) => sent = request)
            .ReturnsAsync(new SyncResult { Success = true });
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await Service().ResetConnectorAsync("nightscout", from, [SyncDataType.Boluses], CancellationToken.None);

        result.Success.Should().BeTrue();
        sent!.IsReset.Should().BeTrue("the sync clears the connector's state before it reads");
        sent.From.Should().Be(from);
        sent.To.Should().Be(Now.UtcDateTime);
        sent.DataTypes.Should().Equal(SyncDataType.Boluses);
    }

    [Fact]
    public async Task AScopeOnNoTenant_Throws_AndDoesNotSync()
    {
        var act = () => Service(scoped: false).ResetConnectorAsync("nightscout", null, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _sync.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ADefect_IsAFailureThatDoesNotCarryItsMessage()
    {
        SyncThrows(new NullReferenceException("synthetic-secret"));

        var result = await Service().ResetConnectorAsync("nightscout", null, null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ATimeout_IsAFailure()
    {
        SyncThrows(new OperationCanceledException("timed out"));

        (await Service().ResetConnectorAsync("nightscout", null, null, CancellationToken.None)).Success.Should().BeFalse();
    }

    [Fact]
    public async Task ACallerCancellation_IsThrown()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        SyncThrows(new OperationCanceledException(cts.Token));

        var act = () => Service().ResetConnectorAsync("nightscout", null, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private void SyncThrows(Exception failure) =>
        _sync.Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
}
