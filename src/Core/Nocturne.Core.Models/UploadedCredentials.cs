namespace Nocturne.Core.Models;

/// <summary>
/// The top-level fields of a legacy document that Nightscout reads as a credential: its API secret and its access
/// token. A document is stored without them, since everyone who can read the collection would read them.
/// </summary>
/// <remarks>
/// <para>
/// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 (<c>lib/authorization/index.js</c>) signs a request in with one in its body,
/// and removes it only where it reads it: from the first document of a list, and a secret only when neither the header
/// nor the query has one. Its v3 and its socket never look for them. Nocturne removes them always and signs nothing in
/// with them.
/// </para>
/// <para>
/// The names match exactly, and only at the top level. A v3 settings document keeps them, as in Nightscout.
/// </para>
/// </remarks>
public static class UploadedCredentials
{
    public static readonly IReadOnlyList<string> Names = ["secret", "token"];

    /// <summary>
    /// The unknown fields <paramref name="document"/> was sent with: <paramref name="fields"/>, those it still has, and
    /// the credentials taken from it. A fingerprint reads these, whether it is taken before the credentials are removed
    /// or after, or a document pulled again would read as edited at its source and be written over an edit made here.
    /// </summary>
    public static Dictionary<string, object>? AsSent(ProcessableDocumentBase document, Dictionary<string, object>? fields) =>
        document.TakenCredentials is not { } taken ? fields
            : new((fields ?? []).Concat(taken).DistinctBy(field => field.Key), StringComparer.Ordinal);
}
