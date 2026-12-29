using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A <see cref="PrivateOrigins"/> for which no name resolves, so a save approves no address.</summary>
internal static class NoPrivateOrigins
{
    public static readonly PrivateOrigins Instance = new((_, _) => ValueTask.FromResult<IReadOnlyList<System.Net.IPAddress>>([]));
}
