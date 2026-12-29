using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Models;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

public class TimezoneTimelineControllerRecorrectTests
{
    private static readonly DateTime From = new(2026, 6, 17, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ITenantAccessor Tenant = SettableTenantAccessor.Resolved(Guid.NewGuid());

    private readonly DelegatedConnectorSyncLimiter _limiter = new();

    private readonly Mock<ITimezoneRecorrectionService> _recorrections = new();

    private readonly DefaultHttpContext _http = new();

    private TimezoneTimelineController Controller => new(Mock.Of<ITimezoneTimelineService>(), _recorrections.Object)
    {
        ControllerContext = new ControllerContext { HttpContext = _http },
    };

    [Fact]
    public async Task GetConnectors_NamesEachListedConnector_AndWhereItLeavesData()
    {
        _recorrections.Setup(r => r.ListConnectorsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ConnectorTimelineReader("glooko", "Glooko", From),
            new ConnectorTimelineReader("myfitnesspal", "MyFitnessPal", DateTime.UnixEpoch),
        ]);

        var result = await Controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[]
        {
            new TimelineConnector("glooko", "Glooko", From),
            new TimelineConnector("myfitnesspal", "MyFitnessPal", null),
        });
    }

    [Fact]
    public async Task Recorrect_StartsFromTheBoundOfTheRequest_AndAnswersWhatIsRunning()
    {
        var running = new Recorrection(true, From, [new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Waiting)]);
        _recorrections.Setup(r => r.ListConnectorsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _recorrections.Setup(r => r.StartAsync(From, It.IsAny<CancellationToken>())).ReturnsAsync(running);

        var result = await Controller.Recorrect(new RecorrectRequest(From), _limiter, Tenant, CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeSameAs(running);
    }

    [Fact]
    public async Task GetRecorrection_AnswersTheLatest()
    {
        var latest = new Recorrection(false, From, [new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Resynced)]);
        _recorrections.Setup(r => r.GetLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(latest);

        var result = await Controller.GetRecorrection(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeSameAs(latest);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    public async Task WhatWasNotRead_IsShownToACallerWhoReadsTheWholeHistory(bool clamped, int unread)
    {
        _http.RequestServices = new ServiceCollection()
            .AddSingleton(Mock.Of<ICategoryReadContext>(c => c.IsHistoryClamped == clamped))
            .BuildServiceProvider();
        _recorrections.Setup(r => r.GetLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Recorrection(false, From,
            [new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.CutShort, From, Unreadable: 3, UnreadableDoses: 3)]));

        var result = await Controller.GetRecorrection(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeOfType<Recorrection>().Which.Outcomes.Should().ContainSingle()
            .Which.Should().Be(new RecorrectOutcome(
                "glooko", "Glooko", RecorrectOutcomeKind.CutShort, clamped ? null : From, unread, unread));
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken, false)]
    [InlineData(AuthType.SessionCookie, true)]
    public async Task Recorrect_CountsAgainstTheHourlySyncsOfADelegatedCredentialOnly(AuthType authType, bool unlimited)
    {
        _http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = authType };
        _recorrections.Setup(r => r.ListConnectorsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new ConnectorTimelineReader("glooko", "Glooko", From), new ConnectorTimelineReader("tandem", "Tandem", From)]);
        _recorrections.Setup(r => r.StartAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new Recorrection(true, From, []));
        for (var i = 0; i < DelegatedConnectorSyncLimiter.PermitLimit; i++)
            (await Controller.Recorrect(new RecorrectRequest(null), _limiter, Tenant, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();

        var result = await Controller.Recorrect(new RecorrectRequest(null), _limiter, Tenant, CancellationToken.None);

        if (unlimited)
            result.Result.Should().BeOfType<OkObjectResult>();
        else
            result.Result.Should().BeOfType<RateLimitRejectionResult>();
        _recorrections.Verify(
            r => r.StartAsync(null, It.IsAny<CancellationToken>()),
            Times.Exactly(DelegatedConnectorSyncLimiter.PermitLimit + (unlimited ? 1 : 0)));
    }
}
