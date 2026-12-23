using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// Pins the breaker that guards a tenant's legacy Nightscout instance during a live
/// cutover. Too lax and write-back floods an instance that is already failing; too
/// strict and the tenant's old instance silently stops receiving data mid-migration.
/// Thresholds and the recovery window are asserted as literals so that changing the
/// constants fails here rather than silently changing production behaviour.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutCircuitBreakerTests
{
    private const int FailureThreshold = 5;
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private NightscoutCircuitBreaker CreateBreaker() => new(_time);

    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();
    private const NightscoutBreakerTraffic WriteBack = NightscoutBreakerTraffic.WriteBack;
    private const NightscoutBreakerTraffic Proxy = NightscoutBreakerTraffic.CompatibilityProxy;

    private static void Fail(
        NightscoutCircuitBreaker breaker, int times, Guid? tenant = null, NightscoutBreakerTraffic traffic = WriteBack)
    {
        for (var i = 0; i < times; i++)
            breaker.RecordFailure(tenant ?? Tenant, traffic);
    }

    [Theory]
    [InlineData(NightscoutBreakerTraffic.CompatibilityProxy, false)]
    [InlineData(NightscoutBreakerTraffic.WriteBack, true)]
    public void IsWriteBackOpen_FollowsOnlyTheWriteBackTraffic(NightscoutBreakerTraffic opened, bool expected)
    {
        var breaker = CreateBreaker();
        Fail(breaker, FailureThreshold, traffic: opened);

        breaker.IsWriteBackOpen(Tenant).Should().Be(expected);
        breaker.IsWriteBackOpen(OtherTenant).Should().BeFalse();
    }

    [Fact]
    public void IsOpen_IsFalse_WhenNothingHasFailed()
    {
        CreateBreaker().IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void IsOpen_IsFalse_OneFailureBelowThreshold()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold - 1);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void IsOpen_IsTrue_AtExactlyThreshold()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold);

        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void IsOpen_IsTrue_OneTickBeforeRecoveryTimeoutElapses()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);

        _time.Advance(RecoveryTimeout - TimeSpan.FromTicks(1));

        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void IsOpen_IsFalse_AtExactlyRecoveryTimeout()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);

        _time.Advance(RecoveryTimeout);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void IsOpen_IsFalse_AfterRecoveryTimeoutElapses()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);

        _time.Advance(RecoveryTimeout + TimeSpan.FromSeconds(1));

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void RecordSuccess_ClosesTheBreakerImmediately()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);

        sut.RecordSuccess(Tenant, WriteBack);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void RecordSuccess_ResetsTheConsecutiveFailureCount()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);
        sut.RecordSuccess(Tenant, WriteBack);

        // If the count had merely been masked by the time window, one more failure
        // would re-open the breaker. The full threshold must be reached again.
        Fail(sut, FailureThreshold - 1);
        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();

        sut.RecordFailure(Tenant, WriteBack);
        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void HalfOpenProbeFailure_ReopensForAnotherFullRecoveryWindow()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);
        _time.Advance(RecoveryTimeout);
        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();

        // The failure count is never decayed, so a single failed probe re-opens.
        sut.RecordFailure(Tenant, WriteBack);
        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();

        _time.Advance(RecoveryTimeout - TimeSpan.FromTicks(1));
        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();

        _time.Advance(TimeSpan.FromTicks(1));
        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void RecordFailure_WhileOpen_ExtendsTheOpenWindowFromTheLatestFailure()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);

        _time.Advance(TimeSpan.FromSeconds(59));
        sut.RecordFailure(Tenant, WriteBack);

        // 60.5s after the breaker first opened, but only 1.5s after the newest failure.
        _time.Advance(TimeSpan.FromSeconds(1.5));

        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void HalfOpen_DoesNotRationProbes_EveryCallerIsLetThrough()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold);
        _time.Advance(RecoveryTimeout);

        for (var i = 0; i < 50; i++)
            sut.IsOpen(Tenant, WriteBack).Should().BeFalse(
                "this pins CURRENT behaviour, not desired behaviour: IsOpen is a pure "
                + "read, so nothing rations the half-open state to a single probe and "
                + "every concurrent write-back is released at once when the window "
                + "expires. Invert this if probe admission is ever added");
    }

    [Fact]
    public void DefaultConstructor_UsesTheSystemClock_AndStaysClosedUntilThreshold()
    {
        var sut = new NightscoutCircuitBreaker(TimeProvider.System);

        Fail(sut, FailureThreshold - 1);
        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();

        sut.RecordFailure(Tenant, WriteBack);
        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void OneTenantsFailures_LeaveAnotherTenantsBreakerClosed()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold, Tenant);

        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
        sut.IsOpen(OtherTenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void FailuresOfTwoTenants_AreNotAddedTogether()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold - 1, Tenant);
        Fail(sut, FailureThreshold - 1, OtherTenant);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
        sut.IsOpen(OtherTenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void ProxyFailures_LeaveTheSameTenantsWriteBackClosed()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold, Tenant, Proxy);

        sut.IsOpen(Tenant, Proxy).Should().BeTrue();
        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void WriteBackFailures_LeaveTheSameTenantsProxyClosed()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold, Tenant, WriteBack);

        sut.IsOpen(Tenant, WriteBack).Should().BeTrue();
        sut.IsOpen(Tenant, Proxy).Should().BeFalse();
    }

    [Fact]
    public void ASuccess_OnlyClearsItsOwnTenantAndTraffic()
    {
        var sut = CreateBreaker();
        Fail(sut, FailureThreshold, Tenant, WriteBack);
        Fail(sut, FailureThreshold, Tenant, Proxy);
        Fail(sut, FailureThreshold, OtherTenant, WriteBack);

        sut.RecordSuccess(Tenant, WriteBack);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
        sut.IsOpen(Tenant, Proxy).Should().BeTrue();
        sut.IsOpen(OtherTenant, WriteBack).Should().BeTrue();
    }

    [Fact]
    public void ASuccess_DropsTheFailureCountSoNoSmallerRunOpensTheBreaker()
    {
        var sut = CreateBreaker();

        Fail(sut, FailureThreshold - 1);
        sut.RecordSuccess(Tenant, WriteBack);
        Fail(sut, FailureThreshold - 1);

        sut.IsOpen(Tenant, WriteBack).Should().BeFalse();
    }

    [Fact]
    public void HasWrittenLately_HoldsForFiveMinutesAfterAnAnsweredWriteBackWrite_OfThatTenantOnly()
    {
        var sut = CreateBreaker();
        sut.HasWrittenLately(Tenant).Should().BeFalse();

        sut.RecordSuccess(Tenant, Proxy);
        sut.HasWrittenLately(Tenant).Should().BeFalse("the proxy's traffic is not write-back");

        sut.RecordSuccess(Tenant, WriteBack);
        sut.HasWrittenLately(Tenant).Should().BeTrue();
        sut.HasWrittenLately(OtherTenant).Should().BeFalse();

        _time.Advance(TimeSpan.FromMinutes(5));
        sut.HasWrittenLately(Tenant).Should().BeFalse();
    }
}
