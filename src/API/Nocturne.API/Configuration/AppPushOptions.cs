namespace Nocturne.API.Configuration;

/// <summary>Which apps may register push tokens, and how often one gets a push. Bound to the <c>AppPush</c> configuration section.</summary>
public sealed class AppPushOptions
{
    public const string SectionName = "AppPush";

    /// <summary>The bundle ids of the apps, matched exactly. Empty by default, which refuses every registration.</summary>
    public List<string> AllowedAppIds { get; set; } = [];

    /// <summary>
    /// The shortest time between two pushes to one widget token. Apple gives each widget a number of refreshes a day and drops
    /// the pushes above it.
    /// </summary>
    public TimeSpan MinimumGap { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>The push service that carries the pushes to Apple. With no address the server sends none.</summary>
    public PushServiceOptions Service { get; set; } = new();
}

/// <summary>The settings <c>AppPush:Service</c>, read once at the start.</summary>
public sealed class PushServiceOptions
{
    /// <summary>
    /// The address of the service, without the path of its endpoint. The key, the push tokens and the readings of Live
    /// Activities go there, so it has https unless the two are on one private network.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>The key that the operator of the service gave this server. A secret: no log and no answer shows it.</summary>
    public string? Key { get; set; }
}
