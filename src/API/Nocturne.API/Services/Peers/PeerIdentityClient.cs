using System.Text.Json;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

public enum PeerIdentityFetchFailure
{
    /// <summary>The operator's policy refuses the address, so nothing was sent; <see cref="PeerIdentityFetch.Refusal"/> says why.</summary>
    Refused,

    /// <summary>No answer, or an address this server may not reach.</summary>
    Unreachable,

    /// <summary>The server answered that it has no identity document.</summary>
    NoDocument,

    /// <summary>The answer is not an identity document.</summary>
    Invalid,
}

/// <summary>A server's identity document, or why there is none. Exactly one of the first two is set.</summary>
public sealed record PeerIdentityFetch(
    PeerIdentityDocument? Document, PeerIdentityFetchFailure? Failure, PeerRefusal? Refusal = null);

/// <summary>Reads another server's identity document.</summary>
public class PeerIdentityClient(
    IHttpClientFactory clients, PeerDirectory directory, ILogger<PeerIdentityClient> logger)
{
    public const int MaxDocumentBytes = 64 * 1024;

    /// <summary>
    /// The identity document served at <paramref name="address"/>. The document is well formed but
    /// may name another address: a site's host answers with its server's document, so a caller
    /// that was given a site learns the server from <see cref="PeerIdentityDocument.Address"/> and
    /// reads it again there. <see cref="PeerDirectory"/> pins a document only for the address it names.
    /// </summary>
    public async Task<PeerIdentityFetch> FetchAsync(string address, CancellationToken ct)
    {
        if (await directory.JudgeAsync(address, ct) is { } refusal)
            return new PeerIdentityFetch(null, PeerIdentityFetchFailure.Refused, refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        try
        {
            using var client = clients.CreateClient(PeerHttpClient.Name);
            using var response = await client.GetAsync(
                normalized + PeerProtocol.IdentityDocumentPath, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return Failed(PeerIdentityFetchFailure.NoDocument);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[MaxDocumentBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
            if (length > MaxDocumentBytes)
                return Failed(PeerIdentityFetchFailure.Invalid);

            var document = JsonSerializer.Deserialize<PeerIdentityDocument>(bytes.AsSpan(0, length));
            return PeerIdentityDocumentCheck.IsWellFormed(document)
                ? new PeerIdentityFetch(document, null)
                : Failed(PeerIdentityFetchFailure.Invalid);
        }
        catch (JsonException)
        {
            return Failed(PeerIdentityFetchFailure.Invalid);
        }
        catch (HttpRequestException ex)
        {
            return Unreachable(ex, normalized!);
        }
        catch (IOException ex)
        {
            return Unreachable(ex, normalized!);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return Unreachable(ex, normalized!);
        }
    }

    private PeerIdentityFetch Unreachable(Exception ex, string address)
    {
        logger.LogInformation(ex, "Could not read the identity document of {Address}", address);
        return Failed(PeerIdentityFetchFailure.Unreachable);
    }

    private static PeerIdentityFetch Failed(PeerIdentityFetchFailure failure) => new(null, failure);
}
