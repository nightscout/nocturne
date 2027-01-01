using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>A write that reached a <see cref="RecordingNightscout"/>.</summary>
public sealed record RecordedUpstreamWrite(string Method, string PathAndQuery, string Body);

/// <summary>
/// A Nightscout as Nocturne reaches it: every request is passed on to the real one, and every write is
/// kept, so a test can say what Nocturne sent and refuse some of it.
/// </summary>
public sealed class RecordingNightscout : IAsyncDisposable
{
    private static readonly string[] ForwardedHeaders = ["api-secret", "Accept", "Authorization"];

    private readonly WebApplication _app;
    private readonly HttpClient _target;
    private readonly ConcurrentQueue<RecordedUpstreamWrite> _writes = new();

    private RecordingNightscout(WebApplication app, HttpClient target)
    {
        _app = app;
        _target = target;
    }

    public string Url => _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    public IReadOnlyList<RecordedUpstreamWrite> Writes => [.. _writes];

    /// <summary>The writes answered with 500 in place of being passed on. They are kept in no list.</summary>
    public Func<RecordedUpstreamWrite, bool>? Refuses { get; set; }

    /// <summary>Runs as each write arrives, before it is passed on: what happens while Nocturne waits on a send.</summary>
    public Func<RecordedUpstreamWrite, Task>? WhileWriting { get; set; }

    public static async Task<RecordingNightscout> StartAsync(string target)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var recording = new RecordingNightscout(app, new HttpClient { BaseAddress = new Uri(target) });
        app.Run(recording.ForwardAsync);
        await app.StartAsync();
        return recording;
    }

    private async Task ForwardAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        var path = $"{context.Request.Path}{context.Request.QueryString}";
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            var write = new RecordedUpstreamWrite(context.Request.Method, path, body);
            if (Refuses?.Invoke(write) == true)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            _writes.Enqueue(write);
            if (WhileWriting is { } during)
            {
                // What it asks of the API cannot wait for the send that waits for it.
                UpstreamSendsHandler.TakeAnswersAsTheyCome();
                await during(write);
            }
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), path);
        foreach (var header in ForwardedHeaders.Where(context.Request.Headers.ContainsKey))
            request.Headers.TryAddWithoutValidation(header, (string?)context.Request.Headers[header]);
        if (body.Length > 0)
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var response = await _target.SendAsync(request, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        await context.Response.WriteAsync(await response.Content.ReadAsStringAsync(context.RequestAborted));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _target.Dispose();
    }
}
