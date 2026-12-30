using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.AppPush;

/// <summary>
/// Decides which widgets of a site get a push, and sends it: those with none in the last
/// <see cref="AppPushOptions.MinimumGap"/>, while the newest reading is current and newer than the one of their last push.
/// </summary>
/// <remarks>
/// <para>
/// It takes the time of the reading and never its value. A push that depends on the value, such as one for a change of
/// range, tells a person when to look, which is what an alert does.
/// </para>
/// <para>
/// Each push is claimed in the database first (<see cref="IAppPushTokenRepository.ClaimPushAsync"/>). A server that stops
/// between the two, or a sender that fails, costs that widget one refresh. The claim is given back only when the sender
/// took no push for now, since then nothing went to Apple.
/// </para>
/// <para>
/// A run sends to <see cref="PushesPerRun"/> widgets at most and comes back after <see cref="Pause"/> for the others, so
/// the phones of a site with many do not all ask it for data at once.
/// </para>
/// </remarks>
internal sealed class WidgetPushJob(
    IAppPushSender sender, IOptionsMonitor<AppPushOptions> options, TimeProvider time, ILogger<WidgetPushJob> logger)
    : IScheduledJob
{
    internal const string JobName = "widget-push";
    internal const int PushesPerRun = 20;
    internal static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    /// <summary>For a sender that does not keep to a time of its own.</summary>
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The app asks for new data when the push comes, and by then a push that is older says nothing new.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal const string CollapseId = "widgets";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    /// <summary>A push service that does not answer holds each run for a while.</summary>
    public int MaxConcurrency => 4;

    /// <summary>Whether a reading of <paramref name="at"/> is shown as current at <paramref name="now"/>.</summary>
    internal static bool IsCurrent(DateTime at, DateTime now) =>
        now - at <= TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (!sender.CanSend)
            return JobOutcome.Done;

        var sendable = await run.Services.GetRequiredService<AppPushTokens>().GetSendableAsync(AppPushTokenKinds.Widget, ct);
        if (sendable.Count == 0)
            return JobOutcome.Done;

        var newest = await run.Services.GetRequiredService<ICanonicalGlucoseService>()
            .GetLatestAsync(DeviceClockSkew.LatestCredible(Now), ct);
        if (newest?.Timestamp is not { } readingAt)
            return JobOutcome.Done;

        var gap = options.CurrentValue.MinimumGap;
        var before = Now - gap;
        var due = sendable
            .Where(t => !(t.LastPushAt > before) && !(t.LastPushedReadingAt >= readingAt))
            .ToList();
        var access = run.Services.GetRequiredService<GrantAccess>();
        var tokens = run.Services.GetRequiredService<IAppPushTokenRepository>();
        DateTimeOffset? waitsUntil = null;
        var pushes = 0;
        foreach (var target in due)
        {
            if (!IsCurrent(readingAt, Now))
                return JobOutcome.Done;
            // Those that wait do not count, so they never take the place of the others.
            if (sender.HeldUntil(target.Environment) is { } held && held > time.GetUtcNow())
            {
                waitsUntil = TimeBounds.Earlier(held, waitsUntil);
                continue;
            }

            if (pushes == PushesPerRun)
                return JobOutcome.Resume(null, time.GetUtcNow() + Pause);
            if (!await access.StillGivesAsync(target.Owner.GrantId, target.Owner.SubjectId, Scope.GlucoseRead, ct))
                continue;

            var claimedAt = Now;
            if (!await tokens.ClaimPushAsync(target, readingAt, claimedAt, gap, ct))
                continue;

            pushes++;
            var result = await SendAsync(target, run.RequiredTenant.TenantId, ct);
            if (result.Outcome == AppPushOutcome.TooMany)
            {
                await tokens.GiveBackPushAsync(target, readingAt, claimedAt, ct);
                waitsUntil = TimeBounds.Earlier(sender.HeldUntil(target.Environment) ?? time.GetUtcNow(), waitsUntil);
            }

            // Apple gives no time with some answers. Then only a registration after the claim is newer than the answer.
            if (result.Outcome == AppPushOutcome.DeadToken)
                await tokens.RemoveDeadAsync(target, result.DeadSince?.UtcDateTime ?? claimedAt, ct);
        }

        return waitsUntil is { } until
            ? JobOutcome.Resume(null, TimeBounds.Later(time.GetUtcNow() + Pause, until))
            : JobOutcome.Done;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private async Task<AppPushResult> SendAsync(AppPushTarget target, Guid tenantId, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var result = await sender.SendAsync(
                new AppPush
                {
                    Kind = AppPushTokenKinds.Widget,
                    Token = target.Token,
                    Environment = target.Environment,
                    AppId = target.AppId,
                    Lifetime = Lifetime,
                    CollapseId = CollapseId,
                },
                bound.Token).WaitAsync(bound.Token);
            if (result.Outcome != AppPushOutcome.Sent)
                Log(result.Detail, result.Outcome == AppPushOutcome.DeadToken ? LogLevel.Information : LogLevel.Warning);
            return result;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // Not the exception itself, since its text can hold the token.
            Log(ex.GetType().Name, LogLevel.Warning);
            return new AppPushResult(AppPushOutcome.Failed);
        }

        void Log(string? reason, LogLevel level) => logger.Log(
            level, "A widget push of tenant {TenantId} was not sent (token {TokenId}): {Reason}", tenantId, target.Id, reason);
    }
}
