using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// When each tenant's real-time listener may connect again, after its connects failed or its
/// connections did not last: <see cref="FirstDelay"/> after the first failure, doubling with each
/// failure in a row up to <see cref="MaxDelay"/>, each wait a random point in the upper half of that.
/// </summary>
/// <remarks>
/// A site that refuses the listener (a 400 to the handshake, a proxy that rejects it, a server that
/// is down) is asked again about twice an hour at most, not on every supervision pass. A connection
/// that lasts <see cref="StableConnection"/> clears the failures, and its loss is retried on the
/// <see cref="QuickRetries"/> schedule before any hold, so a site that restarts, or a host that ends
/// every connection after a few minutes, is reconnected within seconds. A hold is kept per
/// <see cref="ListenerTarget"/>, in memory only, so a tenant who corrects the address, its token or
/// the API secret is not held for the old one's failures.
/// </remarks>
/// <param name="clock">The clock the holds run on.</param>
/// <param name="jitter">A value in [0, 1] for each wait; <see cref="Random.Shared"/> unless a test fixes it.</param>
internal sealed class RealtimeReconnectBackoff(TimeProvider clock, Func<double> jitter)
{
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a connection must last for its loss not to count as a failure: well under the 300 s at
    /// which some hosts end every connection, and well over the seconds in which a site that drops each
    /// session it accepts drops it.
    /// </summary>
    internal static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The waits before each connect after a connection that lasted is lost, to each of which a random
    /// part of up to half as much again is added. A site that takes a minute or two to restart is
    /// connected again when it is back; one still down after the last counts one failure.
    /// </summary>
    internal static readonly TimeSpan[] QuickRetries =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    private readonly ConcurrentDictionary<Guid, Hold> _holds = new();

    private sealed record Hold(ListenerTarget Target, int Failures, DateTimeOffset Until);

    /// <param name="clock">The clock the holds run on.</param>
    public RealtimeReconnectBackoff(TimeProvider clock)
        : this(clock, Random.Shared.NextDouble)
    {
    }

    /// <summary>When the tenant's listener of <paramref name="target"/> may connect again, or null when it may now.</summary>
    public DateTimeOffset? HeldUntil(Guid tenantId, ListenerTarget target) =>
        _holds.TryGetValue(tenantId, out var hold) && hold.Target == target && clock.GetUtcNow() < hold.Until
            ? hold.Until
            : null;

    /// <summary>Records a failed connect and answers when the next may be made.</summary>
    public DateTimeOffset Failed(Guid tenantId, ListenerTarget target)
    {
        var now = clock.GetUtcNow();
        return _holds.AddOrUpdate(
                tenantId,
                _ => new Hold(target, 1, now + Delay(1, jitter())),
                (_, previous) =>
                {
                    var failures = previous.Target == target ? previous.Failures + 1 : 1;
                    return new Hold(target, failures, now + Delay(failures, jitter()));
                })
            .Until;
    }

    /// <summary>
    /// Records the loss of a connection made at <paramref name="connectedAt"/>, or of one whose connect
    /// was never seen when it is null. Answers null when the connection lasted, which clears the
    /// failures; otherwise the loss counts as a failed connect, and the answer is when the next may be made.
    /// </summary>
    public DateTimeOffset? Lost(Guid tenantId, ListenerTarget target, DateTimeOffset? connectedAt)
    {
        if (connectedAt is { } at && clock.GetUtcNow() - at >= StableConnection)
        {
            _holds.TryRemove(tenantId, out _);
            return null;
        }

        return Failed(tenantId, target);
    }

    /// <summary>The wait before quick retry <paramref name="attempt"/> (from 0) of <see cref="QuickRetries"/>.</summary>
    public TimeSpan QuickRetryWait(int attempt) => QuickRetryWait(attempt, jitter());

    /// <summary>
    /// <see cref="QuickRetries"/>[<paramref name="attempt"/>] with up to half as much again added by
    /// <paramref name="jitter"/>.
    /// </summary>
    internal static TimeSpan QuickRetryWait(int attempt, double jitter) =>
        QuickRetries[attempt] * (1 + 0.5 * Math.Clamp(jitter, 0, 1));

    /// <summary>
    /// The wait after <paramref name="failures"/> failures in a row: <see cref="FirstDelay"/> doubled
    /// for each after the first, capped at <see cref="MaxDelay"/>, scaled into its upper half by
    /// <paramref name="jitter"/>.
    /// </summary>
    internal static TimeSpan Delay(int failures, double jitter)
    {
        var full = TimeBounds.Shorter(MaxDelay, FirstDelay * Math.Pow(2, Math.Clamp(failures - 1, 0, 16)));
        return full * (0.5 + 0.5 * Math.Clamp(jitter, 0, 1));
    }
}

/// <summary>
/// What a listener connects with: the site's address, the query its handshake carries (which can hold
/// the access token), and a digest of the API secret or token it authorizes with, so the secret itself
/// is not kept beside the hold or the listener.
/// </summary>
internal sealed record ListenerTarget(Uri BaseUri, string? Query, string? SecretDigest)
{
    public static ListenerTarget Of(NightscoutAddress address, string? apiSecret) =>
        new(address.BaseUri, address.Query, Digest(apiSecret));

    public static ListenerTarget Of(Uri baseUri, string accessToken) =>
        new(baseUri, Query: null, Digest(accessToken));

    private static string? Digest(string? secret) =>
        string.IsNullOrEmpty(secret)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
