using Nocturne.API.Configuration;

namespace Nocturne.API.Middleware;

/// <summary>
/// Answers a <c>HEAD</c> on the Nightscout API with the status and headers its <c>GET</c> would have and no
/// body, as Express does for every <c>GET</c> route.
/// </summary>
/// <remarks>
/// The request runs as a <c>GET</c> from here on, so it must come before <c>UseRouting</c>, and what it writes
/// is counted for <c>Content-Length</c> and dropped.
/// <para>
/// NIGHTSCOUT-COMPAT: Nightscout also runs <c>GET /notifications/ack</c> for a <c>HEAD</c>, which silences an
/// alarm. A link preview or a monitor must not do that, so it stays a 405.
/// </para>
/// </remarks>
public class HeadRequestMiddleware(RequestDelegate next)
{
    private static readonly PathString AckPath = new("/api/v1/notifications/ack");

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsHead(request.Method)
            || NightscoutApiPath.Version(request.Path) is null
            || request.Path.StartsWithSegments(AckPath, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var response = context.Response;
        var body = response.Body;
        await using var counted = new CountingStream();
        request.Method = HttpMethods.Get;
        response.Body = counted;
        try
        {
            await next(context);
            await response.BodyWriter.FlushAsync(context.RequestAborted);
        }
        finally
        {
            request.Method = HttpMethods.Head;
            response.Body = body;
        }

        if (!response.HasStarted && response.StatusCode is StatusCodes.Status200OK)
            response.ContentLength ??= counted.Length;
    }

    private sealed class CountingStream : Stream
    {
        private long _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => _length += count;

        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _length += count;
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _length += buffer.Length;
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
