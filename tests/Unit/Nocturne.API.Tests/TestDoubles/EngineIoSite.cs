using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// An Engine.IO 4 server as far as a client's connect and upgrade. Over polling it opens a session
/// that offers the WebSocket upgrade and holds each poll until a namespace connect is posted to the same
/// session, which the poll then answers. A WebSocket request is refused with a 400 when
/// <paramref name="refuseWebSockets"/>, as by a proxy that does not pass <c>Upgrade</c> on, and held
/// first while <see cref="HoldWebSockets"/> is on. Otherwise a WebSocket opened without a session is
/// sent the open packet, and the upgrade of a polling session, or a namespace connect sent over the
/// socket, is answered with the namespace connect and a <c>dataUpdate</c>, which the site sends only
/// over a WebSocket. <see cref="Restart"/> forgets
/// every open session and drops every open WebSocket, as a site does when it restarts, and
/// <see cref="ServeAPage"/> answers every polling request with an HTML page, as a parking page does.
/// <see cref="CloseWebSocketsAsync"/> sends each open WebSocket a Close frame and leaves the connection up, as
/// a proxy that reloads does.
/// </summary>
internal sealed class EngineIoSite(bool refuseWebSockets = false)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectsToAnswer = new();
    private readonly ConcurrentDictionary<WebSocket, byte> _webSockets = new();
    private Run _run = new();
    private volatile bool _refuseHandshakes;
    private volatile bool _servingAPage;
    private TaskCompletionSource _webSocketsReleased = Released();
    private int _webSocketRequests;
    private int _sessions;

    public int WebSocketRequests => Volatile.Read(ref _webSocketRequests);

    /// <summary>Whether the site answers a client's Close frame with pings and never with its own.</summary>
    public bool IgnoresClose { get; set; }

    /// <summary>The status of a WebSocket handshake that is refused.</summary>
    public int RefusesWebSocketsWith { get; set; } = StatusCodes.Status400BadRequest;

    /// <summary>The message a namespace connect over a WebSocket is refused with, or null when it is accepted.</summary>
    public string? RefusesConnectWith { get; set; }

    /// <summary>The method and path of each request the site received, a WebSocket handshake included.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The <c>User-Agent</c> of the last polling request, or null before one.</summary>
    public string? PollingUserAgent { get; private set; }

    /// <summary>The <c>User-Agent</c> of the last WebSocket request, or null before one.</summary>
    public string? WebSocketUserAgent { get; private set; }

    /// <summary>
    /// Forgets every open session and answers each held poll, and every later request of a session
    /// opened before, with the 400 Engine.IO sends for a session it does not know. With
    /// <paramref name="refuseHandshakes"/> it answers a new handshake 400 too, over polling or a
    /// WebSocket, as a site that refuses every request.
    /// </summary>
    public void Restart(bool refuseHandshakes = false)
    {
        _refuseHandshakes = refuseHandshakes;
        Interlocked.Exchange(ref _run, new Run()).Stop();
    }

    /// <summary>
    /// The site between two restarts. A poll reads it once, so one that a restart overtakes is a poll of the
    /// run before, which the restart answers, and never waits on the run after with a session of the one before.
    /// </summary>
    private sealed class Run
    {
        private readonly CancellationTokenSource _stopped = new();

        public ConcurrentDictionary<string, byte> Sessions { get; } = new();

        public CancellationToken Stopped => _stopped.Token;

        public void Stop() => _stopped.Cancel();
    }

    /// <summary>Holds each WebSocket request unanswered until <see cref="ReleaseWebSockets"/>.</summary>
    public void HoldWebSockets() => _webSocketsReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Answers each WebSocket request <see cref="HoldWebSockets"/> held, and every later one at once.</summary>
    public void ReleaseWebSockets() => _webSocketsReleased.TrySetResult();

    private static TaskCompletionSource Released()
    {
        var released = new TaskCompletionSource();
        released.SetResult();
        return released;
    }

    /// <summary>Sends every open WebSocket a Close frame, 1001 Going Away, and keeps its connection open.</summary>
    public Task CloseWebSocketsAsync() => Task.WhenAll(
        _webSockets.Keys.Select(socket => socket.CloseOutputAsync(
            WebSocketCloseStatus.EndpointUnavailable, "Going Away", CancellationToken.None)));

    /// <summary>
    /// Answers each held poll, and every later polling request, 200 with an HTML page at once, as a
    /// parking or maintenance page put in front of the site does.
    /// </summary>
    public void ServeAPage()
    {
        _servingAPage = true;
        Restart();
    }

    /// <summary>Starts the site on a loopback port of its own.</summary>
    public async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var site = builder.Build();
        site.UseWebSockets();
        site.Run(AnswerAsync);
        await site.StartAsync();
        return site;
    }

    private async Task AnswerAsync(HttpContext context)
    {
        Requests.Enqueue($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}");

        if (context.WebSockets.IsWebSocketRequest)
        {
            WebSocketUserAgent = context.Request.Headers.UserAgent;
            Interlocked.Increment(ref _webSocketRequests);
            try
            {
                await _webSocketsReleased.Task.WaitAsync(context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (refuseWebSockets || _refuseHandshakes && !context.Request.Query.ContainsKey("sid"))
            {
                context.Response.StatusCode = RefusesWebSocketsWith;
                return;
            }

            using var open = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, Volatile.Read(ref _run).Stopped);
            var socket = await context.WebSockets.AcceptWebSocketAsync();
            _webSockets[socket] = 0;
            try
            {
                if (!context.Request.Query.ContainsKey("sid"))
                    await SendAsync(socket, OpenPacket(), open.Token);
                await AnswerWebSocketAsync(socket, open.Token);
            }
            finally
            {
                _webSockets.TryRemove(socket, out _);
            }

            if (!context.RequestAborted.IsCancellationRequested)
                context.Abort();
            return;
        }

        PollingUserAgent = context.Request.Headers.UserAgent;
        if (_servingAPage)
        {
            await ServePageAsync(context);
            return;
        }

        var run = Volatile.Read(ref _run);
        context.Response.ContentType = "text/plain; charset=UTF-8";
        if (context.Request.Query["sid"].ToString() is { Length: > 0 } session && !run.Sessions.ContainsKey(session))
        {
            await RefuseAsync(context, "{\"code\":1,\"message\":\"Session ID unknown\"}");
            return;
        }

        if (HttpMethods.IsPost(context.Request.Method))
        {
            using var body = new StreamReader(context.Request.Body);
            if ((await body.ReadToEndAsync()).StartsWith("40", StringComparison.Ordinal))
                ConnectsToAnswer(context).Release();
            await context.Response.WriteAsync("ok");
            return;
        }

        if (!context.Request.Query.ContainsKey("sid"))
        {
            if (_refuseHandshakes)
            {
                await RefuseAsync(context, "{\"code\":3,\"message\":\"Bad request\"}");
                return;
            }

            await context.Response.WriteAsync(OpenPacket());
            return;
        }

        using var held = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, run.Stopped);
        try
        {
            await ConnectsToAnswer(context).WaitAsync(held.Token);
            await context.Response.WriteAsync("40{\"sid\":\"namespace\"}");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && _servingAPage)
        {
            await ServePageAsync(context);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await RefuseAsync(context, "{\"code\":1,\"message\":\"Session ID unknown\"}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The Engine.IO open packet of a new session, which offers the WebSocket upgrade.</summary>
    private string OpenPacket()
    {
        var sid = $"session-{Interlocked.Increment(ref _sessions)}";
        Volatile.Read(ref _run).Sessions[sid] = 0;
        return $"0{{\"sid\":\"{sid}\",\"upgrades\":[\"websocket\"],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}}";
    }

    private static Task RefuseAsync(HttpContext context, string error)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(error);
    }

    private static Task ServePageAsync(HttpContext context)
    {
        context.Response.ContentType = "text/html; charset=UTF-8";
        return context.Response.WriteAsync("<html><body>This domain is parked.</body></html>");
    }

    private SemaphoreSlim ConnectsToAnswer(HttpContext context) =>
        _connectsToAnswer.GetOrAdd(context.Request.Query["sid"].ToString(), _ => new SemaphoreSlim(0));

    private async Task AnswerWebSocketAsync(WebSocket socket, CancellationToken aborted)
    {
        var buffer = new byte[4096];
        try
        {
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var received = await socket.ReceiveAsync(buffer, aborted);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    while (IgnoresClose)
                    {
                        await SendAsync(socket, "2", aborted);
                        await Task.Delay(TimeSpan.FromMilliseconds(100), aborted);
                    }

                    return;
                }

                if (Encoding.UTF8.GetString(buffer, 0, received.Count) is "5" or ['4', '0', ..])
                {
                    if (RefusesConnectWith is { } refusal)
                    {
                        await SendAsync(socket, $"44{{\"message\":\"{refusal}\"}}", aborted);
                        continue;
                    }

                    await SendAsync(socket, "40{\"sid\":\"namespace\"}", aborted);
                    await SendAsync(socket, "42[\"dataUpdate\",{}]", aborted);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }

    private static Task SendAsync(WebSocket socket, string message, CancellationToken aborted) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, aborted);
}
