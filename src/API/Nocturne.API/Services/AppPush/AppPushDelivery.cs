using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.AppPush;

/// <summary>Sends the pushes of one run of a job: claims each in the database, and settles what the answer says of its token.</summary>
/// <remarks>
/// The claim (<see cref="IAppPushTokenRepository.ClaimPushAsync"/>) is the last thing before the push, so a token that is
/// removed until then gets none. It is given back only when the sender took no push for now, since then nothing went to
/// Apple.
/// </remarks>
internal sealed class AppPushDelivery(
    IAppPushSender sender, IAppPushTokenRepository tokens, Guid tenantId, TimeProvider time, ILogger logger)
{
    /// <summary>For a sender that does not keep to a time of its own.</summary>
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>When the first of the pushes that had to wait can go out. Null when none waits.</summary>
    public DateTimeOffset? WaitsUntil { get; private set; }

    /// <summary>Whether a reading of <paramref name="at"/> is shown as current at <paramref name="now"/>.</summary>
    internal static bool IsCurrent(DateTime at, DateTime now) => now <= StaleAt(at);

    /// <summary>Until when a reading of <paramref name="at"/> is shown as current.</summary>
    internal static DateTime StaleAt(DateTime at) => at.AddMinutes(GlucoseConstants.StaleAfterMinutes);

    /// <summary>Whether the pushes to the Apple service of <paramref name="target"/> have to wait now.</summary>
    public bool Waits(AppPushTarget target)
    {
        if (sender.HeldUntil(target.Environment) is not { } held || held <= time.GetUtcNow())
            return false;

        WaitsUntil = TimeBounds.Earlier(held, WaitsUntil);
        return true;
    }

    /// <summary>
    /// Sends <paramref name="push"/> to <paramref name="target"/> for the reading of <paramref name="readingAt"/>. Null, and
    /// nothing sent, when the claim is refused.
    /// </summary>
    /// <param name="push">The push.</param>
    /// <param name="target">Its token.</param>
    /// <param name="readingAt">The time of the reading.</param>
    /// <param name="dismissedAt">
    /// For the token of a Live Activity that is dead since a time: the start token that keeps the dismissal, or null when the
    /// person did not swipe the activity away.
    /// </param>
    /// <param name="ct">Stops the push.</param>
    public async Task<AppPushDelivered?> DeliverAsync(
        AppPush push, AppPushTarget target, DateTime readingAt, Func<DateTimeOffset, AppPushTarget?>? dismissedAt, CancellationToken ct)
    {
        var claimedAt = time.GetUtcNow().UtcDateTime;
        if (!await tokens.ClaimPushAsync(target, readingAt, claimedAt, ct))
            return null;

        var result = await SendAsync(push, target, ct);
        if (result.Outcome == AppPushOutcome.TooMany)
        {
            await tokens.GiveBackPushAsync(target, readingAt, claimedAt, ct);
            WaitsUntil = TimeBounds.Earlier(sender.HeldUntil(target.Environment) ?? time.GetUtcNow(), WaitsUntil);
        }

        // Apple gives no time with some answers. Then only a registration after the claim is newer than the answer.
        AppPushTarget? dismissed = null;
        if (result.Outcome == AppPushOutcome.DeadToken)
        {
            var deadSince = result.DeadSince?.UtcDateTime ?? claimedAt;
            dismissed = dismissedAt?.Invoke(deadSince);
            await tokens.RemoveDeadAsync(target, deadSince, dismissed, ct);
        }

        return new AppPushDelivered(result.Outcome, claimedAt, dismissed is not null);
    }

    private async Task<AppPushResult> SendAsync(AppPush push, AppPushTarget target, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var result = await sender.SendAsync(push, bound.Token).WaitAsync(bound.Token);
            if (result.Outcome != AppPushOutcome.Sent)
                Log(result.Detail, result.Outcome == AppPushOutcome.DeadToken ? LogLevel.Information : LogLevel.Warning);
            return result;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // Not the exception itself, since its text can hold the token or the reading.
            Log(ex.GetType().Name, LogLevel.Warning);
            return new AppPushResult(AppPushOutcome.Failed);
        }

        void Log(string? reason, LogLevel level) => logger.Log(
            level, "A {Kind} push of tenant {TenantId} was not sent (token {TokenId}): {Reason}", push.Kind, tenantId, target.Id, reason);
    }
}

/// <param name="Outcome">What became of the push.</param>
/// <param name="ClaimedAt">When it was claimed.</param>
/// <param name="Dismissed">Whether the answer says that the person swiped the Live Activity away.</param>
internal readonly record struct AppPushDelivered(AppPushOutcome Outcome, DateTime ClaimedAt, bool Dismissed);
