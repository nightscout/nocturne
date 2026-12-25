using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Keeps one context's connection open for a run of its own reads.</summary>
internal static class HeldConnectionExtensions
{
    /// <summary>
    /// Opens <paramref name="context"/>'s connection until the context is disposed, so its reads share one pool
    /// checkout and one session write (<see cref="TenantConnectionInterceptor"/>) in place of one of each per query.
    /// On a provider with no connection (the in-memory one) it does nothing.
    /// </summary>
    /// <remarks>
    /// For a method that creates the context, reads several times on it and returns. Until the context is disposed,
    /// call nothing that opens a context of its own: a request holding one connection while it waits for a second can
    /// deadlock a full pool. For reads across contexts see <see cref="ScopeConnection"/>.
    /// </remarks>
    public static Task HoldConnectionOpenAsync(this NocturneDbContext context, CancellationToken ct) =>
        context.Database.IsRelational() ? context.Database.OpenConnectionAsync(ct) : Task.CompletedTask;
}
