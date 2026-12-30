namespace Nocturne.API.Configuration;

/// <summary>Which apps may register widget push tokens. Bound to the <c>WidgetPush</c> configuration section.</summary>
public sealed class WidgetPushOptions
{
    public const string SectionName = "WidgetPush";

    /// <summary>The bundle ids of the apps, matched exactly. Empty by default, which refuses every registration.</summary>
    public List<string> AllowedAppIds { get; set; } = [];
}
