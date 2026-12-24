using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace Nocturne.Aspire.ServiceDefaults.Tests.Logging;

public class ServiceDefaultsLoggingTests
{
    private const string OtlpEndpoint = "http://127.0.0.1:1";

    private static IHost BuildHost(
        string environment,
        string otlpEndpoint = "",
        Dictionary<string, string?>? settings = null
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = environment }
        );

        var values = new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint,
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }
        builder.Configuration.AddInMemoryCollection(values);

        builder.AddServiceDefaults();
        return builder.Build();
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command")]
    [InlineData("System.Net.Http.HttpClient")]
    [InlineData("Polly")]
    public void QuietCategory_DefaultsToWarning(string category)
    {
        using var host = BuildHost(Environments.Production);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command")]
    [InlineData("System.Net.Http.HttpClient")]
    [InlineData("Polly")]
    public void QuietCategory_IsRaisedByConfigurationOfTheSameCategory(string category)
    {
        using var host = BuildHost(
            Environments.Production,
            settings: new() { [$"Logging:LogLevel:{category}"] = "Debug" }
        );
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        logger.IsEnabled(LogLevel.Debug).Should().BeTrue();
    }

    [Theory]
    [InlineData("Production", OtlpEndpoint)]
    [InlineData("Development", "")]
    [InlineData("Development", OtlpEndpoint)]
    public void OpenTelemetry_IsTheOnlyLoggerProvider(string environment, string otlpEndpoint)
    {
        using var host = BuildHost(environment, otlpEndpoint);

        host.Services.GetServices<ILoggerProvider>()
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<OpenTelemetryLoggerProvider>();
    }

    [Fact]
    public void Production_WithoutOtlp_LogsOnlyThroughTheRedactingConsoleLogger()
    {
        using var host = BuildHost(Environments.Production);

        host.Services.GetServices<ILoggerProvider>()
            .Select(p => p.GetType().Name)
            .Should()
            .BeEquivalentTo("RequestPathRedactingLoggerProvider");
        host.Services.GetServices<ILoggerProvider>().Should().NotContain(p => p is OpenTelemetryLoggerProvider);
    }

    private static string CaptureConsole(
        string environment,
        Action<ILogger> log,
        string otlpEndpoint = "",
        Dictionary<string, string?>? settings = null,
        bool redactSecrets = false,
        Action<IHostApplicationBuilder>? configure = null
    )
    {
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            var builder = Host.CreateApplicationBuilder(
                new HostApplicationBuilderSettings { EnvironmentName = environment }
            );
            var values = new Dictionary<string, string?> { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint };
            foreach (var (key, value) in settings ?? [])
            {
                values[key] = value;
            }

            builder.Configuration.AddInMemoryCollection(values);
            if (redactSecrets)
            {
                builder.Services.AddRequestPathRedactor<SecretPathRedactor>();
            }

            builder.AddServiceDefaults();
            configure?.Invoke(builder);
            using var host = builder.Build();
            log(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Probe"));
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString();
    }

    private sealed class SecretPathRedactor : IRequestPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            const string Prefix = "/secret/";
            if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            {
                redacted = null;
                return false;
            }

            redacted = Prefix + "[redacted]";
            return true;
        }

        public bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted)
        {
            redacted = null;
            return false;
        }
    }

    [Fact]
    public void Production_WithoutOtlp_WritesOneLinePerRecord()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                using var scope = logger.BeginScope("scope-marker-{Id}", 7);
                logger.LogWarning("first {Value}", "alpha");
                logger.LogWarning("second {Value}", "beta");
            }
        );

        var lines = output.Split("\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Should().HaveCount(2);
        lines[0].Should().Contain("Nocturne.Probe").And.Contain("first alpha");
        lines[1].Should().Contain("second beta");
        lines[0].Should().MatchRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z ");
        var stamp = DateTime.Parse(lines[0][..23], null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        stamp.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "the stamp is UTC");
        output.Should().NotContain("scope-marker").And.NotContain("Resource associated");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("json")]
    public void Production_WithoutOtlp_RedactsCredentialPathsInTheMessageAndTheState(string? formatter)
    {
        var settings = formatter is null
            ? null
            : new Dictionary<string, string?> { ["Logging:Console:FormatterName"] = formatter };

        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                logger.LogWarning("Request {Path} failed", "/secret/hunter2");
                logger.LogWarning("Plain {Path} kept", "/api/v4/entries");
            },
            settings: settings,
            redactSecrets: true
        );

        output.Should().NotContain("hunter2");
        output.Should().Contain("/secret/[redacted]").And.Contain("/api/v4/entries");
        if (formatter == "json")
        {
            var records = output
                .Split("\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .ToList();
            records.Should().HaveCount(2);
            records[0].GetProperty("State").GetProperty("Path").GetString().Should().Be("/secret/[redacted]");
            records[1].GetProperty("State").GetProperty("Path").GetString().Should().Be("/api/v4/entries");
            output.Should().NotContain("System.Collections");
            records[0].GetProperty("State").TryGetProperty("Message", out _).Should().BeFalse("the state text is the message");
        }
    }

    private static IEnumerable<KeyValuePair<string, object?>> Enumerated(string path)
    {
        yield return new("Path", path);
    }

    [Fact]
    public void Production_WithoutOtlp_RedactsAStateThatIsOnlyEnumerable()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger => logger.Log(
                LogLevel.Warning,
                0,
                Enumerated("/secret/hunter2"),
                null,
                (_, _) => "Request /secret/hunter2 failed"),
            redactSecrets: true
        );

        output.Should().NotContain("hunter2").And.Contain("/secret/[redacted]");
    }

    private sealed class AttributeCapture : BaseProcessor<LogRecord>
    {
        public List<IReadOnlyList<KeyValuePair<string, object?>>?> Seen { get; } = [];

        public override void OnEnd(LogRecord data) => Seen.Add(data.Attributes?.ToList());
    }

    private sealed class RecordShapeCapture : BaseProcessor<LogRecord>
    {
        public List<(string? Message, List<string> Scopes)> Seen { get; } = [];

        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<string>();
            data.ForEachScope((scope, list) => list.Add(scope.Scope?.ToString() ?? ""), scopes);
            Seen.Add((data.FormattedMessage, scopes));
        }
    }

    [Theory]
    [InlineData("Production", OtlpEndpoint)]
    [InlineData("Development", "")]
    public void OpenTelemetryRecords_CarryTheFormattedMessageAndTheScopes(string environment, string otlpEndpoint)
    {
        var capture = new RecordShapeCapture();

        CaptureConsole(
            environment,
            logger =>
            {
                using var scope = logger.BeginScope("scope-marker-{Id}", 7);
                logger.LogWarning("first {Value}", "alpha");
            },
            otlpEndpoint: otlpEndpoint,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        var record = capture.Seen.Should().ContainSingle().Subject;
        record.Message.Should().Be("first alpha");
        record.Scopes.Should().ContainSingle().Which.Should().Be("scope-marker-7");
    }

    [Theory]
    [InlineData("Production", OtlpEndpoint)]
    [InlineData("Development", "")]
    public void LogProcessor_RedactsTheAttributesOfARecordWithACredentialAndKeepsTheRest(
        string environment,
        string otlpEndpoint
    )
    {
        var capture = new AttributeCapture();

        CaptureConsole(
            environment,
            logger =>
            {
                logger.LogWarning("Plain {Path} kept", "/api/v4/entries");
                logger.LogWarning("Request {Path} failed", "/secret/hunter2");
            },
            otlpEndpoint: otlpEndpoint,
            redactSecrets: true,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        capture.Seen.Should().HaveCount(2);
        capture.Seen[0].Should().NotBeNull();
        capture.Seen[0]!.Should().Contain(new KeyValuePair<string, object?>("Path", "/api/v4/entries"));
        capture.Seen[1]!.Should().Contain(new KeyValuePair<string, object?>("Path", "/secret/[redacted]"));
    }

    [Fact]
    public void Production_WithoutOtlp_RedactsAScopeTheJsonFormatterWrites()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                using var scope = logger.BeginScope("Scope {Path}", "/secret/hunter2");
                logger.LogWarning("Inside");
            },
            settings: new()
            {
                ["Logging:Console:FormatterName"] = "json",
                ["Logging:Console:FormatterOptions:IncludeScopes"] = "true",
            },
            redactSecrets: true
        );

        output.Should().NotContain("hunter2");
        var scopes = JsonDocument.Parse(output.Trim()).RootElement.GetProperty("Scopes");
        scopes[0].GetProperty("Message").GetString().Should().Be("Scope /secret/[redacted]");
    }

    [Fact]
    public void Production_WithoutOtlp_RedactsAScopeThatIsOnlyEnumerable()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                using var scope = logger.BeginScope(new Dictionary<string, object?> { ["Path"] = "/secret/hunter2" });
                logger.LogWarning("Inside");
            },
            settings: new()
            {
                ["Logging:Console:FormatterName"] = "json",
                ["Logging:Console:FormatterOptions:IncludeScopes"] = "true",
            },
            redactSecrets: true
        );

        output.Should().NotContain("hunter2").And.Contain("/secret/[redacted]");
    }

    [Fact]
    public void Production_WithoutOtlp_FormatsAPlainRecordOnlyOnce()
    {
        var formatted = 0;

        var output = CaptureConsole(
            Environments.Production,
            logger => logger.Log(
                LogLevel.Warning,
                0,
                new List<KeyValuePair<string, object?>> { new("Path", "/api/v4/entries") },
                null,
                (_, _) =>
                {
                    formatted++;
                    return "Plain /api/v4/entries kept";
                }),
            redactSecrets: true
        );

        output.Should().Contain("Plain /api/v4/entries kept");
        formatted.Should().Be(1, "the console formatter formats once, with none for redaction and no OpenTelemetry record");
    }

    private sealed class PlainState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public KeyValuePair<string, object?> this[int index] => new("Path", "/api/v4/entries");

        public int Count => 1;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => "original-state-text";
    }

    [Fact]
    public void Production_WithoutOtlp_PassesARecordWithoutACredentialOnUntouched()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger => logger.Log(LogLevel.Warning, 0, new PlainState(), null, (_, _) => "Plain record"),
            settings: new() { ["Logging:Console:FormatterName"] = "json" },
            redactSecrets: true
        );

        JsonDocument.Parse(output.Trim()).RootElement.GetProperty("State").GetProperty("Message").GetString()
            .Should().Be("original-state-text", "a record that needs no redaction keeps its own state");
    }

    [Fact]
    public void Production_WithoutOtlp_LeavesTheRecordsOfAnUnredactedServiceAlone()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger => logger.LogWarning("Request {Path} failed", "/secret/hunter2")
        );

        output.Should().Contain("/secret/hunter2");
    }

    [Theory]
    [InlineData("Production", "", true)]
    [InlineData("Development", "", true)]
    [InlineData("Development", OtlpEndpoint, true)]
    [InlineData("Production", OtlpEndpoint, false)]
    public void Console_IsWrittenUnlessOtlpIsConfiguredOutsideDevelopment(
        string environment,
        string otlpEndpoint,
        bool expectConsole
    )
    {
        var marker = $"console-probe-{Guid.NewGuid():N}";
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            using (var host = BuildHost(environment, otlpEndpoint))
            {
                host.Services.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Nocturne.Probe")
                    .LogWarning("{Marker}", marker);
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        captured.ToString().Contains(marker).Should().Be(expectConsole);
    }
}
