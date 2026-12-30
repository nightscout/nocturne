using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
        string[] secrets = [token, CallerKey, wrongKey, shortKey, key, .. new[] { CallerKey, wrongKey }.Select(Digest), "content-changed"];
        foreach (var text in answers.Concat(_spans.Seen).Concat(_measurements).Concat(Logs.Logger.Text))
            secrets.Where(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty("of {0}", text);

        async Task SendAsync(HttpContent content)
        {
            using var response = await service.PostAsync(PushRoutes.Push, content);
            answers.Add($"{response} {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task A_push_token_in_a_wrong_address_is_in_no_span_and_no_line_of_the_log()
    {
        var console = new ConsoleLines();
        var service = await StartAsync(replace: services =>
        {
            Watch(services);
            services.AddSingleton<ConsoleFormatter>(console);
            services.Configure<ConsoleLoggerOptions>(options => options.FormatterName = console.Name);
        });
        var token = Widget().Token;

        await service.PostAsJsonAsync($"/push/{token}", Widget());
        await service.PostAsJsonAsync($"/push?token={token}", Widget());

        await Eventually.UntilAsync("both spans", () => _spans.Seen.Count(span => span.Contains("url.path=")) >= 2);
        _spans.Seen.Should().Contain(span => span.Contains("url.path=/push/{hidden}"));
        console.Seen.Should().Contain(line => line.Contains("/push/{hidden}"), "every level is written");
        console.Seen.Should().Contain(
            line => line.Contains($"//{service.BaseAddress!.Authority}"), "the log says where the service listens");
        _spans.Seen.Concat(console.Seen).Should().NotContain(text => text.Contains(token));
    }

    private void Watch(IServiceCollection services)
    {
        services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(_spans));
        services.Configure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Trace;
        });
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
