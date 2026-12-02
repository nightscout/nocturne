using System.Text.Json;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

public enum PeerIdentityFetchFailure
{
    /// <summary>The operator's policy refuses the address, so nothing was sent; <see cref="PeerIdentityFetch.Refusal"/> says why.</summary>
    Refused,

    /// <summary>No answer in time, or an address this server may not reach.</summary>
    Unreachable,

    /// <summary>The server answered that it has no identity document.</summary>
    NoDocument,

    /// <summary>The answer is not an identity document.</summary>
    Invalid,

    /// <summary>
    /// The document is another server's; <see cref="PeerIdentityFetch.StatedAddress"/> names it. A
    /// site's host answers this way, and so does a server whose address changed.
    /// </summary>
    NamesAnotherAddress,
}

/// <summary>
/// The identity document of the server at the address asked, or why there is none. Exactly one of
/// <paramref name="Document"/> and <paramref name="Failure"/> is set.
/// </summary>
public sealed record PeerIdentityFetch(
    PeerIdentityDocument? Document,
    PeerIdentityFetchFailure? Failure,
    PeerRefusal? Refusal = null,
    string? StatedAddress = null);

/// <summary>Reads another server's identity document from that server.</summary>
public class PeerIdentityClient(
    IHttpClientFactory clients, PeerAdmission admission, TimeProvider time, ILogger<PeerIdentityClient> logger)
{
    public const int MaxDocumentBytes = 64 * 1024;

    /// <summary>
    /// The identity document the server at <paramref name="address"/> serves about itself. The
    /// address is a server's: a document that names any other address is not returned. Nothing is
    /// sent to an address the operator's policy refuses.
    /// </summary>
    public async Task<PeerIdentityFetch> FetchAsync(string address, CancellationToken ct)
    {
        if (await admission.JudgeAsync(address, ct) is { } refusal)
            return new PeerIdentityFetch(null, PeerIdentityFetchFailure.Refused, refusal);

        PeerAddress.TryNormalize(address, out var normalized);

        // HttpClient.Timeout stops counting once the headers are in, and the body is read after.
        using var deadline = new CancellationTokenSource(PeerHttpClient.Timeout, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            using var client = clients.CreateClient(PeerHttpClient.Name);
            using var response = await client.GetAsync(
                normalized + PeerProtocol.IdentityDocumentPath, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode)
                return Failed(PeerIdentityFetchFailure.NoDocument);

            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token);
            var bytes = new byte[MaxDocumentBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, bounded.Token);
            if (length > MaxDocumentBytes)
                return Failed(PeerIdentityFetchFailure.Invalid);

            var document = JsonSerializer.Deserialize<PeerIdentityDocument>(bytes.AsSpan(0, length), PeerJws.Reading);
            if (!PeerIdentityDocumentCheck.IsWellFormed(document))
                return Failed(PeerIdentityFetchFailure.Invalid);

            PeerAddress.TryNormalize(document!.Address, out var stated);
            return stated == normalized
                ? new PeerIdentityFetch(document, null)
                : new PeerIdentityFetch(null, PeerIdentityFetchFailure.NamesAnotherAddress, StatedAddress: stated);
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
