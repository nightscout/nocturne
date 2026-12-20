using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services.ResponseCapture;

public class ConnectorResponseCaptureStoreTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private const string Connector = "carelink";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
    private readonly ConnectorResponseCaptureStore _store;

    public ConnectorResponseCaptureStoreTests() => _store = new ConnectorResponseCaptureStore(_clock);

    [Fact]
    public void A_body_cut_at_the_limit_never_ends_on_half_a_surrogate_pair()
    {
        var body = new string('a', ConnectorResponseCaptureStore.MaxBodyLength - 1) + "\U0001F600tail";

        var capture = _store.Add(Tenant, Connector, "GET", "https://example.invalid/", 200, "text/plain", body);

        capture.Body.Should().Be(new string('a', ConnectorResponseCaptureStore.MaxBodyLength - 1));
        capture.Truncated.Should().BeTrue();
    }

    [Fact]
    public void Nothing_is_claimed_for_a_connector_that_was_never_armed()
    {
        _store.TryClaim(Tenant, Connector).Should().BeFalse();
        _store.GetArm(Tenant, Connector).Should().BeNull();
    }

    [Fact]
    public void An_arm_disarms_itself_after_its_count_of_responses()
    {
        _store.Arm(Tenant, Connector, 2, _clock.GetUtcNow().AddHours(1));

        _store.TryClaim(Tenant, Connector).Should().BeTrue();
        _store.GetArm(Tenant, Connector)!.RemainingResponses.Should().Be(1);
        _store.TryClaim(Tenant, Connector).Should().BeTrue();

        _store.TryClaim(Tenant, Connector).Should().BeFalse();
        _store.GetArm(Tenant, Connector).Should().BeNull();
    }

    [Fact]
    public void An_arm_disarms_itself_at_its_deadline()
    {
        _store.Arm(Tenant, Connector, 10, _clock.GetUtcNow().AddMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(30));

        _store.TryClaim(Tenant, Connector).Should().BeFalse();
        _store.GetArm(Tenant, Connector).Should().BeNull();
    }

    [Fact]
    public void An_arm_is_for_one_tenant_and_one_connector()
    {
        _store.Arm(Tenant, Connector, 10, _clock.GetUtcNow().AddHours(1));

        _store.TryClaim(Guid.NewGuid(), Connector).Should().BeFalse();
        _store.TryClaim(Tenant, "dexcom").Should().BeFalse();
    }

    [Fact]
    public void Disarming_stops_the_capture()
    {
        _store.Arm(Tenant, Connector, 10, _clock.GetUtcNow().AddHours(1));

        _store.Disarm(Tenant, Connector).Should().BeTrue();

        _store.TryClaim(Tenant, Connector).Should().BeFalse();
        _store.Disarm(Tenant, Connector).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(ConnectorResponseCaptureStore.MaxResponsesPerArm + 1, 1)]
    [InlineData(5, 0)]
    [InlineData(5, 25)]
    public void An_arm_outside_the_limits_is_refused(int maxResponses, int hoursAhead)
    {
        var arm = () => _store.Arm(Tenant, Connector, maxResponses, _clock.GetUtcNow().AddHours(hoursAhead));

        arm.Should().Throw<ArgumentOutOfRangeException>();
        _store.GetArm(Tenant, Connector).Should().BeNull();
    }

    [Fact]
    public void The_size_cap_drops_the_oldest_capture_first()
    {
        var body = new string('x', ConnectorResponseCaptureStore.MaxBodyLength);
        var count = (int)(ConnectorResponseCaptureStore.Capacity / ConnectorResponseCaptureStore.MaxBodyLength);
        var first = Add(body);
        var second = Add(body);
        for (var i = 2; i < count; i++)
            Add(body);

        _store.List(Tenant, Connector).Should().HaveCount(count).And.Contain(c => c.Id == first.Id);

        var overflow = Add(body);

        var held = _store.List(Tenant, Connector);
        held.Should().HaveCount(count);
        held.Should().NotContain(c => c.Id == first.Id);
        held[0].Id.Should().Be(second.Id);
        held[^1].Id.Should().Be(overflow.Id);
    }

    [Fact]
    public void A_body_longer_than_the_cap_is_cut_and_flagged()
    {
        var capture = Add(new string('x', ConnectorResponseCaptureStore.MaxBodyLength + 10));

        capture.Body.Should().HaveLength(ConnectorResponseCaptureStore.MaxBodyLength);
        capture.Truncated.Should().BeTrue();
        Add(new string('x', ConnectorResponseCaptureStore.MaxBodyLength)).Truncated.Should().BeFalse();
    }

    [Fact]
    public void A_capture_a_day_old_cannot_be_downloaded()
    {
        var capture = Add("{}");
        _clock.Advance(ConnectorResponseCaptureStore.Retention);

        _store.Get(Tenant, Connector, capture.Id).Should().BeNull();
    }

    [Fact]
    public void A_capture_is_gone_a_day_after_it_was_taken()
    {
        var capture = Add("{}");
        _clock.Advance(TimeSpan.FromHours(23));
        _store.Get(Tenant, Connector, capture.Id).Should().NotBeNull();

        _clock.Advance(TimeSpan.FromHours(1));

        _store.List(Tenant, Connector).Should().BeEmpty();
        _store.Get(Tenant, Connector, capture.Id).Should().BeNull();
    }

    public static TheoryData<string> Calls => ["arm", "get-arm", "disarm", "claim", "add", "list", "get", "clear"];

    /// <summary>A day-old capture leaves memory at the next call on the store, whatever the call.</summary>
    [Theory]
    [MemberData(nameof(Calls))]
    public void A_capture_a_day_old_leaves_memory_at_the_next_call(string call)
    {
        var other = Guid.NewGuid();
        Add("{\"sg\":120}");
        _store.HeldLength.Should().Be(10);
        _clock.Advance(ConnectorResponseCaptureStore.Retention);

        Action act = call switch
        {
            "arm" => () => _store.Arm(other, Connector, 1, _clock.GetUtcNow().AddHours(1)),
            "get-arm" => () => _store.GetArm(other, Connector),
            "disarm" => () => _store.Disarm(other, Connector),
            "claim" => () => _store.TryClaim(other, Connector),
            "add" => () => _store.Add(other, Connector, "GET", "https://x/", 200, null, string.Empty),
            "list" => () => _store.List(other, Connector),
            "get" => () => _store.Get(other, Connector, Guid.NewGuid()),
            _ => () => _store.Clear(other, Connector),
        };
        act();

        _store.HeldLength.Should().Be(0);
    }

    [Fact]
    public void Clearing_drops_only_that_tenants_connectors_captures()
    {
        Add("{}");
        Add("{}");
        var other = _store.Add(Tenant, "dexcom", "GET", "https://x/", 200, null, "{}");

        _store.Clear(Tenant, Connector).Should().Be(2);

        _store.List(Tenant, Connector).Should().BeEmpty();
        _store.Get(Tenant, "dexcom", other.Id).Should().NotBeNull();
    }

    [Fact]
    public void A_capture_is_read_only_under_its_own_tenant_and_connector()
    {
        var capture = Add("{}");

        _store.Get(Guid.NewGuid(), Connector, capture.Id).Should().BeNull();
        _store.Get(Tenant, "dexcom", capture.Id).Should().BeNull();
        _store.List(Guid.NewGuid(), Connector).Should().BeEmpty();
    }

    /// <summary>
    /// The store's only dependency is a clock: it holds nothing that could reach the database, so a
    /// capture lives in this process's memory alone.
    /// </summary>
    [Fact]
    public void The_store_and_handler_depend_on_nothing_that_reaches_the_database()
    {
        typeof(ConnectorResponseCaptureStore).GetConstructors().SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType).Should().BeEquivalentTo([typeof(TimeProvider)]);
        typeof(ResponseCaptureHandler).GetConstructors().SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType).Should().BeEquivalentTo([typeof(ConnectorResponseCaptureStore)]);
    }

    private CapturedResponse Add(string body) =>
        _store.Add(Tenant, Connector, "GET", "https://carelink.example/data", 200, "application/json", body);
}
