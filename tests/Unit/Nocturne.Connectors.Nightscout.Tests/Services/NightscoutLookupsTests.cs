using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

public class NightscoutLookupsTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly NightscoutLookupSource Source = new(Guid.NewGuid(), "Nightscout", "https://ns.example");

    [Fact]
    public void An_id_is_looked_up_recently_until_its_time_passes_and_for_its_own_source_alone()
    {
        var lookups = new NightscoutLookups();
        lookups.Remember(Source, "a", Now);

        lookups.LookedUpRecently(Source, "a", Now).Should().BeTrue();
        lookups.LookedUpRecently(Source, "a", Now.AddTicks(1)).Should().BeFalse();
        lookups.LookedUpRecently(Source, "b", Now).Should().BeFalse();
        lookups.LookedUpRecently(Source with { Tenant = Guid.NewGuid() }, "a", Now).Should().BeFalse();
    }

    [Fact]
    public void Pruning_drops_what_has_passed_of_the_source_alone()
    {
        var other = Source with { Site = "https://other.example" };
        var lookups = new NightscoutLookups();
        lookups.Remember(Source, "past", Now.AddTicks(-1));
        lookups.Remember(Source, "still", Now);
        lookups.Remember(other, "past", Now.AddTicks(-1));

        lookups.Prune(Source, Now);

        lookups.LookedUpRecently(Source, "past", Now.AddHours(-1)).Should().BeFalse();
        lookups.LookedUpRecently(Source, "still", Now).Should().BeTrue();
        lookups.LookedUpRecently(other, "past", Now.AddHours(-1)).Should().BeTrue();
    }
}
