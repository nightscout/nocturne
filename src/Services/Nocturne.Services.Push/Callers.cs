using System.Security.Cryptography;
using System.Text;

namespace Nocturne.Services.Push;

/// <summary>The callers that the operator allows, by their keys.</summary>
internal sealed class Callers
{
    /// <summary>It also tells which part of an address can be a key (<see cref="PushHost"/>).</summary>
    internal const int ShortestKey = 32;

    private const string Scheme = "Bearer ";

    private readonly List<(string Caller, byte[] Digest)> _keys = [];

    public Callers(PushOptions options, ILogger<Callers> log)
    {
        foreach (var (caller, settings) in options.Callers)
        {
            foreach (var key in settings.Keys.Select(key => key?.Trim()).OfType<string>().Where(key => key.Length > 0))
            {
                if (key.Length < ShortestKey)
                {
                    log.LogWarning(
                        "A key of the caller {Caller} is not used, because it has fewer than {Shortest} characters",
                        caller, ShortestKey);
                    continue;
                }

                var digest = Digest(key);
                if (_keys.Find(known => known.Digest.AsSpan().SequenceEqual(digest)) is { Caller: { } owner } && owner != caller)
                {
                    log.LogWarning("A key of the caller {Caller} is not used, because {Owner} has the same one", caller, owner);
                    continue;
                }

                _keys.Add((caller, digest));
            }
        }

        if (_keys.Count == 0)
            log.LogWarning("No caller has a key (Push:Callers:<name>:Keys), so every request is refused");
        else
            log.LogInformation("Callers with a key: {Callers}", string.Join(", ", Names));
    }

    public IEnumerable<string> Names => _keys.Select(key => key.Caller).Distinct();

    /// <summary>The caller whose key this <c>Authorization</c> header has, or null.</summary>
    /// <remarks>
    /// Digests have one length, and every key is compared to its end, so the time tells nothing about a key.
    /// </remarks>
    public string? Find(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        var digest = Digest(authorization[Scheme.Length..].Trim());
        string? found = null;
        foreach (var (caller, known) in _keys)
        {
            if (CryptographicOperations.FixedTimeEquals(known, digest))
                found = caller;
        }

        return found;
    }

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}
