using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Nocturne.Tv.Core.Setup;

/// <summary>What the page does after someone sent an address.</summary>
/// <param name="Problem">What was wrong with it, or null when nothing was.</param>
/// <param name="Next">Where the phone goes on, or null when it has nowhere to go.</param>
public sealed record PhoneAnswer(string? Problem, string? Next);

/// <summary>
/// A page that the TV itself serves on the home network, so that the address of a site is entered on a phone and not
/// with the remote. Its own address has a secret that only the QR code on the screen tells. It ends when the TV leaves that
/// page, and after 10 minutes at the latest: the app is not told when someone leaves it with the Home button.
/// </summary>
/// <remarks>
/// The .NET of the TV has no web server that it is sure to come with. This one answers one request for each
/// connection, and is strict about the little it reads, because anyone on the network can send it something.
/// </remarks>
public sealed class PhonePage : IDisposable
{
    private const int LongestRequest = 16 * 1024;
    private const int MostAtOnce = 8;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;
    private readonly string _path;
    private readonly Func<string, bool, Task<PhoneAnswer>> _answer;
    private readonly SemaphoreSlim _room = new(MostAtOnce);
    private readonly SemaphoreSlim _turn = new(1);
    private PhoneAnswer? _taken;
    private volatile bool _closed;

    private PhonePage(TcpListener listener, IPAddress host, Func<string, bool, Task<PhoneAnswer>> answer)
    {
        var secret = new byte[16];
        using (var random = RandomNumberGenerator.Create())
            random.GetBytes(secret);
        _path = "/" + string.Concat(secret.Select(b => b.ToString("x2")));
        (_listener, _answer) = (listener, answer);
        Address = $"http://{host}:{((IPEndPoint)listener.LocalEndpoint).Port}{_path}";
    }

    /// <summary>What to open on the phone.</summary>
    public string Address { get; }

    /// <summary>Starts serving the page, or gives null when that is not possible.</summary>
    /// <param name="host">The address of this TV, see <see cref="HomeAddress"/>.</param>
    /// <param name="answer">Takes the address that was entered, and whether the TV may acknowledge alerts.</param>
    public static PhonePage? Open(IPAddress? host, Func<string, bool, Task<PhoneAnswer>> answer)
    {
        if (host is null)
            return null;
        try
        {
            var listener = new TcpListener(host, 0);
            listener.Start();
            var page = new PhonePage(listener, host, answer);
            _ = Task.Run(page.ListenAsync);
            return page;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// The address of this TV on the home network, or null when it has none. One that others than the home can reach is
    /// not used.
    /// </summary>
    public static IPAddress? HomeAddress()
    {
        try
        {
            // Nothing is sent: it only makes the system choose the network it would use.
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(IPAddress.Parse("192.0.2.1"), 9);
            var address = ((IPEndPoint)socket.LocalEndPoint).Address;
            return IsOfHome(address) ? address : null;
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>Whether an address is of the ranges that home networks use.</summary>
    public static bool IsOfHome(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and < 32) || (bytes[0] == 192 && bytes[1] == 168));
    }

    public void Dispose()
    {
        _closed = true;
        _listener.Stop();
    }

    private async Task ListenAsync()
    {
        while (!_closed)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                if (_room.Wait(0))
                    _ = ServeAsync(client);
                else
                    client.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_closed)
                    await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                string? request;
                using (HangUpAfter(Patience, client))
                    request = await ReadAsync(stream).ConfigureAwait(false);
                if (request is null)
                    return;
                var response = Encoding.UTF8.GetBytes(await AnswerAsync(request).ConfigureAwait(false));
                using (HangUpAfter(Patience, client))
                    await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The phone went away, or the page was closed. Whatever it is, the TV goes on.
        }
        finally
        {
            _room.Release();
        }
    }

    /// <summary>Ends a connection that takes too long. Not every .NET of a TV can stop a read that has begun.</summary>
    private static IDisposable HangUpAfter(TimeSpan time, TcpClient client) => new Timer(_ => client.Dispose(), null, time, Timeout.InfiniteTimeSpan);

    /// <summary>One whole request, or null when it is not one this page could have sent.</summary>
    private static async Task<string?> ReadAsync(NetworkStream stream)
    {
        var buffer = new byte[LongestRequest];
        for (var length = 0; length < buffer.Length;)
        {
            var read = await stream.ReadAsync(buffer, length, buffer.Length - length).ConfigureAwait(false);
            if (read == 0)
                return null;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0 && length - end - 4 >= LengthOfBody(text.Substring(0, end)))
                return text;
        }

        return null;
    }

    private static int LengthOfBody(string head)
    {
        const string Name = "Content-Length:";
        var line = head.Split('\n').FirstOrDefault(l => l.StartsWith(Name, StringComparison.OrdinalIgnoreCase));
        return line is not null && int.TryParse(line.Substring(Name.Length), out var length) && length >= 0 ? length : 0;
    }

    private async Task<string> AnswerAsync(string request)
    {
        var line = request.Substring(0, request.IndexOf('\r')).Split(' ');
        if (line.Length != 3 || line[1] != _path || line[0] is not ("GET" or "POST"))
            return Response("404 Not Found", "");
        if (line[0] == "GET")
            return _taken is { } before ? After(before) : Page(null, "", false);

        var form = FieldsOf(request.Substring(request.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4));
        var (entered, mayAcknowledge) = (form.TryGetValue("address", out var text) ? text.Trim() : "", form.ContainsKey("acknowledge"));
        // A phone that sends twice, as on a double tap, shows only the second answer.
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_taken is { } taken)
                return After(taken);
            var answer = await _answer(entered, mayAcknowledge).ConfigureAwait(false);
            if (answer.Problem is not null)
                return Page(answer.Problem, entered, mayAcknowledge);
            _taken = answer;
            return After(answer);
        }
        finally
        {
            _turn.Release();
        }
    }

    private static Dictionary<string, string> FieldsOf(string form)
    {
        var fields = new Dictionary<string, string>();
        foreach (var field in form.Split('&'))
        {
            var at = field.IndexOf('=');
            if (at > 0)
                fields[WebUtility.UrlDecode(field.Substring(0, at))] = WebUtility.UrlDecode(field.Substring(at + 1));
        }

        return fields;
    }

    private static string After(PhoneAnswer answer) =>
        answer.Next is { } next
            ? Response("303 See Other", "", $"Location: {new Uri(next).AbsoluteUri}\r\n")
            : Response("200 OK", Html("<h1>Look at your TV</h1><p>It shows how to go on.</p>"));

    private static string Page(string? problem, string entered, bool mayAcknowledge) => Response("200 OK", Html(
        $"""
        <h1>Connect your TV</h1>
        <form method="post">
        <label for="address">Your Nocturne address</label>
        <input id="address" name="address" type="text" inputmode="url" autocomplete="url" autocapitalize="off" autocorrect="off" spellcheck="false" maxlength="200" placeholder="alex.example.com" value="{WebUtility.HtmlEncode(entered)}" required autofocus>
        {(problem is null ? "" : $"<p class=\"problem\" role=\"alert\">{WebUtility.HtmlEncode(problem)}</p>")}
        <p>It is the address you open Nocturne with. You can also paste a link to any page of it.</p>
        <label class="choice"><input type="checkbox" name="acknowledge"{(mayAcknowledge ? " checked" : "")}> Let this TV acknowledge alerts</label>
        <p>Acknowledging stops an alert for everyone. Anyone with the remote could do it.</p>
        <button>Continue</button>
        </form>
        """));

    private static string Html(string body) =>
        $$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Nocturne</title>
        <style>
        :root { color-scheme: dark }
        body { margin: 0 auto; max-width: 28rem; padding: 2rem 1.25rem; background: #030712; color: #f9fafb; font: 1.0625rem/1.5 system-ui, sans-serif }
        h1 { font-size: 1.75rem; line-height: 1.2; margin: 0 0 1.5rem }
        label { display: block; font-weight: 600; margin-bottom: .5rem }
        p { color: #99a1af; margin: .5rem 0 1.5rem }
        .problem { color: #ffb4b4 }
        input[type=text] { box-sizing: border-box; width: 100%; padding: .875rem 1rem; border: 1px solid #6a7282; border-radius: .75rem; background: #101828; color: inherit; font: inherit }
        .choice { display: flex; gap: .75rem; align-items: center }
        .choice input { width: 1.5rem; height: 1.5rem; margin: 0; flex: none }
        button { width: 100%; padding: 1rem; border: 0; border-radius: .75rem; background: #e5e7eb; color: #101828; font: inherit; font-weight: 700 }
        :focus-visible { outline: 3px solid #7aa7ff; outline-offset: 2px }
        </style></head><body>{{body}}</body></html>
        """;

    // There is no form-action in the policy: browsers hold it against the site that the answer leads to as well.
    private static string Response(string status, string body, string headers = "") =>
        $"HTTP/1.1 {status}\r\n{headers}Content-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
        + "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'\r\n"
        + $"Referrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n{body}";
}
