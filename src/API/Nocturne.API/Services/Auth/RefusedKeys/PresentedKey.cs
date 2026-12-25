using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth.RefusedKeys;

/// <summary>
/// A secret or access token that a request sent, as what finds its grant again. A class and not a
/// record, so that logging one cannot print the hash it holds.
/// </summary>
internal sealed class PresentedKey
{
    private PresentedKey(IReadOnlyList<DirectGrantLookup> lookups, Guid? grantId, bool countsOnlyIfGrantEnded = false)
    {
        Lookups = lookups;
        GrantId = grantId;
        CountsOnlyIfGrantEnded = countsOnlyIfGrantEnded;
    }

    internal IReadOnlyList<DirectGrantLookup> Lookups { get; }

    /// <summary>The grant the key belongs to, when the sign-in already knew it.</summary>
    internal Guid? GrantId { get; }

    /// <summary>
    /// Whether the key is a refused one only when its grant is revoked or expired. An app renews a
    /// signed token that merely ran out.
    /// </summary>
    internal bool CountsOnlyIfGrantEnded { get; }

    /// <summary>A key that no live grant matched.</summary>
    internal static PresentedKey Unmatched(IReadOnlyList<DirectGrantLookup> lookups) => new(lookups, null);

    /// <summary>
    /// A key of a known grant: one that is refused itself, or one whose holder can still turn out to
    /// have no access.
    /// </summary>
    internal static PresentedKey Of(Guid grantId) => new([], grantId);

    /// <summary>A signed token that ran out, of a grant nobody has read yet.</summary>
    internal static PresentedKey OfExpiredToken(Guid grantId) => new([], grantId, countsOnlyIfGrantEnded: true);
}

/// <summary>The keys a request sent, collected where each is judged and read once the request is over.</summary>
internal static class PresentedKeyExtensions
{
    private const string PresentedItemKey = "PresentedKeys";
    private const string ExchangedItemKey = "PresentedKeyExchanged";

    internal static void PresentKey(this HttpContext context, PresentedKey key)
    {
        if (context.Items[PresentedItemKey] is List<PresentedKey> keys)
            keys.Add(key);
        else
            context.Items[PresentedItemKey] = new List<PresentedKey> { key };
    }

    internal static IReadOnlyList<PresentedKey> GetPresentedKeys(this HttpContext context) =>
        context.Items[PresentedItemKey] as List<PresentedKey> ?? [];

    /// <summary>Records that the request exchanged a good token, which signs it in as much as a header would.</summary>
    internal static void KeyExchanged(this HttpContext context) => context.Items[ExchangedItemKey] = true;

    internal static bool HasExchangedKey(this HttpContext context) => context.Items.ContainsKey(ExchangedItemKey);
}
