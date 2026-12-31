namespace Nocturne.API.Configuration;

/// <summary>Which apps may register push tokens, and how often one gets a push. Bound to the <c>AppPush</c> configuration section.</summary>
public sealed class AppPushOptions
{
    public const string SectionName = "AppPush";

    /// <summary>The bundle ids of the apps, matched exactly. Empty by default, which refuses every registration.</summary>
    public List<string> AllowedAppIds { get; set; } = [];

    /// <summary>
    /// The shortest time between two pushes to one token. Apple gives each widget a number of refreshes a day and drops
    /// the pushes above it.
    /// </summary>
    public TimeSpan MinimumGap { get; set; } = TimeSpan.FromMinutes(25);
}
