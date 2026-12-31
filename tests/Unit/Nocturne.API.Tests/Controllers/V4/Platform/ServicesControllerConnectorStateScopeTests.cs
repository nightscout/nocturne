using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Core.Models.Connectors;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

/// <summary>
/// The services endpoints read stored records with <c>devices.read</c>; the state of a server connector
/// needs <c>connectors.read</c>, and a sync's counts need a caller who reads all history.
/// </summary>
public class ServicesControllerConnectorStateScopeTests
{
    private static readonly DateTimeOffset SyncedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Mock<IDataSourceService> _sources = new();
    private readonly Mock<IConnectionService> _connections = new();
    private readonly Mock<IConnectorSyncService> _sync = new();

    private ServicesController Controller(bool clamped = false, params string[] scopes) => new(
        _sources.Object, _connections.Object, Mock.Of<IConnectorHealthService>(), _sync.Object,
        Mock.Of<ILogger<ServicesController>>())
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton(Mock.Of<ICategoryReadContext>(c => c.IsHistoryClamped == clamped))
                    .BuildServiceProvider(),
                Items = { ["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(scopes) },
            },
        },
    };

    private static T Body<T>(ActionResult<T> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<T>().Subject;

    private void SetUpConnections() => _connections
        .Setup(c => c.GetConnectionsAsync(It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(() => new ConnectionsOverview
        {
            Connections =
            [
                new Connection
                {
                    Id = "never-stored", Kind = ConnectionKind.Connector, Status = ConnectionStatus.Error, LastSyncAt = SyncedAt,
                },
                new Connection
                {
                    Id = "stored", Kind = ConnectionKind.Connector, Status = ConnectionStatus.Error, LastSyncAt = SyncedAt,
                    ErrorReason = default(ConnectorSyncReason), TotalRecords = 10, RecordsLast24Hours = 2,
                    OtherPerson = new ListedPerson("p2", "Bob"),
                    ErrorRead = new ConnectorFailedRead(default), SourceEnd = ConnectorSourceEnd.MyLifeCloud,
                    TypesNotPermitted = ["Boluses"], AapsSettingsNotPermitted = AapsSettingsNotPermitted.NoToken, LastPumpUploadAt = SyncedAt,
                },
            ],
        });

    [Fact]
    public async Task Connections_WithoutConnectorsRead_ListAConnectorOnlyAsTheSourceOfItsRecords()
    {
        SetUpConnections();

        var overview = Body(await Controller(scopes: Scope.DevicesRead).GetConnections());

        var connector = overview.Connections.Should().ContainSingle().Subject;
        connector.Id.Should().Be("stored");
        connector.Status.Should().Be(ConnectionStatus.Active);
        connector.TotalRecords.Should().Be(10);
        connector.LastSyncAt.Should().BeNull();
        connector.ErrorReason.Should().BeNull();
        connector.ErrorRead.Should().BeNull();
        connector.SourceEnd.Should().BeNull();
        connector.TypesNotPermitted.Should().BeEmpty();
        connector.AapsSettingsNotPermitted.Should().BeNull();
        connector.LastPumpUploadAt.Should().BeNull();
    }

    [Theory]
    [InlineData(Scope.ConnectorsRead)]
    [InlineData(Scope.ConnectorsReadWrite)]
    public async Task Connections_WithConnectorsRead_KeepTheSyncState(string scope)
    {
        SetUpConnections();

        var overview = Body(await Controller(scopes: [Scope.DevicesRead, scope]).GetConnections());

        overview.Connections.Should().HaveCount(2)
            .And.OnlyContain(c => c.Status == ConnectionStatus.Error && c.LastSyncAt == SyncedAt);
    }

    [Theory]
    [InlineData(Scope.DevicesRead, false)]
    [InlineData(Scope.ConnectorsRead, false)]
    [InlineData(Scope.ConnectorsReadWrite, true)]
    public async Task Connections_NameAnotherPersonOfTheAccount_OnlyToWhoMayAnswer(string scope, bool named)
    {
        SetUpConnections();

        var overview = Body(await Controller(scopes: [Scope.DevicesRead, scope]).GetConnections());

        overview.Connections.Single(c => c.Id == "stored").OtherPerson?.Name.Should().Be(named ? "Bob" : null);
        overview.Connections.Any(c => c.OtherPerson is not null).Should().Be(named);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sources_ShowTheLastSync_OnlyWithConnectorsRead(bool mayRead)
    {
        DataSourceInfo Source() => new() { Id = "a", LastSuccessfulSync = SyncedAt, TotalEntries = 7 };
        _sources.Setup(s => s.GetActiveDataSourcesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [Source()]);
        _sources.Setup(s => s.GetDataSourceInfoAsync("a", It.IsAny<CancellationToken>())).ReturnsAsync(Source);
        var controller = Controller(scopes: mayRead ? [Scope.DevicesRead, Scope.ConnectorsRead] : [Scope.DevicesRead]);

        var listed = Body(await controller.GetActiveDataSources()).Single();
        var single = Body(await controller.GetDataSource("a"));

        listed.TotalEntries.Should().Be(7);
        listed.LastSuccessfulSync.HasValue.Should().Be(mayRead);
        single.LastSuccessfulSync.HasValue.Should().Be(mayRead);
    }

    [Theory]
    [InlineData(false, Scope.TherapyRead, 3, 3, 1)]
    [InlineData(false, Scope.TherapyRead, 0, 0, 1)]
    [InlineData(false, Scope.ConnectorsRead, 3, 3, 0)]
    [InlineData(false, Scope.ConnectorsRead, 0, null, null)]
    [InlineData(true, Scope.TherapyRead, 3, null, null)]
    public void WhatASyncCouldNotRead_IsShownOfTheWholeHistoryAndWithTheTherapyScope(
        bool clamped, string scope, int unread, int? doses, int? programs)
    {
        var context = Controller(clamped, Scope.ConnectorsRead, scope).HttpContext;
        var status = new Nocturne.API.Models.ConnectorStatusDto
        {
            Id = "nightscout", Name = "Nightscout", Status = Nocturne.Core.Models.Services.ConnectionStatus.Active,
            Unread = new() { Doses = unread, BasalPrograms = [new UnreadableBasalProgram("Night", false, true)] },
        };

        var shown = Nocturne.API.Authorization.ConnectorStateReadScopeGuard.Redact(status, context).Unread;

        shown?.Doses.Should().Be(doses);
        shown?.BasalPrograms.Count.Should().Be(programs);
        (shown is null).Should().Be(doses is null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASync_AnswersItsCounts_OnlyToACallerWhoReadsAllHistory(bool clamped)
    {
        _sync.Setup(s => s.TriggerSyncAsync("dexcom", It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SyncResult
            {
                Success = true,
                Message = "41 items",
                ItemsSynced = new() { [SyncDataType.Boluses] = 41 },
            });
        var controller = Controller(clamped, Scope.ConnectorsReadWrite);

        var synced = Body(await controller.TriggerConnectorSync("dexcom", new SyncRequest(), CancellationToken.None));
        var reset = Body(await controller.ResetConnectorCursor("dexcom", new ResetCursorRequest(), CancellationToken.None));

        foreach (var result in new[] { synced, reset })
        {
            result.Success.Should().BeTrue();
            result.ItemsSynced.Values.Sum().Should().Be(clamped ? 0 : 41);
            (result.Message ?? "").Contains("41").Should().Be(!clamped);
        }
    }
}
