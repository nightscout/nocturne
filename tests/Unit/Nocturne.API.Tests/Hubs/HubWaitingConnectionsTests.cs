using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Hubs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// Covers <see cref="HubWaitingConnections"/>: an address holds a bounded number of hub connections that
/// nobody has signed in on, and signed-in ones are not counted.
/// </summary>
[Trait("Category", "Unit")]
public class HubWaitingConnectionsTests
{
    private const string Home = "203.0.113.7";

    private readonly HubWaitingConnections _filter = new();
    private int _connections;

    private sealed class TestHttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class StubHub : Hub
    {
        public void Method()
        {
        }
    }

    private HubCallerContext Connection(string address = Home, bool signedIn = false)
    {
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Parse(address);
        request.Items["TenantContext"] =
            new TenantContext(Guid.NewGuid(), "default", "Default", IsActive: true, IsDemo: false);
        if (signedIn)
        {
            request.Items["AuthContext"] = new AuthContext
            {
                IsAuthenticated = true, AuthType = AuthType.InstanceKey,
            };
        }

        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature { HttpContext = request });

        var caller = new Mock<HubCallerContext>();
        caller.SetupGet(c => c.ConnectionId).Returns($"conn-{++_connections}");
        caller.SetupGet(c => c.Features).Returns(features);
        caller.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
        return caller.Object;
    }

    private static HubLifetimeContext Lifetime(HubCallerContext caller) =>
        new(caller, Mock.Of<IServiceProvider>(), new StubHub());

    private Task Open(HubCallerContext caller) => _filter.OnConnectedAsync(Lifetime(caller), _ => Task.CompletedTask);

    private Task Close(HubCallerContext caller) =>
        _filter.OnDisconnectedAsync(Lifetime(caller), null, (_, _) => Task.CompletedTask);

    private Task Call(HubCallerContext caller, Action during) =>
        _filter.InvokeMethodAsync(
            new HubInvocationContext(
                caller, Mock.Of<IServiceProvider>(), new StubHub(),
                typeof(StubHub).GetMethod(nameof(StubHub.Method))!, []),
            _ =>
            {
                during();
                return ValueTask.FromResult<object?>(null);
            }).AsTask();

    private async Task<List<HubCallerContext>> Fill(Func<int, string>? address = null)
    {
        var opened = new List<HubCallerContext>();
        for (var i = 0; i < HubWaitingConnections.MaxPerAddress; i++)
        {
            opened.Add(Connection(address?.Invoke(i) ?? Home));
            await Open(opened[^1]);
        }

        return opened;
    }

    [Fact]
    public async Task An_address_holds_up_to_the_limit_and_another_address_has_its_own()
    {
        await Fill();

        await FluentActions.Awaiting(() => Open(Connection())).Should().ThrowAsync<HubException>();
        await FluentActions.Awaiting(() => Open(Connection("203.0.113.8"))).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_connection_with_a_credential_on_its_upgrade_request_is_not_counted()
    {
        for (var i = 0; i <= HubWaitingConnections.MaxPerAddress; i++)
            await Open(Connection(signedIn: true));
        await Fill();

        await FluentActions.Awaiting(() => Open(Connection(signedIn: true))).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_sign_in_makes_room_and_a_call_without_one_does_not()
    {
        var opened = await Fill();

        await Call(opened[0], () => { });
        await FluentActions.Awaiting(() => Open(Connection())).Should().ThrowAsync<HubException>();

        await Call(opened[0], () => HubAuthorizationState.Grant(opened[0], new HubAuthorization(
            Guid.NewGuid(), new HashSet<string>(), HubCredentialKind.Subject, Guid.NewGuid(), HistoryClamped: false)));
        await FluentActions.Awaiting(() => Open(Connection())).Should().NotThrowAsync();

        // The one that signed in was given back already, so its end makes no second place.
        await Close(opened[0]);
        await FluentActions.Awaiting(() => Open(Connection())).Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task A_closed_connection_makes_room()
    {
        var opened = await Fill();

        await Close(opened[0]);

        await FluentActions.Awaiting(() => Open(Connection())).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_connection_that_the_hub_refuses_is_not_held()
    {
        for (var i = 0; i < HubWaitingConnections.MaxPerAddress; i++)
        {
            await FluentActions.Awaiting(() => _filter.OnConnectedAsync(
                Lifetime(Connection()), _ => throw new HubException("refused"))).Should().ThrowAsync<HubException>();
        }

        await FluentActions.Awaiting(() => Open(Connection())).Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_IPv6_customer_counts_as_one_address()
    {
        await Fill(i => $"2001:db8:1:2::{i + 1:x}");

        await FluentActions.Awaiting(() => Open(Connection("2001:db8:1:2:ffff::1"))).Should().ThrowAsync<HubException>();
        await FluentActions.Awaiting(() => Open(Connection("2001:db8:1:3::1"))).Should().NotThrowAsync();
    }
}
