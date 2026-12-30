using System.Threading.RateLimiting;
using Nocturne.API.Extensions;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.API.RateLimiting;

/// <summary>
/// Bounds the refresh requests of the token endpoint: <see cref="PermitLimit"/> for one refresh token and
/// <see cref="AddressPermitLimit"/> for one client address (<see cref="ClientRateLimitKey"/>), each in
/// <see cref="Window"/>.
/// </summary>
/// <remarks>
/// <para>
/// Phones on one mobile network share an address, so the address cannot be the first limit. It stays as the second
/// one, because each refresh hands out a new token: a caller that always sends the newest token never meets the limit
/// of a token. It lets 100 phones behind one address refresh three times in a window, for a phone with a widget and
/// for a retry on a bad connection.
/// </para>
/// <para>
/// A request refused for its token costs the address nothing, or one phone in a loop would stop the refreshes of its
/// neighbors until the window ends. A request refused for its address is not looked up by its token, so invented
/// tokens leave at most <see cref="AddressPermitLimit"/> entries for each address and window. Requests in flight at
/// the same moment can add a few. The limiter drops an entry some seconds after its window ends.
/// </para>
/// <para>Held in process, as <see cref="GuestActivationLimiter"/> is.</para>
/// </remarks>
public sealed class RefreshRequestLimiter : IDisposable
{
    /// <summary>
    /// A client sends a token once. It sends the same one again when an answer was lost, or when two of its processes
    /// refresh at the same time.
    /// </summary>
    public const int PermitLimit = 10;

    public const int AddressPermitLimit = 300;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly PartitionedRateLimiter<string> _tokens = PerKey(PermitLimit);
    private readonly PartitionedRateLimiter<string> _addresses = PerKey(AddressPermitLimit);

    /// <summary>Takes one refresh from the allowance of the token and of the address, or returns the refusal of one.</summary>
    /// <param name="address">The client address, reduced to its partition.</param>
    /// <param name="refreshToken">The refresh token. Only its hash is kept.</param>
    public RateLimitLease Acquire(string address, string refreshToken)
    {
        var hasRoom = _addresses.AttemptAcquire(address, permitCount: 0);
        if (!hasRoom.IsAcquired)
            return hasRoom;

        var forToken = _tokens.AttemptAcquire(HashUtils.Sha256Hex(refreshToken));
        return forToken.IsAcquired ? _addresses.AttemptAcquire(address) : forToken;
    }

    public void Dispose()
    {
        _tokens.Dispose();
        _addresses.Dispose();
    }

    private static PartitionedRateLimiter<string> PerKey(int permitLimit) =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(
            key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permitLimit, Window = Window, QueueLimit = 0 }));
}

/// <summary>
/// Marks the token endpoint, whose refresh requests <see cref="RefreshRequestLimitMiddleware"/> counts apart from the
/// policy that bounds its other requests.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LimitRefreshesByTokenAttribute : Attribute;

/// <summary>
/// Applies <see cref="RefreshRequestLimiter"/> to a refresh request. It runs before the rate-limiting middleware, whose
/// policies cannot wait for the body that says what a token request is, and before request decompression, which takes
/// away the header that says a body is compressed.
/// </summary>
public sealed class RefreshRequestLimitMiddleware(RequestDelegate next, RefreshRequestLimiter limiter)
{
    private static readonly object Counted = new();

    /// <summary>
    /// Whether <see cref="RefreshRequestLimiter"/> admitted the request, so that the policy of the endpoint does not
    /// count it again.
    /// </summary>
    public static bool HasCounted(HttpContext context) => context.Items.ContainsKey(Counted);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<LimitRefreshesByTokenAttribute>() is not null
            && await RefreshRequestBody.PeekTokenAsync(context.Request, context.RequestAborted) is { } refreshToken)
        {
            using var lease = limiter.Acquire(ClientRateLimitKey.Resolve(context), refreshToken);
            if (!lease.IsAcquired)
            {
                await RateLimitRejection.WriteAsync(
                    context,
                    lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : null,
                    context.RequestAborted);
                return;
            }

            context.Items[Counted] = true;
        }

        await next(context);
    }
}
