namespace Nocturne.Services.Push;

/// <summary>
/// The section <c>Push</c>, which the operator gives at run time, for example as <c>Push__Apple__TeamId</c> in the
/// environment. Without it the service starts, is healthy and refuses every request.
/// </summary>
internal sealed class PushOptions
{
    public const string Section = "Push";

    public AppleOptions Apple { get; init; } = new();

    /// <summary>
    /// Who may send, by a name that the log can show: <c>Push__Callers__hosted__Keys__0</c>. A caller can have more
    /// than one key, so that it can change to a new one while the old one still works.
    /// </summary>
    public Dictionary<string, CallerOptions> Callers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public LimitOptions Limits { get; init; } = new();
}

internal sealed class CallerOptions
{
    public string?[] Keys { get; init; } = [];
}

internal sealed class AppleOptions
{
    public string? TeamId { get; init; }

    public string? KeyId { get; init; }

    /// <summary>The path of the <c>.p8</c> file that Apple gives out, as mounted. It is read once, at the start.</summary>
    public string? PrivateKeyFile { get; init; }

    /// <summary>The content of that file, for a host that has no files to mount. The path wins.</summary>
    public string? PrivateKey { get; init; }

    /// <summary>The bundle ids that this service sends for.</summary>
    public string?[] AppIds { get; init; } = [];
}

internal sealed class LimitOptions
{
    /// <summary>For all callers together. While Apple is silent, each request stays for both of its tries.</summary>
    public int AtOnce { get; init; } = 400;

    /// <summary>For one caller, so that one cannot take the room of all.</summary>
    public int AtOncePerCaller { get; init; } = 200;

    public int PerMinutePerCaller { get; init; } = 6000;

    public bool AreUsable => AtOnce > 0 && AtOncePerCaller > 0 && PerMinutePerCaller > 0;
}
