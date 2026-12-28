using System.Net;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
/// Ends the read of an answer that goes over <see cref="AnswerLimit"/>, counted after decompression.
/// Registered by <c>HttpClientExtensions.ConfigureConnectorClient</c>. It counts however the answer is
/// read, where <see cref="HttpClient.MaxResponseContentBufferSize"/> holds only for one the client buffers.
/// </summary>
public sealed class ResponseSizeHandler(long maxBytes) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);

        // A connection that switched protocols has no answer to read; its content is the connection.
        if (response.StatusCode != HttpStatusCode.SwitchingProtocols && request.Headers.Protocol is null)
            response.Content = new BoundedContent(response.Content, maxBytes);

        return response;
    }

    private sealed class BoundedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly long _maxBytes;

        public BoundedContent(HttpContent inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
            foreach (var (name, values) in inner.Headers.NonValidated)
                Headers.TryAddWithoutValidation(name, values);
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
            new BoundedStream(_inner.ReadAsStream(cancellationToken), Limit());

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new BoundedStream(await _inner.ReadAsStreamAsync(cancellationToken), Limit());

        private AnswerLimit Limit() => new(
            _maxBytes,
            readsText: _inner.Headers.ContentType?.CharSet?.Trim('"').ToLowerInvariant()
                is null or "utf-8" or "utf8" or "us-ascii" or "iso-8859-1");

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var source = CreateContentReadStream(cancellationToken);
            source.CopyTo(stream);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = await CreateContentReadStreamAsync(cancellationToken);
            await source.CopyToAsync(stream, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength is not null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
