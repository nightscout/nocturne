namespace Nocturne.API.RateLimiting;

/// <summary>
/// Bounds how many public year-in-review links one person makes. Each one publishes images the server cannot prove
/// are the cards, on the instance's own host.
/// </summary>
public sealed class WrappedLinkCreateLimiter(IConfiguration configuration)
    : PerPersonLimiter(configuration, 30, TimeSpan.FromHours(1));
