using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     A loopback HTTP server that keeps the head of each request as the bytes it received, so a test
///     reads the header lines a client put on the wire and not a server's parse of them. It answers
///     every request with one JSON body and closes the connection.
/// </summary>
public sealed class WireRecordingServer : IAsyncDisposable
{
    private static readonly byte[] EndOfHead = "\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<string> _received = [];
    private readonly byte[] _answer;
    private readonly Task _accepting;

    public WireRecordingServer(string json = "{}")
    {
        var body = Encoding.UTF8.GetBytes(json);
        _answer =
        [
            .. Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n"),
            .. body,
        ];
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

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
        try
        {
            while (true)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stopping.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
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
                    var read = await stream.ReadAsync(buffer, _stopping.Token);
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

                await stream.WriteAsync(_answer, _stopping.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
            }
        }
    }

    private static bool EndsHead(List<byte> head) =>
        head[^4] == EndOfHead[0] && head[^3] == EndOfHead[1] && head[^2] == EndOfHead[2] && head[^1] == EndOfHead[3];

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stopping.Dispose();
    }
}
