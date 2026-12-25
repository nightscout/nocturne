using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nocturne.Core.Models;

/// <summary>
/// The second part of a treatment's fingerprint, after a <see cref="Separator"/>: a hash of the fields
/// <see cref="UploadedRest.Unread"/> lists, empty with none.
/// </summary>
/// <remarks>
/// Rows keep fingerprints from before it was added, which have no separator. One of those says nothing of these fields,
/// so it names every document its first part is of (<see cref="Names"/>): were it to name none, each stored treatment
/// that has such a field would be read as changed at its source, and written over what was edited here.
/// </remarks>
public static class KeptFieldsFingerprint
{
    private const char Separator = '.';

    /// <summary><paramref name="fingerprint"/>, of the fields it reads itself, with the part for the rest.</summary>
    public static string Append(string fingerprint, Treatment treatment) => fingerprint + Separator + Of(treatment);

    /// <summary><paramref name="fingerprint"/> for a document whose kept fields are not known.</summary>
    public static string Without(string fingerprint) => fingerprint.Split(Separator)[0];

    /// <summary>Whether a document of <paramref name="fingerprint"/> is one that <paramref name="kept"/> was taken of.</summary>
    public static bool Names(string? kept, string fingerprint) =>
        kept == fingerprint || (kept?.Contains(Separator) == false && kept == Without(fingerprint));

    private static string Of(Treatment treatment)
    {
        string[] fields =
        [
            .. UploadedRest.Unread(treatment)
                .OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => (f.Key, Value: WriteBackFingerprint.Canonical(JsonSerializer.SerializeToNode(f.Value))))
                .Where(f => f.Value is not null)
                .SelectMany(f => new[] { f.Key, f.Value! }),
        ];
        return fields.Length == 0
            ? ""
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))))[..32];
    }
}
