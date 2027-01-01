using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Nocturne.Services.Push.Tests;

/// <summary>
/// No push token, push body, caller key or Apple key gets into a log line of any level, an exported span, a
/// measurement or the text of an answer, whatever becomes of the request.
/// </summary>
[Trait("Category", "Unit")]
public class PushTelemetryTests : PushServiceTest
{
    private readonly SpanText _spans = new();
    private readonly ConsoleLines _console = new();
    private readonly ConcurrentQueue<string> _measurements = new();

    [Fact]
    public async Task No_secret_gets_into_telemetry_or_an_answer()
    {
        using var meters = Measure();
        var wrongKey = NewKey();
        var shortKey = "short-" + NewKey()[..12];
        var service = await StartAsync(
            Settings(("Push:Callers:relay:Keys:0", shortKey), ("Push:Limits:AtOnce", "1")), Watch);
        var token = Widget().Token;
        var request = Widget() with { Token = token };
        var answers = new List<string>();

        foreach (var answer in new[] { AppleAnswer.Accepted, AppleAnswer.Refusal(410, "Unregistered", Start), AppleAnswer.Refusal(403, "InvalidProviderToken") })
        {
            Apple.Answer = _ => Task.FromResult<AppleAnswer?>(answer);
            await SendAsync(JsonContent.Create(request));
        }

        var held = new TaskCompletionSource<AppleAnswer?>();
        Apple.Answer = _ => held.Task;
        var first = SendAsync(JsonContent.Create(request));
        await Eventually.UntilAsync("the push that holds the room", () => Apple.Received.Count == 4);
        await SendAsync(JsonContent.Create(request));
        held.SetResult(null);
        await first;

        // The digits of these are in no time, id or duration of a log line.
        var activity = request with
        {
            Kind = PushKinds.LiveActivity,
            CollapseId = null,
            LiveActivity = new LiveActivityPush
            {
                Event = LiveActivityEvents.Update,
                StaleAtMills = 1_987_654_321_987,
                Reading = new PushedReading { Value = 9876.54321, Unit = "mg/dL", Range = "UrgentHigh", Arrow = "TripleUp", Mills = 1_987_654_123_987 },
            },
        };
        foreach (var answer in new[] { AppleAnswer.Accepted, AppleAnswer.Refusal(400, "BadTopic") })
        {
            Apple.Answer = _ => Task.FromResult<AppleAnswer?>(answer);
            await SendAsync(JsonContent.Create(activity));
        }

        await SendAsync(JsonContent.Create(activity with { AppId = token }));
        await SendAsync(JsonContent.Create(activity with { CollapseId = "9876.54321" }));
        Apple.Answer = null;

        await SendAsync(new StringContent(token));
        await SendAsync(JsonContent.Create(new JsonObject { ["kind"] = "widget", [token] = token }));
        await SendAsync(JsonContent.Create(new JsonObject { ["kind"] = token, ["token"] = token }));
        await SendAsync(JsonContent.Create(request with { AppId = token }));
        await SendAsync(JsonContent.Create(request with { Environment = token }));
        await SendAsync(JsonContent.Create(request with { Token = token + "x" }));
        await SendAsync(JsonContent.Create(request with { CollapseId = token + " x" }));
        await SendAsync(new StringContent(string.Concat(Enumerable.Repeat(token, 200))));
        service.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongKey);
        await SendAsync(JsonContent.Create(request));

        await Eventually.UntilAsync(
            "the span of the last request", () => _spans.Seen.Any(span => span.Contains("http.response.status_code=401")));
        _spans.Seen.Should().Contain(span => span.Contains("url.path=/push"));
        _spans.Seen.Should().Contain(span => span.Contains("url.full=https://api.push.apple.com/"));
        _measurements.Should().Contain(line => line.StartsWith("http.server.request.duration"));
        Logs.Logger.Text.Should().Contain(line => line.Contains("InvalidProviderToken"));
        Logs.Logger.Text.Should().Contain(line => line.Contains("Request starting"), "every level is watched");
        var key = ApplePem.Split('\n')[1];
        string[] secrets = [token, CallerKey, wrongKey, shortKey, key, .. new[] { CallerKey, wrongKey }.Select(Digest), "content-changed", "9876.54321", "19876541", "UrgentHigh", "TripleUp", "content-state"];
        foreach (var text in answers.Concat(_spans.Seen).Concat(_measurements).Concat(_console.Seen).Concat(Logs.Logger.Text))
            secrets.Where(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty("of {0}", text);

        async Task SendAsync(HttpContent content)
        {
            using var response = await service.PostAsync(PushRoutes.Push, content);
            answers.Add($"{response} {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task A_push_token_or_a_key_in_a_wrong_address_is_in_no_span_and_no_line_of_the_log()
    {
        const string Base64Key = "q83vEjRWeJCrze8/NFZ4kKvN7xI0VniQ/83vEjRWeJA=";
        var service = await StartAsync(replace: Watch);
        var token = Widget().Token;

        await service.PostAsJsonAsync($"/push/{token}", Widget());
        await service.PostAsJsonAsync($"/push?token={token}", Widget());
        await service.PostAsJsonAsync($"/push/{Base64Key}", Widget());

        await Eventually.UntilAsync("the three spans", () => _spans.Seen.Count(span => span.Contains("url.path=")) >= 3);
        _spans.Seen.Should().Contain(span => span.Contains("url.path=/{hidden}"));
        _console.Seen.Should().Contain(line => line.Contains("/{hidden}"), "every level is written");
        _console.Seen.Should().Contain(
            line => line.Contains($"//{service.BaseAddress!.Authority}"), "the log says where the service listens");
        string[] parts = [token, .. Base64Key.Split('/')];
        foreach (var text in _spans.Seen.Concat(_console.Seen))
            parts.Where(part => text.Contains(part)).Should().BeEmpty("of {0}", text);
    }

    [Fact]
    public async Task A_key_in_a_header_that_cannot_be_read_is_in_no_line_of_the_log_whatever_the_settings()
    {
        const string BadRequests = "Microsoft.AspNetCore.Server.Kestrel.BadRequests";
        var service = await StartAsync(replace: services =>
        {
            Watch(services);
            foreach (var provider in new[] { null, "Console" })
            {
                services.Configure<LoggerFilterOptions>(options =>
                    options.Rules.Add(new LoggerFilterRule(provider, BadRequests, LogLevel.Trace, null)));
            }
        });

        using var socket = new TcpClient();
        await socket.ConnectAsync(service.BaseAddress!.Host, service.BaseAddress.Port);
        await using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /push HTTP/1.1\r\nHost: push\r\nAuthorization : Bearer {CallerKey}\r\n\r\n"));
        var answer = await new StreamReader(stream).ReadToEndAsync().WaitAsync(Eventually.DefaultPatience);

        answer.Should().StartWith("HTTP/1.1 400").And.NotContain(CallerKey);
        _console.Seen.Should().NotBeEmpty();
        _console.Seen.Concat(_spans.Seen).Concat(Logs.Logger.Text).Should().NotContain(text => text.Contains(CallerKey));
    }

    private void Watch(IServiceCollection services)
    {
        services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(_spans));
        services.Configure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Trace;
        });
        services.AddSingleton<ConsoleFormatter>(_console);
        services.Configure<ConsoleLoggerOptions>(options => options.FormatterName = _console.Name);
    }

    private MeterListener Measure()
    {
        var listener = new MeterListener { InstrumentPublished = (instrument, self) => self.EnableMeasurementEvents(instrument) };
        listener.SetMeasurementEventCallback<double>(Measured);
        listener.SetMeasurementEventCallback<long>(Measured);
        listener.SetMeasurementEventCallback<int>(Measured);
        listener.Start();
        return listener;
    }

    private void Measured<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        _measurements.Enqueue($"{instrument.Name} {string.Join(' ', tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))}");

    private static string Digest(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed class SpanText : BaseProcessor<Activity>
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public override void OnEnd(Activity span) => Seen.Enqueue(string.Join('\n',
        [
            span.DisplayName,
            span.StatusDescription,
            .. span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"),
            .. span.Events.SelectMany(e => e.Tags.Select(tag => $"{e.Name} {tag.Key}={tag.Value}")),
        ]));
    }

    /// <summary>What the console gets, which is what the operator reads.</summary>
    private sealed class ConsoleLines() : ConsoleFormatter("lines")
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public override void Write<TState>(in LogEntry<TState> entry, IExternalScopeProvider? scopes, TextWriter console)
        {
            var text = $"{entry.State} {entry.Formatter(entry.State, entry.Exception)} {entry.Exception}";
            scopes?.ForEachScope((scope, _) => text += $" {scope}", 0);
            Seen.Enqueue(text);
        }
    }
}
