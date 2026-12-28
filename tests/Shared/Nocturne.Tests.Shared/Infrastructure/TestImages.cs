namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// The images of the containers the tests start. The jobs of <c>tests.yml</c> that start them pull them first
/// (<c>.github/scripts/pull-test-images.sh</c>), so an image named anywhere else is pulled within
/// <see cref="ContainerStart.Limit"/>.
/// </summary>
public static class TestImages
{
    public const string Postgres = "postgres:17.12";

    public const string Mongo = "mongo:7";

    /// <summary>The release whose behavior the parity tests compare with.</summary>
    public const string Nightscout = "nightscout/cgm-remote-monitor:15.0.9";

    /// <summary>The oldest release write-back is tested against.</summary>
    public const string OldestNightscout = "nightscout/cgm-remote-monitor:15.0.6";

    public const string LatestDevNightscout = "nightscout/cgm-remote-monitor:latest_dev";
}
