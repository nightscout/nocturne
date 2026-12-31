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
/// Each push is claimed in the database first (<see cref="IAppPushTokenRepository.ClaimPushAsync"/>) and never sent
/// again. A server that stops between the two, or a sender that fails, costs that widget one refresh.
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
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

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
        foreach (var target in due.Take(PushesPerRun))
        {
            if (!IsCurrent(readingAt, Now))
                return JobOutcome.Done;
            if (await access.StillGivesAsync(target.Owner.GrantId, target.Owner.SubjectId, Scope.GlucoseRead, ct)
                && await tokens.ClaimPushAsync(target, readingAt, Now, gap, ct))
                await SendAsync(target, run.RequiredTenant.TenantId, ct);
        }

        return due.Count > PushesPerRun ? JobOutcome.Resume(null, time.GetUtcNow() + Pause) : JobOutcome.Done;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private async Task SendAsync(AppPushTarget target, Guid tenantId, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await sender.SendAsync(
                new AppPush
                {
                    Kind = AppPushTokenKinds.Widget,
                    Token = target.Token,
                    Environment = target.Environment,
                    AppId = target.AppId,
                },
                bound.Token).WaitAsync(bound.Token);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // Not the exception itself: Apple's address of a push holds the token, and its text can name the address.
            logger.LogWarning(
                "A widget push of tenant {TenantId} was not sent (token {TokenId}): {Error}", tenantId, target.Id, ex.GetType().Name);
        }
    }
}
