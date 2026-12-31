using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     A loopback HTTP server that keeps the head of each request as the bytes it received, so a test
///     reads the header lines a client put on the wire and not a server's parse of them. It answers
///     every request with one JSON body, as a redirect when it is given a path to send the client to,
///     and closes the connection.
/// </summary>
/// <remarks>
///     On a socket and not on <see cref="HttpListener"/>, whose <c>Stop</c> can miss a
///     <c>GetContextAsync</c> that starts at the same moment, which then never ends.
/// </remarks>
public sealed class WireRecordingServer : IAsyncDisposable
{
    private static readonly byte[] EndOfHead = "\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<string> _received = [];
    private readonly byte[] _answer;
    private readonly Task _accepting;
    private int _connections;

    public WireRecordingServer(string json = "{}", string? redirectTo = null)
    {
        var body = Encoding.UTF8.GetBytes(json);
        _answer =
        [
            .. Encoding.ASCII.GetBytes(
                (redirectTo is null ? "HTTP/1.1 200 OK\r\n" : $"HTTP/1.1 302 Found\r\nLocation: {redirectTo}\r\n") +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n"),
            .. body,
        ];
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>How many connections were accepted, those that sent nothing included.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>
    ///     What each connection sent up to the end of its request head, one character for each byte.
    ///     A connection that sent nothing is not listed.
    /// </summary>
    public IReadOnlyList<string> Received
    {
        get
        {
            lock (_received) return [.. _received];
        }
    }

    /// <summary>The value of <paramref name="name"/> in each request head that has the header, as sent.</summary>
    public IReadOnlyList<string> HeaderValues(string name) =>
    [
        .. Received
            .SelectMany(head => head.Split("\r\n").Skip(1))
            .Where(line => line.StartsWith($"{name}: ", StringComparison.OrdinalIgnoreCase))
            .Select(line => line[(name.Length + 2)..]),
    ];

    private async Task AcceptAsync()
    {
        var stopping = _stopping.Token;
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(stopping);
                Interlocked.Increment(ref _connections);
                _ = ServeAsync(client, stopping);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stopping)
    {
        using (client)
        {
            var stream = client.GetStream();
            var head = new List<byte>();
            var buffer = new byte[4096];
            try
            {
                while (head.Count < 4 || !EndsHead(head))
                {
                    var read = await stream.ReadAsync(buffer, stopping);
                    if (read == 0)
                        break;

                    for (var i = 0; i < read && (head.Count < 4 || !EndsHead(head)); i++)
                        head.Add(buffer[i]);
                }

                if (head.Count > 0)
                {
                    lock (_received)
                        _received.Add(Encoding.Latin1.GetString([.. head]));
                }

                await stream.WriteAsync(_answer, stopping);

                // A close with a request body unread resets the connection, and the client can lose the answer.
                client.Client.Shutdown(SocketShutdown.Send);
                while (await stream.ReadAsync(buffer, stopping) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
            }
        }
    }

    private static bool EndsHead(List<byte> head) =>
        head[^4] == EndOfHead[0] && head[^3] == EndOfHead[1] && head[^2] == EndOfHead[2] && head[^1] == EndOfHead[3];

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();

        // The loop can be between two accepts, and an accept on a stopped listener throws.
        await _accepting;
        _listener.Stop();
        _stopping.Dispose();
    }
}
