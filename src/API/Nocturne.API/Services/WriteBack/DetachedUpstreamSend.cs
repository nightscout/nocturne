using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.WriteBack;

/// <summary>A send upstream that goes on after the request that caused it is answered.</summary>
/// <remarks>
/// It has a scope of its own, which no ambient state of the caller's reaches, and which reads as no one: the caller is
/// told nothing of what it reads. A send still going when the API stops is lost.
/// </remarks>
internal static class DetachedUpstreamSend
{
    /// <summary>How long an answer waits at most for an upstream that is slow or gone.</summary>
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);

    /// <summary>The sends that have not ended, each with its tenant.</summary>
    private static readonly ConcurrentDictionary<Task, Guid?> UnderWay = new();

    /// <param name="scopes">Opens the scope.</param>
    /// <param name="caller">The tenant the send is for.</param>
    /// <param name="actor">The audit endpoint naming the send.</param>
    /// <param name="send">The send, over the scope's services.</param>
    /// <param name="failed">Told of a failure, which never reaches the caller.</param>
    public static Task RunAsync(
        IServiceScopeFactory scopes, TenantContext? caller, string actor, Func<IServiceProvider, Task> send, Action<Exception> failed)
    {
        Task run;
        using (ExecutionContext.SuppressFlow())
            run = Task.Run(async () =>
            {
                try
                {
                    await using var scope = TenantJobScope.Open(scopes, caller, actor);
                    await send(scope.ServiceProvider);
                }
                catch (Exception ex)
                {
                    failed(ex);
                }
            });

        UnderWay[run] = caller?.TenantId;
        _ = run.ContinueWith(ended => UnderWay.TryRemove(ended, out _), TaskScheduler.Default);
        return run;
    }

    /// <summary>
    /// Ends with the sends for <paramref name="tenantId"/> that are under way now. An answer does not say that its send
    /// has ended, so a test that looks at the upstream after one waits for this.
    /// </summary>
    internal static Task EndedAsync(Guid tenantId) =>
        Task.WhenAll(UnderWay.Where(send => send.Value == tenantId).Select(send => send.Key));

    /// <summary>Waits for <paramref name="send"/>, and no longer than <see cref="AnswerWithin"/>.</summary>
    public static Task BeforeAnswerAsync(Task send, TimeProvider? time = null) =>
        Task.WhenAny(send, Task.Delay(AnswerWithin, time ?? TimeProvider.System));
}

/// <summary>
/// Removes the upstream copies of records a committed delete removed here. The answer waits for it as
/// <see cref="DetachedUpstreamSend.BeforeAnswerAsync"/> says.
/// </summary>
internal sealed class DetachedUpstreamRemoval(
    IServiceScopeFactory scopes, ITenantAccessor tenant, TimeProvider time, ILogger<DetachedUpstreamRemoval> logger)
{
    private const string AuditEndpoint = "write-back:delete";

    /// <param name="sentIds">The ids upstream accepted the records under.</param>
    public Task RemoveAsync<T>(IReadOnlyCollection<string> sentIds) =>
        sentIds.Count == 0
            ? Task.CompletedTask
            : DetachedUpstreamSend.BeforeAnswerAsync(
                DetachedUpstreamSend.RunAsync(
                    scopes, tenant.Context, AuditEndpoint,
                    services => services.GetService<IUpstreamDeletion<T>>()?.RemoveAsync(sentIds) ?? Task.CompletedTask,
                    ex => logger.LogWarning(ex, "The upstream copies of {Count} deleted records were not removed", sentIds.Count)),
                time);
}
