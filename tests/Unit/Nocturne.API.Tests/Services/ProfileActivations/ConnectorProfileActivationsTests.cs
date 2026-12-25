using Nocturne.API.Services.ProfileActivations;

namespace Nocturne.API.Tests.Services.ProfileActivations;

[Trait("Category", "Unit")]
public sealed class ConnectorProfileActivationsTests
{
    [Theory]
    [InlineData(2.0, 7_200_000)]
    [InlineData(-1.5, -5_400_000)]
    public void AConnectorsTimeshift_IsInHours(double hours, long milliseconds) =>
        ConnectorProfileActivations.FromSpan(new StateSpan
        {
            StartTimestamp = DateTime.UnixEpoch,
            Metadata = new Dictionary<string, object> { ["timeshift"] = hours, ["timeshiftUnit"] = "h" },
        }).TimeshiftMs.Should().Be(milliseconds);
}
