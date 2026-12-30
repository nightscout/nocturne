namespace Nocturne.API.Configuration;

/// <summary>Which apps may register push tokens. Bound to the <c>AppPush</c> configuration section.</summary>
public sealed class AppPushOptions
{
    public const string SectionName = "AppPush";

    /// <summary>The bundle ids of the apps, matched exactly. Empty by default, which refuses every registration.</summary>
    public List<string> AllowedAppIds { get; set; } = [];
}
