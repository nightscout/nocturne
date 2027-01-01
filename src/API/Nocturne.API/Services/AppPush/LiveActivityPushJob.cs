using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LiveActivities;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Services.Push.Contracts;

namespace Nocturne.API.Services.AppPush;

/// <summary>
/// Shows each new reading of a site in the Live Activities of the phones where a person turned it on, and starts the next
/// activity before Apple ends the running one. <see cref="LiveActivityTiming"/> says when.
/// </summary>
/// <remarks>
/// <para>
/// The push itself holds the reading, since a Live Activity loads nothing. So a phone gets one only while its tokens are
/// stored (<see cref="AppPushTokenKinds.LiveActivityUpdate"/>), and only what the person may read at that moment.
/// </para>
/// <para>
/// A push goes out for every new reading, whatever it is, so it never says that a reading changed range. Alerts do that.
/// </para>
/// <para>While the reading is current, a run comes back after <see cref="Pause"/>, for what is due without a new one.</para>
/// </remarks>
internal sealed class LiveActivityPushJob(IAppPushSender sender, TimeProvider time, ILogger<LiveActivityPushJob> logger) : IScheduledJob
{
    internal const string JobName = "live-activity-push";
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    /// <inheritdoc cref="WidgetPushJob.MaxConcurrency"/>
    public int MaxConcurrency => 4;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (!sender.CanSend)
            return JobOutcome.Done;

        var sendable = await run.Services.GetRequiredService<AppPushTokens>().GetSendableAsync(AppPushTokenKinds.LiveActivity, ct);
        if (sendable.Count == 0)
            return JobOutcome.Done;

        var phones = new Phones(sender, time, logger, run);
        foreach (var phone in sendable.GroupBy(target => (target.Owner, target.InstallId)))
            await phones.PushAsync(phone.ToDictionary(target => target.Kind), ct);

        return phones.HaveCurrentReading
            ? JobOutcome.Resume(null, TimeBounds.Earlier(time.GetUtcNow() + Pause, phones.Delivery.WaitsUntil))
            : JobOutcome.Done;
    }

    /// <summary>The phones of one run. A reading is read one time for all those who read it alike.</summary>
    private sealed class Phones(IAppPushSender sender, TimeProvider time, ILogger logger, JobRun run)
    {
        private readonly GrantAccess _access = run.Services.GetRequiredService<GrantAccess>();
        private readonly IAppPushTokenRepository _tokens = run.Services.GetRequiredService<IAppPushTokenRepository>();
        private readonly SubjectGlucoseUnits _units = run.Services.GetRequiredService<SubjectGlucoseUnits>();
        private readonly Dictionary<GlucoseAccess, V4GlucoseReading?> _readings = [];

        public AppPushDelivery Delivery { get; } = new(
            sender, run.Services.GetRequiredService<IAppPushTokenRepository>(), run.RequiredTenant.TenantId, time, logger);

        public bool HaveCurrentReading { get; private set; }

        private DateTimeOffset Now => time.GetUtcNow();

        public async Task PushAsync(IReadOnlyDictionary<string, AppPushTarget> tokens, CancellationToken ct)
        {
            var update = tokens.GetValueOrDefault(AppPushTokenKinds.LiveActivityUpdate);
            var start = tokens.GetValueOrDefault(AppPushTokenKinds.LiveActivityStart);
            var phone = update ?? start!;
            if (await ReadsAsync(phone, ct) is not { } access
                || await ReadingAsync(access, ct) is not { } reading
                || !AppPushDelivery.IsCurrent(reading.Mills.ToUtcDateTime(), Now.UtcDateTime))
                return;

            HaveCurrentReading = true;
            var state = StateOf(update, start, reading.Mills.ToUtcDateTime());
            var sendsUpdate = LiveActivityTiming.SendsUpdate(state, Now);
            if (!sendsUpdate && !LiveActivityTiming.SendsStart(state, Now))
                return;

            var shown = Shown(reading, await _units.UsesMmolAsync(phone.Owner.SubjectId, ct) ? GlucoseUnit.Mmol : GlucoseUnit.MgDl);
            // The answer says whether the activity is still there, which decides about a start.
            if (update is not null && sendsUpdate
                && await SendAsync(update, LiveActivityEvents.Update, start, shown, state, access, ct) is { } updated)
            {
                state = updated.Outcome == AppPushOutcome.DeadToken
                    ? state with { StartedAt = null, Dismissed = updated.Dismissed }
                    : state with { UpdatedAt = updated.ClaimedAt, UpdateAnswer = AnswerOf(updated.Outcome) };
            }

            if (start is not null && LiveActivityTiming.SendsStart(state, Now))
                await SendAsync(start, LiveActivityEvents.Start, start, shown, state, access, ct);
        }

        /// <param name="target">The token.</param>
        /// <param name="what">One of <see cref="LiveActivityEvents"/>.</param>
        /// <param name="start">The start token of the phone, which keeps that the person swiped the activity away.</param>
        /// <param name="shown">The reading.</param>
        /// <param name="state">What the push is decided from.</param>
        /// <param name="access">How <paramref name="shown"/> was read, which must still be how the person may read it.</param>
        /// <param name="ct">Stops the push.</param>
        private async Task<AppPushDelivered?> SendAsync(
            AppPushTarget target, string what, AppPushTarget? start, PushedReading shown, LiveActivityState state, GlucoseAccess access,
            CancellationToken ct)
        {
            var readingAt = shown.Mills.ToUtcDateTime();
            var staleAt = AppPushDelivery.StaleAt(readingAt);
            if (Delivery.Waits(target) || await ReadsAsync(target, ct) != access || Now >= staleAt)
                return null;

            var push = new AppPush
            {
                Kind = PushKinds.LiveActivity,
                Token = target.Token,
                Environment = target.Environment,
                AppId = target.AppId,
                Lifetime = staleAt - Now,
                LiveActivity = new LiveActivityPush
                {
                    Event = what,
                    Reading = shown,
                    StaleAtMills = staleAt.ToMills(),
                    IsRepeat = what == LiveActivityEvents.Update
                        && state is { ContentChanged: false, UpdateAnswer: LiveActivityAnswer.Taken },
                    RenewalFailed = what == LiveActivityEvents.Update && LiveActivityTiming.RenewalFailed(state, Now),
                },
            };
            AppPushTarget? DismissedAt(DateTimeOffset endedAt) =>
                what == LiveActivityEvents.Update && LiveActivityTiming.WasDismissed(state, endedAt) ? start : null;
            if (await Delivery.DeliverAsync(push, target, readingAt, DismissedAt, ct) is not { } delivered)
                return null;

            await _tokens.RecordAnswerAsync(target, delivered.ClaimedAt, AnswerOf(delivered.Outcome), ct);
            return delivered.Outcome == AppPushOutcome.TooMany ? null : delivered;
        }

        private Task<GlucoseAccess?> ReadsAsync(AppPushTarget target, CancellationToken ct) =>
            _access.ReadsGlucoseAsync(target.Owner.GrantId, target.Owner.SubjectId, ct);

        private async Task<V4GlucoseReading?> ReadingAsync(GlucoseAccess access, CancellationToken ct)
        {
            if (_readings.TryGetValue(access, out var known))
                return known;

            // The run reads as no one, with the whole history. This reads as the person does.
            await using var scope = TenantJobScope.OpenFor(
                run.Services, TenantReader.Of(run.Services).ClampedToDay(access.HistoryClamped), JobName);
            return _readings[access] = await scope.ServiceProvider.GetRequiredService<IWidgetSummaryService>()
                .GetClassifiedReadingAsync(access.ReadsTherapy, ct);
        }
    }

    /// <remarks>
    /// The time of the reading stands for the content, since no value is stored with a token. What changes about the same
    /// reading, such as its range after an edit of a rule, comes with the next repeat.
    /// </remarks>
    private static LiveActivityState StateOf(AppPushTarget? update, AppPushTarget? start, DateTime readingAt) => new()
    {
        StartedAt = update?.ActivityStartedAt,
        ContentChanged = update?.LastPushedReadingAt != readingAt,
        UpdatedAt = update?.LastPushAt,
        UpdateAnswer = update?.LastPushAnswer ?? LiveActivityAnswer.None,
        CanStart = start is not null,
        StartTriedAt = start is null ? default : TimeBounds.Later(start.TurnedOnAt ?? start.CreatedAt, start.LastPushAt),
        StartAnswer = start?.LastPushAt > (start?.TurnedOnAt ?? start?.CreatedAt) ? start.LastPushAnswer : null,
        UnansweredStarts = start?.UnansweredStarts ?? 0,
        Dismissed = start?.DismissedAt is not null,
    };

    private static LiveActivityAnswer AnswerOf(AppPushOutcome outcome) => outcome switch
    {
        AppPushOutcome.Sent => LiveActivityAnswer.Taken,
        AppPushOutcome.Refused or AppPushOutcome.DeadToken => LiveActivityAnswer.Refused,
        _ => LiveActivityAnswer.None,
    };

    private static PushedReading Shown(V4GlucoseReading reading, GlucoseUnit unit) => new()
    {
        Value = GlucoseUnits.FromMgdl(reading.Sgv, unit),
        Unit = unit == GlucoseUnit.Mmol ? LiveActivityWords.Mmol : LiveActivityWords.MgDl,
        Range = (reading.Status ?? GlucoseStatus.Unknown).ToString(),
        Arrow = reading.Direction.ToString(),
        // A small fall rounds to a minus zero, which JSON would keep.
        Change = reading.Delta is { } change ? GlucoseUnits.FromMgdl(change, unit) + 0.0 : null,
        Mills = reading.Mills,
        OutsideSensorRange = reading.OutsideSensorRange?.ToString(),
    };
}
