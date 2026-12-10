using System.Text.Json.Nodes;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

internal static class LegacySocketCollectionTestExtensions
{
    /// <summary>Changes the stored document <paramref name="id"/> names, which must be stored.</summary>
    public static async Task<bool> ChangeAsync(
        this ILegacySocketCollection collection, string id, JsonObject set, IReadOnlyCollection<string> unset,
        CancellationToken cancellationToken)
    {
        var found = await collection.FindAsync(id, cancellationToken);
        found.Should().NotBeNull();
        return await found!.ChangeAsync(set, unset, cancellationToken);
    }
}
