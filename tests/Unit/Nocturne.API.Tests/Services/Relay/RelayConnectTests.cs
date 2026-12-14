using System.Net;
using System.Text.Json.Nodes;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>Connecting to the relay with a device code, reconnecting to rotate the key, and disconnecting.</summary>
[Trait("Category", "Unit")]
public class RelayConnectTests : IAsyncLifetime
{
    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    public async Task AConnectSendsTheNewPublicKeyTheOriginsAndNoInstanceId()
    {
        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);

        var request = _rig.Relay.Requests.Single(r => r.Path == RelayProtocol.DeviceAuthorizationPath);
        var body = JsonNode.Parse(request.Body)!.AsObject();
        body["origins"]!.AsArray().Select(o => o!.GetValue<string>())
            .Should().Equal("https://night.example", "https://*.night.example");
        body["display_name"]!.GetValue<string>().Should().Be("night.example");
        body.ContainsKey("instance_id").Should().BeFalse();
        body["software_version"]!.GetValue<string>().Should().NotBeEmpty();

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.Pending);
        status.Pending!.UserCode.Should().Be("WDJB-MJHT");
        status.Pending.VerificationUriComplete.Should().Contain("user_code=WDJB-MJHT");
        status.Pending.Reconnect.Should().BeFalse();
        status.Pending.ExpiresAt.Should().Be(RelayRig.Start.AddSeconds(900));
    }

    [Fact]
    public async Task UntilTheCodeIsApprovedThePollWaitsTheIntervalAndSlowsDownWhenAsked()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        var pending = _rig.Store.Current.Pending!;
        pending.NextPollAt.Should().Be(RelayRig.Start.AddSeconds(5));

        await _rig.Connector.PollAsync(pending, CancellationToken.None);
        _rig.Store.Current.Pending!.NextPollAt.Should().Be(RelayRig.Start.AddSeconds(5));

        _rig.Relay.TokenAnswers.Enqueue(RelayProtocol.Errors.SlowDown);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);
        _rig.Store.Current.Pending!.IntervalSeconds.Should().Be(10, "RFC 8628 adds 5 seconds for every slow_down");
        _rig.Store.Current.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task AnApprovedCodeConnectsWithThePendingKeyAndStoresTheEntitlement()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        var pendingKey = _rig.Store.Current.Pending!.Key;
        _rig.Relay.TokenAnswers.Enqueue(FakeRelay.Approve);

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var registration = _rig.Store.Current;
        registration.IsConnected.Should().BeTrue();
        registration.Pending.Should().BeNull();
        registration.Key!.Thumbprint.Should().Be(pendingKey.Thumbprint);
        _rig.Relay.Instances[registration.InstanceId!].Should().Be(pendingKey.Thumbprint);

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.Connected);
        status.Entitlement!.Standing.Should().Be(RelayEntitlementStanding.Current);
        status.Entitlement.State.Should().Be(RelayEntitlementState.Active);
        status.Entitlement.RelayDelivers.Should().BeTrue();
    }

    [Theory]
    [InlineData(RelayProtocol.Errors.AccessDenied, RelayProblem.AccessDenied)]
    [InlineData(RelayProtocol.Errors.ExpiredToken, RelayProblem.ExpiredToken)]
    public async Task ARefusedOrExpiredCodeEndsTheConnectAndSaysWhy(string error, RelayProblem problem)
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Relay.TokenAnswers.Enqueue(error);

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.NotConnected);
        status.Problem.Should().Be(problem);
    }

    [Fact]
    public async Task ACodeNobodyApprovedInTimeEndsWithoutAskingTheRelayAgain()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Time.Advance(TimeSpan.FromSeconds(900));
        var polls = _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.TokenPath);

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Store.Current.Problem.Should().Be(RelayProblem.ExpiredToken);
        _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.TokenPath).Should().Be(polls);
    }

    [Fact]
    public async Task AnApprovalWithATokenThisInstanceDoesNotAcceptConnectsNothing()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Relay.TokenAnswers.Enqueue(FakeRelay.Approve);
        _rig.Relay.DefaultPlan = new FakeRelay.TokenShape(RelayEntitlementState.Active);
        var options = _rig.Options.Value;
        options.Issuer = "https://someone-else.test";

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Store.Current.IsConnected.Should().BeFalse();
        _rig.Store.Current.Problem.Should().Be(RelayProblem.InvalidResponse);
    }

    [Fact]
    public async Task AReconnectNamesTheRegistrationAndKeepsTheOldKeyUntilApproval()
    {
        var instance = await _rig.ConnectAsync();
        var oldKey = _rig.Store.Current.Key!;

        await _rig.Connector.StartAsync(CancellationToken.None);

        var body = JsonNode.Parse(_rig.Relay.Requests.Last(r => r.Path == RelayProtocol.DeviceAuthorizationPath).Body)!;
        body["instance_id"]!.GetValue<string>().Should().Be(instance);
        _rig.Store.Current.Key!.Thumbprint.Should().Be(oldKey.Thumbprint, "the key in use stays until the new one is approved");
        (await _rig.Status.GetAsync(CancellationToken.None)).Pending!.Reconnect.Should().BeTrue();

        _rig.Relay.TokenAnswers.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Store.Current.InstanceId.Should().Be(instance);
        _rig.Store.Current.Key!.Thumbprint.Should().NotBe(oldKey.Thumbprint);
        _rig.Relay.Instances[instance].Should().Be(_rig.Store.Current.Key.Thumbprint);
    }

    [Fact]
    public async Task ACancelledReconnectKeepsTheKeyInUse()
    {
        await _rig.ConnectAsync();
        var key = _rig.Store.Current.Key!;
        await _rig.Connector.StartAsync(CancellationToken.None);

        await _rig.Connector.CancelAsync(CancellationToken.None);

        _rig.Store.Current.Pending.Should().BeNull();
        _rig.Store.Current.Key.Should().Be(key);
        (await _rig.Status.GetAsync(CancellationToken.None)).Phase.Should().Be(RelayConnectionPhase.Connected);
    }

    [Fact]
    public async Task ARegistrationWhoseKeyTheRelayRefusedConnectsAsNew()
    {
        await _rig.ConnectAsync();
        await _rig.Store.MarkKeyRefusedAsync(_rig.Store.Current.Key!.Thumbprint, CancellationToken.None);
        (await _rig.Status.GetAsync(CancellationToken.None)).Phase.Should().Be(RelayConnectionPhase.KeyRefused);

        await _rig.Connector.StartAsync(CancellationToken.None);

        JsonNode.Parse(_rig.Relay.Requests.Last(r => r.Path == RelayProtocol.DeviceAuthorizationPath).Body)!
            .AsObject().ContainsKey("instance_id").Should().BeFalse("the relay removed that registration");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, RelayStartRefusal.RateLimited)]
    [InlineData(HttpStatusCode.BadRequest, RelayStartRefusal.Refused)]
    public async Task AConnectTheRelayRefusesStoresNothing(HttpStatusCode status, RelayStartRefusal refusal)
    {
        _rig.Relay.Refusals.Enqueue((status, "nope", TimeSpan.FromSeconds(30)));

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(refusal);

        _rig.Store.Current.Should().Be(RelayRegistration.None);
    }

    [Fact]
    public async Task AConnectWithTheRelayUnreachableSaysSo()
    {
        _rig.Relay.Unreachable = true;

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.Unreachable);
    }

    [Fact]
    public async Task ADisconnectTellsTheRelayWithTheTokenAndForgetsTheKey()
    {
        var instance = await _rig.ConnectAsync();

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);

        var request = _rig.Relay.Requests.Single(r => r.Method == "DELETE");
        request.Headers["Authorization"].Should().StartWith("DPoP ");
        _rig.Relay.Instances.Should().NotContainKey(instance);
        _rig.Store.Current.Should().Be(RelayRegistration.None);
    }

    [Fact]
    public async Task ADisconnectWithAnExpiredTokenFetchesAFreshOneFirst()
    {
        await _rig.ConnectAsync();
        _rig.Time.Advance(TimeSpan.FromHours(7));

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);

        _rig.Relay.Requests.Select(r => r.Path).Should().ContainInOrder(RelayProtocol.EntitlementPath, RelayProtocol.InstancePath);
    }

    [Fact]
    public async Task ADisconnectRefusedForItsTokenRetriesOnceWithAFreshOne()
    {
        await _rig.ConnectAsync();
        _rig.Time.Advance(TimeSpan.FromSeconds(1));
        _rig.Relay.Refusals.Enqueue((HttpStatusCode.Unauthorized, RelayProtocol.Errors.InvalidToken, null));

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);

        _rig.Relay.Requests.Count(r => r.Method == "DELETE").Should().Be(2);
    }

    [Fact]
    public async Task ADisconnectTheRelayDoesNotConfirmStillForgetsTheKey()
    {
        await _rig.ConnectAsync();
        _rig.Relay.Unreachable = true;

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.NotConfirmed);

        _rig.Store.Current.Should().Be(RelayRegistration.None);
    }

    [Fact]
    public async Task DisconnectingDuringAFirstConnectDropsTheCode()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);

        await _rig.Connector.DisconnectAsync(CancellationToken.None);

        _rig.Store.Current.Should().Be(RelayRegistration.None);
        _rig.Relay.Requests.Should().NotContain(r => r.Method == "DELETE");
    }
}
