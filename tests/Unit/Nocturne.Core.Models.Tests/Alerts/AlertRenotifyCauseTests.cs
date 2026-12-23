using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AlertRenotifyCauseTests
{
    [Fact]
    public void Every_cause_is_read_back_from_the_name_it_is_stored_and_sent_by()
    {
        foreach (var cause in Enum.GetValues<AlertRenotifyCause>())
        {
            var name = JsonSerializer.SerializeToElement(cause).GetString();
            AlertRenotifyCauses.FromStored(name).Should().Be(cause, "'{0}' is stored for it", name);
        }
    }

    [Fact]
    public void A_name_this_build_does_not_know_is_no_cause()
    {
        AlertRenotifyCauses.FromStored("later").Should().BeNull();
        AlertRenotifyCauses.FromStored(null).Should().BeNull();
    }
}
