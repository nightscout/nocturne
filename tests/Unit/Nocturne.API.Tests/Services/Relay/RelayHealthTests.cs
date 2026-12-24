using FluentAssertions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// When channels on Nocturne Relay stop counting as delivering: every lapse of the plan or the key,
/// no socket for <see cref="RelayHealth.DownAfter"/>, and <see cref="RelayHealth.FailedSendsDown"/>
/// failed sends in a row. A reconnect, a late heartbeat and a transport's error only degrade it.
/// </summary>
[Trait("Category", "Unit")]
public class RelayHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ConnectedAt = Now.AddDays(-3);

    private static RelayRegistrationSummary Registration(
        RelaySocketRecord? socket = null, RelayProblem? problem = null, DateTimeOffset? connectedAt = null) =>
        new("inst-1", "thumb", "token", Now.AddHours(-1), problem, connectedAt ?? ConnectedAt, socket);

    private static RelayEntitlement Entitlement(
        RelayEntitlementState state = RelayEntitlementState.Active,
        DateTimeOffset? graceUntil = null,
        DateTimeOffset? expiresAt = null) =>
        new("token", "inst-1", "thumb", state, Now.AddDays(10), graceUntil, [], Now.AddHours(-1), expiresAt ?? Now.AddHours(5));

    /// <summary>A holder that renewed its lease <paramref name="renewedAgo"/> ago and reported the socket.</summary>
    private static RelaySocketRecord Socket(
        bool open = true,
        TimeSpan? renewedAgo = null,
        TimeSpan? changedAgo = null,
        TimeSpan? heartbeatAgo = null,
        int sendFailures = 0,
        TimeSpan? failedAgo = null,
        params RelayTransportStatus[] transports)
    {
        var renewed = Now - (renewedAgo ?? TimeSpan.FromSeconds(2));
        return new RelaySocketRecord(
            new RelaySocketReport(
                open,
                Now - (changedAgo ?? TimeSpan.FromHours(1)),
                Now - (heartbeatAgo ?? TimeSpan.FromSeconds(10)),
                transports),
            renewed + RelayWorker.LeaseDuration,
            sendFailures,
            sendFailures > 0 ? Now - (failedAgo ?? TimeSpan.FromSeconds(5)) : null);
    }

    private static RelayHealth Judge(RelaySocketRecord? socket = null, RelayEntitlement? entitlement = null, RelayProblem? problem = null) =>
        RelayHealth.Judge(Registration(socket ?? Socket(), problem), entitlement ?? Entitlement(), Now);

    [Fact]
    public void An_open_socket_with_a_recent_heartbeat_is_up_and_delivers()
    {
        var health = Judge();

        health.State.Should().Be(RelayHealthState.Up);
        health.Delivers.Should().BeTrue();
        health.Reason.Should().BeNull();
    }

    [Fact]
    public void A_server_that_is_not_connected_does_not_deliver()
    {
        var health = RelayHealth.Judge(RelayRegistrationSummary.None, null, Now);

        health.State.Should().Be(RelayHealthState.NotConnected);
        health.Delivers.Should().BeFalse();
    }

    [Theory]
    [InlineData(RelayProblem.KeyRefused)]
    [InlineData(RelayProblem.KeyUnreadable)]
    public void A_key_the_relay_refuses_or_this_server_cannot_read_does_not_deliver(RelayProblem problem)
    {
        var health = Judge(problem: problem);

        health.Hold.Should().Be(RelayHold.KeyRefused);
        health.Delivers.Should().BeFalse();
    }

    [Fact]
    public void An_expired_plan_token_does_not_deliver()
    {
        var health = Judge(entitlement: Entitlement(expiresAt: Now.AddSeconds(-1)));

        health.Hold.Should().Be(RelayHold.NoPlanToken);
        health.Reason.Should().Be("This server has no current Nocturne Relay plan token");
    }

    [Fact]
    public void No_plan_token_does_not_deliver()
    {
        RelayHealth.Judge(Registration(Socket()), null, Now).Hold.Should().Be(RelayHold.NoPlanToken);
    }

    [Theory]
    [InlineData(RelayEntitlementState.Active)]
    [InlineData(RelayEntitlementState.PastDue)]
    [InlineData(RelayEntitlementState.Grace)]
    public void A_plan_that_has_not_ended_delivers(RelayEntitlementState state)
    {
        var health = Judge(entitlement: Entitlement(state, graceUntil: Now.AddDays(2)));

        health.Delivers.Should().BeTrue();
    }

    [Fact]
    public void An_ended_plan_does_not_deliver()
    {
        Judge(entitlement: Entitlement(RelayEntitlementState.Ended)).Hold.Should().Be(RelayHold.PlanEnded);
    }

    [Fact]
    public void A_plan_in_grace_stops_delivering_once_the_grace_ends_with_no_alerts_only_state()
    {
        var health = Judge(entitlement: Entitlement(RelayEntitlementState.Grace, graceUntil: Now.AddSeconds(-1)));

        health.Hold.Should().Be(RelayHold.PlanEnded);
        health.Delivers.Should().BeFalse();
    }

    [Fact]
    public void A_socket_closed_for_less_than_the_bound_is_a_reconnect_and_still_delivers()
    {
        var health = Judge(Socket(open: false, changedAgo: RelayHealth.DownAfter - TimeSpan.FromSeconds(1)));

        health.State.Should().Be(RelayHealthState.Degraded);
        health.Delivers.Should().BeTrue();
    }

    [Fact]
    public void A_socket_closed_for_the_bound_stops_delivering_from_when_it_closed()
    {
        var health = Judge(Socket(open: false, changedAgo: RelayHealth.DownAfter));

        health.Hold.Should().Be(RelayHold.NotReachable);
        health.DownSince.Should().Be(Now - RelayHealth.DownAfter);
        health.Reason.Should().Be("Nocturne Relay stopped at 2026-12-14 08:59 UTC");
    }

    [Fact]
    public void A_holder_that_stopped_renewing_its_lease_counts_from_its_last_renewal()
    {
        Judge(Socket(renewedAgo: RelayHealth.StaleReport + TimeSpan.FromSeconds(1)))
            .State.Should().Be(RelayHealthState.Degraded, "the last word was an open socket, a little while ago");

        var health = Judge(Socket(renewedAgo: RelayHealth.DownAfter));

        health.Hold.Should().Be(RelayHold.NotReachable);
        health.DownSince.Should().Be(Now - RelayHealth.DownAfter);
    }

    [Fact]
    public void A_socket_never_reported_counts_from_the_connect()
    {
        RelayHealth.Judge(Registration(socket: null, connectedAt: Now.AddSeconds(-10)), Entitlement(), Now)
            .Should().Match<RelayHealth>(h => h.State == RelayHealthState.Degraded && h.Delivers);

        RelayHealth.Judge(Registration(socket: null, connectedAt: Now - RelayHealth.DownAfter), Entitlement(), Now)
            .Hold.Should().Be(RelayHold.NotReachable);
    }

    [Fact]
    public void A_socket_closed_before_a_new_connect_counts_from_the_connect()
    {
        var health = RelayHealth.Judge(
            Registration(Socket(open: false, changedAgo: TimeSpan.FromHours(2)), connectedAt: Now.AddSeconds(-5)),
            Entitlement(),
            Now);

        health.Delivers.Should().BeTrue();
    }

    [Fact]
    public void A_late_heartbeat_degrades_but_delivers()
    {
        var health = Judge(Socket(heartbeatAgo: RelayHealth.LateHeartbeat + TimeSpan.FromSeconds(1)));

        health.State.Should().Be(RelayHealthState.Degraded);
        health.Delivers.Should().BeTrue();
    }

    [Fact]
    public void A_transport_the_relay_reports_failing_degrades_but_delivers()
    {
        var health = Judge(Socket(transports: [new RelayTransportStatus { Name = "discord", Ok = false, Reason = "rate_limited" }]));

        health.State.Should().Be(RelayHealthState.Degraded);
        health.Transports["discord"].Reason.Should().Be("rate_limited");
    }

    [Fact]
    public void Three_failed_sends_in_a_row_stop_delivering_even_with_the_socket_open()
    {
        Judge(Socket(sendFailures: RelayHealth.FailedSendsDown - 1)).Delivers.Should().BeTrue();

        var health = Judge(Socket(sendFailures: RelayHealth.FailedSendsDown));

        health.Hold.Should().Be(RelayHold.SendsFailing);
        health.Reason.Should().Be("The last 3 sends through Nocturne Relay failed");
    }

    [Fact]
    public void Failed_sends_stop_delivering_only_for_the_hold_so_the_next_send_tries_the_relay_again()
    {
        Judge(Socket(sendFailures: 5, failedAgo: RelayHealth.SendsFailingHold - TimeSpan.FromSeconds(1)))
            .Hold.Should().Be(RelayHold.SendsFailing);

        var retrying = Judge(Socket(sendFailures: 5, failedAgo: RelayHealth.SendsFailingHold));
        retrying.Delivers.Should().BeTrue();
        retrying.RetryingAfterFailedSends.Should().BeTrue("nothing has arrived yet, so nobody is told that the relay is back");
        Judge(Socket()).RetryingAfterFailedSends.Should().BeFalse();
    }

    [Fact]
    public void An_open_socket_the_relay_has_not_answered_on_is_down_from_when_it_was_last_heard()
    {
        Judge(Socket(heartbeatAgo: RelayHealth.SilentDown)).Delivers.Should().BeTrue();

        var health = Judge(Socket(heartbeatAgo: RelayHealth.SilentDown + TimeSpan.FromSeconds(1)));

        health.Hold.Should().Be(RelayHold.NotReachable);
        health.DownSince.Should().Be(Now - RelayHealth.SilentDown - TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_platform_the_relay_reports_failing_holds_only_its_own_channels()
    {
        var health = Judge(Socket(transports: [new RelayTransportStatus { Name = "discord", Ok = false, Reason = "rate_limited" }]))
            with { RelayPlatforms = new HashSet<string> { "discord", "telegram" } };

        health.HoldOn(Nocturne.Core.Models.Alerts.ChannelType.DiscordDm).Should().Be(RelayHold.TransportFailing);
        health.HoldOn(Nocturne.Core.Models.Alerts.ChannelType.TelegramDm).Should().Be(RelayHold.None);
    }

    [Fact]
    public void Discord_the_relay_withdrew_holds_its_channels_while_the_bot_still_sends_through_the_relay()
    {
        var health = RelayHealth.Judge(Registration(Socket()) with { DiscordWithdrawn = true }, Entitlement(), Now)
            with { RelayPlatforms = new HashSet<string> { "discord", "telegram" } };

        health.HoldOn(Nocturne.Core.Models.Alerts.ChannelType.DiscordDm).Should().Be(RelayHold.TransportFailing);
        health.HoldOn(Nocturne.Core.Models.Alerts.ChannelType.DiscordChannel).Should().Be(RelayHold.TransportFailing);
        health.HoldOn(Nocturne.Core.Models.Alerts.ChannelType.TelegramDm).Should().Be(RelayHold.None);
        health.Transports["discord"].Reason.Should().Be(RelayRegistrationSummary.DiscordWithdrawnReason);
    }

    /// <summary>A delivery's fallback reason tells the owner what to repair.</summary>
    [Theory]
    [InlineData(RelayHold.NotConnected, RelayFallbackReason.NotConnected)]
    [InlineData(RelayHold.KeyRefused, RelayFallbackReason.KeyRefused)]
    [InlineData(RelayHold.NoPlanToken, RelayFallbackReason.NoPlanToken)]
    [InlineData(RelayHold.PlanEnded, RelayFallbackReason.PlanEnded)]
    [InlineData(RelayHold.SendsFailing, RelayFallbackReason.SendsFailing)]
    [InlineData(RelayHold.TransportFailing, RelayFallbackReason.TransportFailing)]
    [InlineData(RelayHold.NotReachable, RelayFallbackReason.NotReachable)]
    public void An_alert_falls_back_for_the_reason_the_relay_is_held(RelayHold hold, RelayFallbackReason reason)
    {
        RelayFallbackReasons.Of(hold).Should().Be(reason);
    }

    [Fact]
    public void A_registration_that_cannot_be_read_holds_every_channel_that_may_use_the_relay()
    {
        var health = RelayHealth.Unreadable(null);

        health.Delivers.Should().BeFalse();
        health.IsRelayed(Nocturne.Core.Models.Alerts.ChannelType.SlackChannel).Should().BeTrue();
        health.IsRelayed(Nocturne.Core.Models.Alerts.ChannelType.Webhook).Should().BeFalse();
    }
}
