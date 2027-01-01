using System.Collections.Concurrent;
using System.Threading.Channels;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.AppPush;

/// <summary>
/// Asks the job ledger for runs of <see cref="WidgetPushJob"/> and <see cref="LiveActivityPushJob"/> off the upload that brought a reading, so a ledger that is
/// slow or down does not hold the upload. A site that waits already is not added again.
/// </summary>
/// <remarks>
/// What waits is in memory only. A server that stops, or a request that fails, loses a push that the next reading asks for
/// again.
/// </remarks>
internal sealed class AppPushRequests(IJobLedger ledger, TimeProvider time, ILogger<AppPushRequests> logger)
    : BackgroundService
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Guid, byte> _waiting = new();
    private readonly Channel<Guid> _sites = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Ask(Guid tenantId)
    {
        if (_waiting.TryAdd(tenantId, 0))
            _sites.Writer.TryWrite(tenantId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var tenantId in _sites.Reader.ReadAllAsync(stoppingToken))
        {
            // Removed before the request, so a reading that comes during it asks again.
            _waiting.TryRemove(tenantId, out _);
            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout, time);
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timeout.Token);
                // First the one that shows the reading itself.
                foreach (var job in (string[])[LiveActivityPushJob.JobName, WidgetPushJob.JobName])
                    await ledger.RequestAsync(job, tenantId, bound.Token).WaitAsync(bound.Token);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, stoppingToken))
            {
                logger.LogWarning(ex, "Could not request the pushes of tenant {TenantId}; its next reading asks again", tenantId);
            }
        }
    }
}
