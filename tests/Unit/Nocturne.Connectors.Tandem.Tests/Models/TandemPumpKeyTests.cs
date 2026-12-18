using FluentAssertions;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Models;

public class TandemPumpKeyTests
{
    private static TandemBffPump Pump(string assignmentId, string? serial) =>
        new() { AssignmentId = assignmentId, SerialNumber = serial };

    [Theory]
    [InlineData(0, 5, "5", "1111111.5")]
    [InlineData(3, 5, "3-5", "1111111.3-5")]
    public void A_pump_that_does_not_own_the_bare_keys_leads_each_key_with_its_serial(
        long group, long number, string bare, string qualified)
    {
        TandemPumpKey.Of(Pump("a", "x"), "a").KeyOf(group, number).Should().Be(bare);
        TandemPumpKey.Of(Pump("b", "1111111"), "a").KeyOf(group, number).Should().Be(qualified);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_pump_with_no_serial_leads_each_key_with_its_assignment_id(string? serial) =>
        TandemPumpKey.Of(Pump("b", serial), "a").KeyOf(0, 5).Should().Be("b.5");

    [Fact]
    public void A_qualified_key_is_never_a_bare_key_and_two_pumps_never_share_one()
    {
        var bare = TandemPumpKey.Bare("a");
        var first = TandemPumpKey.Of(Pump("b", "1"), "a");
        var second = TandemPumpKey.Of(Pump("c", "12"), "a");

        first.KeyOf(2, 3).Should().Contain(".");
        bare.KeyOf(2, 3).Should().NotContain(".");
        first.KeyOf(2, 3).Should().NotBe(second.KeyOf(2, 3));
        first.KeyOf(0, 23).Should().NotBe(second.KeyOf(0, 3));
        first.KeyOf(0, 5).Should().NotBe(bare.KeyOf(0, 5));
    }

    [Theory]
    [InlineData(null, "5", true)]
    [InlineData(null, "3-5", true)]
    [InlineData(null, "", false)]
    [InlineData(null, "-5", false)]
    [InlineData(null, "3-", false)]
    [InlineData(null, "3-4-5", false)]
    [InlineData(null, "5a", false)]
    [InlineData(null, "1111111.5", false)]
    [InlineData("1111111", "1111111.5", true)]
    [InlineData("1111111", "1111111.3-5", true)]
    [InlineData("1111111", "1111111.", false)]
    [InlineData("1111111", "1111111", false)]
    [InlineData("1111111", "11111112.5", false)]
    [InlineData("1111111", "2222222.5", false)]
    [InlineData("1111111", "1111111.5_1111111.6", false)]
    [InlineData("1111111", "5", false)]
    public void A_pump_names_only_the_keys_it_writes(string? serial, string key, bool named)
    {
        var pump = serial is null ? TandemPumpKey.Bare("a") : new TandemPumpKey("b", serial);

        pump.Names(key).Should().Be(named);
    }
}
