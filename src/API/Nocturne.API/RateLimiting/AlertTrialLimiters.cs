namespace Nocturne.API.RateLimiting;

/// <summary>Bounds how many test alerts one person sends. One goes to every channel of its rule.</summary>
public sealed class AlertTestFireLimiter()
    : PerPersonLimiter(10, TimeSpan.FromMinutes(1));

/// <summary>
/// Bounds how many replays of alert rules one person runs, the check of a rule over the recent past included. The
/// editor runs one for each period a person selects, and the visitors of a demo count as one person.
/// </summary>
public sealed class AlertReplayLimiter()
    : PerPersonLimiter(60, TimeSpan.FromMinutes(1));
