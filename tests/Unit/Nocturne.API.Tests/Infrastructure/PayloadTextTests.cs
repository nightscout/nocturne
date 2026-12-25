using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
public class PayloadTextTests
{
    private sealed class Textless
    {
        public override string? ToString() => null;
    }

    [Fact]
    public void A_value_that_is_there_is_read_as_text()
    {
        PayloadText.Of(new { count = 3 }, "activity").Should().Be("{ count = 3 }");
        new Dictionary<string, object> { ["count"] = 11 }.TextAt("count").Should().Be("11");
    }

    [Fact]
    public void A_missing_payload_is_named()
    {
        foreach (var payload in new object?[] { null, new Textless() })
            FluentActions.Invoking(() => PayloadText.Of(payload, "activity")).Should().Throw<InvalidOperationException>().WithMessage("*'activity'*");
    }

    [Fact]
    public void A_missing_metadata_value_is_named_with_the_keys_that_are_there()
    {
        var metadata = new Dictionary<string, object> { ["team"] = "Ward 4", ["count"] = new Textless() };

        FluentActions.Invoking(() => metadata.TextAt("staff")).Should().Throw<InvalidOperationException>().WithMessage("*'staff'*team, count*");
        FluentActions.Invoking(() => metadata.TextAt("count")).Should().Throw<InvalidOperationException>().WithMessage("*'count'*");
        FluentActions.Invoking(() => ((Dictionary<string, object>?)null).TextAt("staff")).Should().Throw<InvalidOperationException>().WithMessage("*'staff'*");
    }
}
