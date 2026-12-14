using System.Net;
using System.Text.Json.Nodes;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Connecting to the relay with a device code, reconnecting to rotate the key, disconnecting, and
/// the way out when the key ring can no longer read the key.
/// </summary>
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
        status.HasPublicOrigin.Should().BeTrue();
        status.Pending!.UserCode.Should().Be(FakeRelay.UserCode);
        status.Pending.VerificationUriComplete.Should().Be($"{FakeRelay.VerificationUri}?code={FakeRelay.UserCode}");
        status.Pending.Reconnect.Should().BeFalse();
        status.Pending.ExpiresAt.Should().Be(RelayRig.Start + FakeRelay.CodeLifetime);
    }

    [Fact]
    public async Task WithoutABaseDomainNothingIsSentAndTheStatusSaysWhy()
    {
        _rig.BaseDomain.BaseDomain = "";

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.NoPublicOrigin);

        _rig.Relay.Requests.Should().BeEmpty();
        (await _rig.Status.GetAsync(CancellationToken.None)).HasPublicOrigin.Should().BeFalse();
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("[fd00::5]:8443")]
    public async Task AnAddressBaseDomainRegistersTheApexAloneAndTheRelayTakesIt(string baseDomain)
    {
        _rig.BaseDomain.BaseDomain = baseDomain;

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);

        var body = JsonNode.Parse(_rig.Relay.Requests.Single().Body)!.AsObject();
        body["origins"]!.AsArray().Select(o => o!.GetValue<string>()).Should().Equal($"https://{baseDomain}");
    }

    [Fact]
    public async Task APollSentBeforeTheIntervalIsToldToSlowDownAndWaitsFiveSecondsLonger()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        var pending = _rig.Store.Current.Pending!;
        pending.NextPollAt.Should().Be(RelayRig.Start + TimeSpan.FromSeconds(FakeRelay.IntervalSeconds) + RelayConnector.PollMargin);

        await _rig.Connector.PollAsync(pending, CancellationToken.None);
        _rig.Store.Current.Pending!.IntervalSeconds.Should().Be(FakeRelay.IntervalSeconds, "the first poll comes after no other");

        _rig.Time.Advance(TimeSpan.FromSeconds(2));
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var slowed = _rig.Store.Current.Pending!;
        slowed.IntervalSeconds.Should().Be(FakeRelay.IntervalSeconds + FakeRelay.SlowDownStepSeconds);
        slowed.NextPollAt.Should().Be(_rig.Time.GetUtcNow() + TimeSpan.FromSeconds(slowed.IntervalSeconds) + RelayConnector.PollMargin);
        _rig.Store.Current.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task PollsAtTheScheduledTimesAreNeverToldToSlowDown()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            _rig.Time.SetUtcNow(_rig.Store.Current.Pending!.NextPollAt);
            await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);
        }

        _rig.Store.Current.Pending!.IntervalSeconds.Should().Be(FakeRelay.IntervalSeconds);
    }

    [Fact]
    public async Task AnApprovedCodeConnectsWithThePendingKeyAndStoresTheEntitlement()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        var pendingKey = _rig.Store.Current.Pending!.Key;
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);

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
    [InlineData(FakeRelay.Expire, RelayProblem.ExpiredToken)]
    public async Task ARefusedOrExpiredCodeEndsTheConnectAndSaysWhy(string decision, RelayProblem problem)
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Relay.Decisions.Enqueue(decision);

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.NotConnected);
        status.Problem.Should().Be(problem);
    }

    [Fact]
    public async Task ACodeNobodyApprovedInTimeEndsWithoutAskingTheRelayAgain()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Time.Advance(FakeRelay.CodeLifetime);
        var polls = _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.TokenPath);

        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Store.Current.Problem.Should().Be(RelayProblem.ExpiredToken);
        _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.TokenPath).Should().Be(polls);
    }

    [Fact]
    public async Task AnApprovalWhoseTokenCannotBeCheckedYetKeepsTheKeyTheRelaySwitchedTo()
    {
        var instance = await _rig.ConnectAsync();
        _rig.Relay.KeySetUnavailable = true;
        _rig.Relay.RotateSigningKey();

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        var newKey = _rig.Store.Current.Pending!.Key;
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var registration = _rig.Store.Current;
        registration.InstanceId.Should().Be(instance);
        registration.Key!.Thumbprint.Should().Be(newKey.Thumbprint, "the relay already denied the old key");
        registration.EntitlementToken.Should().BeNull("the token is fetched again once the relay's keys can be read");
        (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!.Standing.Should().Be(RelayEntitlementStanding.None);

        _rig.Relay.KeySetUnavailable = false;
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        (await _rig.Entitlements.RefreshAsync(_rig.Store.Current, CancellationToken.None)).Outcome
            .Should().Be(RelayRefreshOutcome.Refreshed);
        (await _rig.Status.GetAsync(CancellationToken.None)).Entitlement!.Standing.Should().Be(RelayEntitlementStanding.Current);
    }

    [Fact]
    public async Task AFirstConnectWhoseTokenCannotBeCheckedYetIsStillConnected()
    {
        _rig.Relay.KeySetUnavailable = true;

        await _rig.ConnectAsync();

        _rig.Store.Current.EntitlementToken.Should().BeNull();
        _rig.Store.Current.EntitlementFetchedAt.Should().BeNull();
        _rig.Store.Current.Problem.Should().BeNull();
    }

    [Fact]
    public async Task AnApprovalWithoutAnInstanceIdConnectsNothing()
    {
        await _rig.Connector.StartAsync(CancellationToken.None);
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        _rig.Relay.MalformedApproval = true;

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

        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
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
        (await _rig.Status.GetAsync(CancellationToken.None)).Pending!.Reconnect.Should().BeFalse(
            "a new registration does not keep the refused key until approval");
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
    public async Task AVerificationLinkThatIsNotAWebAddressIsNotShown()
    {
        await _rig.Store.BeginConnectAsync(new RelayPendingConnectState(
            RelayKey.Generate(), "device-1", FakeRelay.UserCode, "javascript:alert(1)", "data:text/html,hi",
            RelayRig.Start.AddMinutes(15), 5, RelayRig.Start, null), CancellationToken.None);

        var pending = (await _rig.Status.GetAsync(CancellationToken.None)).Pending!;

        pending.VerificationUri.Should().BeEmpty();
        pending.VerificationUriComplete.Should().BeNull();
        pending.UserCode.Should().Be(FakeRelay.UserCode);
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
    public async Task ADisconnectWithAnExpiredTokenSendsTheProofAloneAndIsConfirmed()
    {
        await _rig.ConnectAsync();
        _rig.Time.Advance(TimeSpan.FromHours(7));

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);

        _rig.Relay.Requests.Should().NotContain(r => r.Path == RelayProtocol.EntitlementPath);
        _rig.Relay.Requests.Single(r => r.Method == "DELETE").Headers.Should().NotContainKey("Authorization");
    }

    [Fact]
    public async Task ADisconnectWithNoTokenStoredIsConfirmed()
    {
        _rig.Relay.KeySetUnavailable = true;
        var instance = await _rig.ConnectAsync();

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.Confirmed);

        _rig.Relay.Instances.Should().NotContainKey(instance);
    }

    [Fact]
    public async Task ADisconnectTheRelayAnswersWithUnknownKeyIsNotConfirmed()
    {
        var instance = await _rig.ConnectAsync();
        await _rig.Relay.RemoveInstanceAsync(instance);

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.NotConfirmed);

        _rig.Store.Current.Should().Be(RelayRegistration.None);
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

    [Fact]
    public async Task AKeyTheKeyRingCannotReadIsShownAndDisconnectStillForgetsIt()
    {
        var instance = await _rig.ConnectAsync();
        _rig.Store.LoseKeyRing();

        var status = await _rig.Status.GetAsync(CancellationToken.None);
        status.Phase.Should().Be(RelayConnectionPhase.NotConnected);
        status.Problem.Should().Be(RelayProblem.KeyUnreadable);
        status.InstanceId.Should().Be(instance);

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(
            RelayDisconnectOutcome.NotConfirmed, "a key that cannot be read cannot sign the request");

        _rig.Relay.Requests.Should().NotContain(r => r.Method == "DELETE");
        _rig.Store.Current.Should().Be(RelayRegistration.None);
    }

    [Fact]
    public async Task ConnectingAgainAfterTheKeyRingLostTheKeySwapsANewKeyIntoTheSameRegistration()
    {
        var instance = await _rig.ConnectAsync();
        _rig.Store.LoseKeyRing();

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        JsonNode.Parse(_rig.Relay.Requests.Last(r => r.Path == RelayProtocol.DeviceAuthorizationPath).Body)!
            ["instance_id"]!.GetValue<string>().Should().Be(instance, "the account approves the swap; the lost key is not needed");
        (await _rig.Status.GetAsync(CancellationToken.None)).Pending!.Reconnect.Should().BeTrue();

        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        var registration = _rig.Store.Current;
        registration.InstanceId.Should().Be(instance);
        registration.Problem.Should().BeNull();
        _rig.Relay.Instances[instance].Should().Be(registration.Key!.Thumbprint);
        (await _rig.Status.GetAsync(CancellationToken.None)).Phase.Should().Be(RelayConnectionPhase.Connected);
        _rig.Relay.Instances.Should().ContainSingle("a reconnect needs no room under the account's limit of one");
        _rig.Relay.RefusedForInstanceLimit.Should().Be(0);
    }

    [Fact]
    public async Task DisconnectingAfterTheKeyRingLostTheKeyLeavesTheInstanceOnTheRelaySoANewConnectWaitsForRoom()
    {
        var instance = await _rig.ConnectAsync();
        var lostKey = _rig.Relay.Instances[instance];
        _rig.Store.LoseKeyRing();

        (await _rig.Connector.DisconnectAsync(CancellationToken.None)).Should().Be(RelayDisconnectOutcome.NotConfirmed);
        _rig.Relay.Instances.Should().ContainKey(instance).WhoseValue.Should().Be(lostKey,
            "the lost key cannot sign the delete, so the relay still accepts it");

        (await _rig.Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        JsonNode.Parse(_rig.Relay.Requests.Last(r => r.Path == RelayProtocol.DeviceAuthorizationPath).Body)!
            ["instance_id"].Should().BeNull("the disconnect deleted the instance id");
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Relay.RefusedForInstanceLimit.Should().Be(1);
        _rig.Store.Current.InstanceId.Should().BeNull();
        _rig.Store.Current.Pending.Should().NotBeNull("the code waits until the account has room");

        await _rig.Relay.RemoveInstanceAsync(instance);
        _rig.Relay.Decisions.Enqueue(FakeRelay.Approve);
        _rig.Time.Advance(TimeSpan.FromSeconds(FakeRelay.IntervalSeconds + 1));
        await _rig.Connector.PollAsync(_rig.Store.Current.Pending!, CancellationToken.None);

        _rig.Store.Current.InstanceId.Should().NotBeNull().And.NotBe(instance);
    }
}
