using System.Net;
using System.Text;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// Sends the <see cref="UsageReport"/> to the <see cref="UsageReportReceiver"/> once a day, at the time
/// of day the server drew on its first run.
/// </summary>
/// <remarks>
/// The job ledger gives the run to one instance. The day is claimed before the send, so a run that is
/// cut off after it is not repeated that day. Whatever goes wrong is logged at debug level alone and the
/// next report carries on: the run never fails, so neither the scheduler's log nor the jobs page shows it.
/// </remarks>
public sealed class UsageReportJob(
    UsageReportReceiver receiver,
    UsageReportStore store,
    UsageReportComposer composer,
    IHttpClientFactory clients,
    TimeProvider time,
    ILogger<UsageReportJob> logger) : IScheduledJob
{
    internal const string JobName = "usage-report";

    internal const string HttpClientName = "usage-report";

    /// <summary>The first report waits at least this long, so a stack that is only tried out sends none.</summary>
    internal static readonly TimeSpan FirstReportAfter = TimeSpan.FromHours(1);

    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan StoreRetry = TimeSpan.FromHours(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (receiver.Address is not { } address)
            return JobOutcome.Resume(null, run.StartedAt + TimeSpan.FromDays(1));

        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        DateTimeOffset? next = null;
        try
        {
            var (state, created) = await store.GetOrCreateAsync(ct);
            if (created)
                return JobOutcome.Resume(null, FirstDue(state, now));

            next = DueOn(state, today.AddDays(1));
            if (state.AttemptedOn != today)
                await SendAsync(address, state, today, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogDebug(ex, "The usage report was not sent");
        }

        return JobOutcome.Resume(null, next ?? now + StoreRetry);
    }

    private async Task SendAsync(Uri address, UsageReportStateEntity state, DateOnly today, CancellationToken ct)
    {
        if (await composer.ComposeAsync(state, ct) is not { } composed)
            return;
        if (!await store.TryClaimAsync(today, ct))
            return;

        var body = composed.Report.ToJson();
        using var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            logger.LogDebug("The usage report was answered with {Status}", (int)response.StatusCode);
            return;
        }

        await store.RecordSentAsync(body, composed.SettledThrough, ct);
    }

    internal static DateTimeOffset FirstDue(UsageReportStateEntity state, DateTimeOffset now)
    {
        var earliest = now + FirstReportAfter;
        var due = DueOn(state, DateOnly.FromDateTime(earliest.UtcDateTime));
        return due >= earliest ? due : due.AddDays(1);
    }

    private static DateTimeOffset DueOn(UsageReportStateEntity state, DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue).AddSeconds(state.SendSecond), TimeSpan.Zero);
}
