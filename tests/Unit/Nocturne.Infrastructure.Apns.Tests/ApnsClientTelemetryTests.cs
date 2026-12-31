using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

/// <summary>
/// With telemetry set up as the running services set it up, no push token, private key or signed token gets into a
/// log line, an exported span, a measurement, a runtime event or a text that a caller could log.
/// </summary>
[Trait("Category", "Unit")]
[Collection(TracesTheProcess)]
public class ApnsClientTelemetryTests : AppleTest
{
    /// <summary>Tracing is set up for the whole process, and adds a header to the requests of every test.</summary>
    [CollectionDefinition(TracesTheProcess, DisableParallelization = true)]
    public class TracesTheProcessCollection;

    private const string TracesTheProcess = "Traces the process";
    private const string Hidden = "https://api.push.apple.com/3/device/hidden";

    [Fact]
    public async Task No_secret_gets_into_telemetry_whatever_becomes_of_the_push()
    {
        await using var watch = await Watch.StartAsync();
        var seen = new List<string>();
        var push = Push();

        foreach (var answer in new[] { AppleAnswer.Accepted, AppleAnswer.Refusal(410, "Unregistered", Start), AppleAnswer.BrokenOff(500) })
        {
            Apple.Answer = _ => Task.FromResult<AppleAnswer?>(answer);
            seen.Add((await SendAsync(push)).ToString());
        }

        Apple.Answer = _ => AppleAnswer.Silence;
        var unanswered = SendAsync(push);
        await TriesAsync(4);
        await ReceivedAsync(4);
        Clock.Advance(ApnsClient.AttemptTimeout);
        await TriesAsync(5);
        await ReceivedAsync(5);
        Clock.Advance(ApnsClient.AttemptTimeout);
        seen.Add((await unanswered).ToString());

        using var caller = new CancellationTokenSource();
        var stopped = Client.SendAsync(push, caller.Token);
        await ReceivedAsync(6);
        await caller.CancelAsync();
        seen.Add((await stopped.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>()).Which.ToString());

        seen.AddRange([push.ToString(), push.Key.ToString(), $"{push with { Environment = "?" }}"]);

        watch.Spans.Should().Contain(span => span.Contains(Hidden), "the spans of these pushes are there to look at");
        watch.Events.Should().Contain(line => line.Contains("/3/device/hidden"), "the runtime reports each request");
        watch.Measurements.Should().Contain(line => line.Contains("api.push.apple.com"));
        watch.Logs.Logger.Text.Should().Contain("the log works");
        var secrets = Secrets(push);
        foreach (var text in seen.Concat(watch.Spans).Concat(watch.Events).Concat(watch.Measurements).Concat(watch.Logs.Logger.Text))
            secrets.Where(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty("of {0}", text);
    }

    [Fact]
    public async Task The_result_of_a_key_that_cannot_be_read_has_nothing_of_the_key_in_it()
    {
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var pem = curve.ExportPkcs8PrivateKeyPem();
        var push = Push(new ApnsKey(Team, KeyId, Encoding.ASCII.GetBytes(pem)));

        var result = await SendAsync(push);

        result.Outcome.Should().Be(ApnsOutcome.UnreadableKey);
        pem.Split('\n').Where(line => result.ToString().Contains(line)).Should().BeEmpty();
        result.ToString().Should().NotContain(push.Token);
    }

    private List<string> Secrets(ApnsPush push)
    {
        var key = push.Key.PrivateKey.Span;
        var signed = Jwt(Apple.Received[0]);
        return
        [
            push.Token,
            Convert.ToBase64String(key),
            Convert.ToHexString(key),
            Convert.ToHexString(SHA256.HashData(key)),
            signed,
            .. signed.Split('.'),
        ];
    }

    /// <summary>Everything that telemetry gets while it is open, as text.</summary>
    private sealed class Watch : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly MeterListener _meters = new();
        private readonly RuntimeEvents _events = new();
        private readonly SpanText _spans = new();

        private Watch()
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            builder.AddServiceDefaults();
            builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs);
            builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(_spans));
            _host = builder.Build();
            _meters.InstrumentPublished = (instrument, listener) => listener.EnableMeasurementEvents(instrument);
            _meters.SetMeasurementEventCallback<double>(Measured);
            _meters.SetMeasurementEventCallback<long>(Measured);
            _meters.SetMeasurementEventCallback<int>(Measured);
        }

        public ListLoggerProvider Logs { get; } = new();
        public ConcurrentQueue<string> Measurements { get; } = new();
        public ConcurrentQueue<string> Spans => _spans.Seen;
        public ConcurrentQueue<string> Events => _events.Seen;

        public static async Task<Watch> StartAsync()
        {
            var watch = new Watch();
            await watch._host.StartAsync();
            watch._meters.Start();
            watch._host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("test").LogTrace("the log works");
            return watch;
        }

        public async ValueTask DisposeAsync()
        {
            _events.Dispose();
            _meters.Dispose();
            await _host.StopAsync();
            _host.Dispose();
        }

        private void Measured<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
            Measurements.Enqueue($"{instrument.Name} {string.Join(' ', tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))}");
    }

    private sealed class SpanText : BaseProcessor<Activity>
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public override void OnEnd(Activity span)
        {
            // The fake server runs in this process, so its own spans, of what Apple receives, come here too.
            if (span.Kind == ActivityKind.Server)
                return;
            Seen.Enqueue(string.Join('\n',
            [
                span.DisplayName,
                span.StatusDescription,
                .. span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"),
                .. span.Events.SelectMany(e => e.Tags.Select(tag => $"{e.Name} {tag.Key}={tag.Value}")),
            ]));
        }
    }

    /// <summary>The events that the runtime offers to tools for each request. Its internal debug sources are not among them.</summary>
    private sealed class RuntimeEvents : EventListener
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name.StartsWith("System.Net.", StringComparison.Ordinal))
                EnableEvents(source, EventLevel.Verbose, EventKeywords.All);
        }

        // The base constructor enables sources, so an event can come before the queue is there.
        protected override void OnEventWritten(EventWrittenEventArgs e) =>
            Seen?.Enqueue($"{e.EventName} {string.Join(' ', e.Payload ?? new([]))}");
    }
}
