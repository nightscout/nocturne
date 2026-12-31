using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Services.Push.Contracts;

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
/// A server that stops between the claim and the send (<see cref="AppPushDelivery"/>), or a sender that fails, costs that
/// widget one refresh.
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

    /// <summary>The app asks for new data when the push comes, and by then a push that is older says nothing new.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal const string CollapseId = "widgets";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    /// <summary>A push service that does not answer holds each run for a while.</summary>
    public int MaxConcurrency => 4;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (!sender.CanSend)
            return JobOutcome.Done;

        var sendable = await run.Services.GetRequiredService<AppPushTokens>().GetSendableAsync([AppPushTokenKinds.Widget], ct);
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
        var delivery = new AppPushDelivery(
            sender, run.Services.GetRequiredService<IAppPushTokenRepository>(), run.RequiredTenant.TenantId, time, logger);
        var pushes = 0;
        foreach (var target in due)
        {
            if (!AppPushDelivery.IsCurrent(readingAt, Now))
                return JobOutcome.Done;
            // Those that wait do not count, so they never take the place of the others.
            if (delivery.Waits(target))
                continue;
            if (pushes == PushesPerRun)
                return JobOutcome.Resume(null, time.GetUtcNow() + Pause);
            if (!await access.StillGivesAsync(target.Owner.GrantId, target.Owner.SubjectId, Scope.GlucoseRead, ct))
                continue;

            var push = new AppPush
            {
                Kind = PushKinds.Widget,
                Token = target.Token,
                Environment = target.Environment,
                AppId = target.AppId,
                Lifetime = Lifetime,
                CollapseId = CollapseId,
            };
            if (await delivery.DeliverAsync(push, target, readingAt, wasDismissed: null, ct) is not null)
                pushes++;
        }

        return delivery.WaitsUntil is { } until
            ? JobOutcome.Resume(null, TimeBounds.Later(time.GetUtcNow() + Pause, until))
            : JobOutcome.Done;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;
}
