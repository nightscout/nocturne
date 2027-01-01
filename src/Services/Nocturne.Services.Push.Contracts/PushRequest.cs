using System.Text.Json.Serialization;

namespace Nocturne.Services.Push.Contracts;

/// <summary>
/// One push, as JSON in the body of a <c>POST</c> to <see cref="PushRoutes.Push"/>. The caller proves itself with its
/// own key in the header <c>Authorization: Bearer</c>.
/// </summary>
/// <remarks>
/// <para>
/// The request names a kind and never holds the body that Apple gets: the service makes that. A field that does not
/// belong to the kind is refused, so nothing about a person can come along by mistake.
/// </para>
/// <para>
/// The service answers in at most <see cref="PushRoutes.LongestAnswer"/>. A caller waits longer than that, since one
/// that gives up earlier does not learn what became of the push. The service sends a second time when Apple does not
/// answer, and a caller can do the same, so a device can get the same push twice.
/// </para>
/// </remarks>
public sealed record PushRequest
{
    /// <summary>One of <see cref="PushKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>The bundle id of the app, without the suffix for the kind. The service has a list of those it sends for.</summary>
    [JsonPropertyName("appId")]
    public required string AppId { get; init; }

    /// <summary>One of <see cref="PushEnvironments"/>.</summary>
    [JsonPropertyName("environment")]
    public required string Environment { get; init; }

    /// <summary>The push token that Apple gave the app, in hexadecimal digits.</summary>
    [JsonPropertyName("token")]
    public required string Token { get; init; }

    /// <summary>
    /// How long Apple keeps the push for a device that it cannot reach, up to <see cref="LongestLifetimeSeconds"/>.
    /// Zero asks for one try. It is a length and not a time, so the clocks of the two servers need not agree.
    /// </summary>
    [JsonPropertyName("lifetimeSeconds")]
    public required int LifetimeSeconds { get; init; }

    /// <summary>
    /// With <see cref="PushKinds.Widget"/>, and only then. Pushes with the same id replace each other, which is what makes
    /// the same push twice harmless. Apple allows 64 bytes.
    /// </summary>
    [JsonPropertyName("collapseId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CollapseId { get; init; }

    /// <summary>With <see cref="PushKinds.LiveActivity"/>, and only then.</summary>
    [JsonPropertyName("liveActivity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LiveActivityPush? LiveActivity { get; init; }

    public const int LongestLifetimeSeconds = 3600;

    /// <summary>Leaves out the push token and the reading, since a log line writes this text.</summary>
    public override string ToString() => $"{Kind} push for {AppId}, {Environment}";
}

public static class PushRoutes
{
    public const string Push = "/push";

    /// <summary>Two tries at Apple, each with its own limit, and some time around them.</summary>
    public static readonly TimeSpan LongestAnswer = TimeSpan.FromSeconds(20);
}

/// <summary>What a push does. The kind decides which other fields a request has.</summary>
public static class PushKinds
{
    /// <summary>Tells the widgets of an app that there is something new to load. It says nothing about what.</summary>
    public const string Widget = "widget";

    /// <summary>Starts or changes a Live Activity, which shows the reading that comes with the push.</summary>
    public const string LiveActivity = "liveActivity";
}

/// <summary>Apple's two push services. A push token belongs to one of them.</summary>
public static class PushEnvironments
{
    public const string Production = "production";
    public const string Sandbox = "sandbox";
}
