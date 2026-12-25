using Nocturne.API.Middleware.Handlers;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// How a presented secret or access token is matched to a direct grant, for the sign-in and for the
/// report of a refused key (<see cref="RefusedKeys.RefusedKeyReporter"/>). The lookups are tried in
/// order and the first that finds a grant decides.
/// </summary>
internal static class DirectGrantLookups
{
    /// <summary>An <c>api-secret</c>: a <c>noc_</c> token, or the SHA-1 a Nightscout client sends.</summary>
    /// <remarks>
    /// Some clients (Android ones, for example) send uppercase hex, which the case-sensitive column
    /// comparison would miss: <see cref="HashUtils.Sha1Hex"/> stores lowercase.
    /// </remarks>
    internal static DirectGrantLookup OfApiSecret(string apiSecret) =>
        apiSecret.StartsWith(DirectGrantTokenHandler.TokenPrefix, StringComparison.Ordinal)
            ? new DirectGrantLookup.ByTokenHash([HashUtils.Sha256Hex(apiSecret)])
            : new DirectGrantLookup.ByLegacySecretHash(apiSecret.ToLowerInvariant());

    /// <param name="token">The presented token.</param>
    /// <param name="legacyToken">
    /// The credential exactly as presented, before the <c>noc_</c> prefix was normalized in, or null
    /// when <paramref name="token"/> is what was presented. Kept separate because a dashless Nightscout
    /// token, which is a bare digest, stops parsing as one once a prefix is prepended.
    /// </param>
    internal static IReadOnlyList<DirectGrantLookup> OfToken(string token, string? legacyToken = null)
    {
        // Both spellings of the credential hash to a candidate: the query path normalizes the noc_
        // prefix in, so a token stored under the hash of its bare form would otherwise authenticate
        // over Authorization: Bearer and not over ?token=. Which transport carried a credential must
        // not decide whether it works.
        var candidateHashes = new List<string>(2) { HashUtils.Sha256Hex(token) };
        if (legacyToken != null && !string.Equals(legacyToken, token, StringComparison.Ordinal))
            candidateHashes.Add(HashUtils.Sha256Hex(legacyToken));

        var byHash = new DirectGrantLookup.ByTokenHash(candidateHashes);

        // Nightscout's own rule, reproduced: the part after the last dash authenticates when it is a
        // prefix of the stored digest, so the name-abbrev is cosmetic and any prefix of 16-40 chars
        // works. ExtractDigestPrefix validates it as hex, which is also what makes it safe to use as
        // a LIKE pattern.
        //
        // Two lookups rather than one OR'd predicate. The hash match is what almost every request
        // takes; the digest match is a filtered-index range scan only an imported Nightscout token
        // can satisfy, and OR-ing the two would deny the planner the digest index on every request.
        return LegacyNightscoutToken.ExtractDigestPrefix(legacyToken ?? token) is { } digestPrefix
            ? [byHash, new DirectGrantLookup.ByLegacyTokenDigestPrefix(digestPrefix)]
            : [byHash];
    }

    /// <summary>The path segment of <c>/api/v2/authorization/request/{token}</c>.</summary>
    /// <remarks>Nightguard sends the whole <c>token=...</c> of a token link as the segment.</remarks>
    internal static IReadOnlyList<DirectGrantLookup> OfExchangedToken(string segment)
    {
        const string linkPrefix = "token=";
        return OfToken(segment.StartsWith(linkPrefix, StringComparison.Ordinal) ? segment[linkPrefix.Length..] : segment);
    }
}
