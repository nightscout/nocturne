using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Tests.Infrastructure;

internal static class GuestSessionCacheTestExtensions
{
    /// <summary>Caches <paramref name="session"/> as a read that answered it would.</summary>
    public static void Set(this GuestSessionCacheService sessions, Guid tenantId, Guid grantId, GuestSessionInfo? session) =>
        sessions.LoadAsync(tenantId, grantId, () => Task.FromResult(new GuestSessionReading(session, Paused: false))).GetAwaiter().GetResult();
}
