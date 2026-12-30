using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.RateLimiting;

/// <summary>Reads which refresh token a token request sends, and leaves its body as it came.</summary>
internal static class RefreshRequestBody
{
    /// <summary>Far above a refresh request, whose token is under 100 characters.</summary>
    internal const int MaxBytes = 8 * 1024;

    /// <summary>
    /// How long to wait for the rest of a body. Nothing counts the request until then, and the server itself allows a
    /// client a minute to send one.
    /// </summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private const int MaxFields = 16;
    private const string GrantType = "grant_type";
    private const string RefreshToken = "refresh_token";

    /// <summary>
    /// The refresh token of <paramref name="request"/>, or null for a request that is no refresh or not plainly one:
    /// a large, slow, compressed, malformed or oddly encoded body, or a field that is missing, empty or sent twice.
    /// </summary>
    public static async Task<string?> PeekTokenAsync(HttpRequest request, CancellationToken ct)
    {
        // The endpoint cannot read on from a decompressing reader whose wait was stopped, so a compressed body is not read.
        if (request.ContentLength > MaxBytes || request.Headers.ContentEncoding.Count > 0 || !IsPlainForm(request.ContentType))
            return null;

        try
        {
            return await PeekAsync(request.BodyReader, ct) is { } body ? await ReadTokenAsync(body, ct) : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            // The endpoint reads the same body and answers for it.
            return null;
        }
    }

    private static bool IsPlainForm(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var type)
        && type.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
        && (!type.Charset.HasValue || HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The whole body, or null when it is over <see cref="MaxBytes"/> or takes over <see cref="Patience"/>. Nothing is
    /// consumed, so the next reader of the pipe gets every byte.
    /// </summary>
    private static async Task<byte[]?> PeekAsync(PipeReader reader, CancellationToken ct)
    {
        // Not a cancelled token, which would end the pipe for the endpoint as well.
        using var patience = new CancellationTokenSource(Patience);
        await using var stop = patience.Token.Register(() => StopWaiting(reader));
        while (true)
        {
            var read = await reader.ReadAsync(ct);
            var isLarge = read.Buffer.Length > MaxBytes;
            var body = read.IsCompleted && !isLarge ? read.Buffer.ToArray() : null;
            reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
            if (body is not null || isLarge || read.IsCanceled)
                return body;
        }
    }

    private static void StopWaiting(PipeReader reader)
    {
        try
        {
            reader.CancelPendingRead();
        }
        catch (Exception)
        {
            // It throws for a request that was aborted, and an exception on the thread of the timer ends the process.
            // The read that is waiting reports the abort.
        }
    }

    private static async Task<string?> ReadTokenAsync(byte[] body, CancellationToken ct)
    {
        // The parser of the form that the endpoint binds, so both read the same fields.
        var form = await new FormPipeReader(PipeReader.Create(new ReadOnlySequence<byte>(body)), Encoding.UTF8)
        {
            ValueCountLimit = MaxFields,
        }.ReadFormAsync(ct);

        // With a field of the name of its parameter, "request", "request.grant_type" or "request[grant_type]", the
        // endpoint binds the names under it in place of the plain ones.
        return !form.Keys.Any(name => name.Equals("request", StringComparison.OrdinalIgnoreCase) || name.AsSpan().ContainsAny('.', '['))
            && Only(form, GrantType) is { } grantType
            && EnumWireNames<OAuthTokenGrantType>.Parse(grantType) == OAuthTokenGrantType.RefreshToken
                ? Only(form, RefreshToken)
                : null;
    }

    private static string? Only(Dictionary<string, StringValues> form, string name) =>
        form.TryGetValue(name, out var values) && values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0] : null;
}
