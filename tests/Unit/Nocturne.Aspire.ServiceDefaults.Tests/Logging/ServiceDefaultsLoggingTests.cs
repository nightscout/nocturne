using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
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

            redacted = Prefix + "{redacted}";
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
        output.Should().Contain("/secret/{redacted}").And.Contain("/api/v4/entries");
        if (formatter == "json")
        {
            var records = output
                .Split("\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonDocument.Parse(line).RootElement)
                .ToList();
            records.Should().HaveCount(2);
            records[0].GetProperty("State").GetProperty("Path").GetString().Should().Be("/secret/{redacted}");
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

        output.Should().NotContain("hunter2").And.Contain("/secret/{redacted}");
    }

    private sealed class AttributeCapture : BaseProcessor<LogRecord>
    {
        public List<IReadOnlyList<KeyValuePair<string, object?>>?> Seen { get; } = [];

        public List<string?> Bodies { get; } = [];

        public List<(string? Message, Exception? Exception)> Records { get; } = [];

        public override void OnEnd(LogRecord data)
        {
            Seen.Add(data.Attributes?.ToList());
            Bodies.Add(data.Body);
            Records.Add((data.FormattedMessage, data.Exception));
        }
    }

    private static Exception Thrown(string message, string innerMessage)
    {
        try
        {
            try
            {
                throw new ArgumentException(innerMessage);
            }
            catch (ArgumentException inner)
            {
                throw new InvalidOperationException(message, inner);
            }
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    /// <summary>Where the credential stands: in the exception's own message or in its inner one's.</summary>
    public static TheoryData<string, string> ExceptionMessages => new()
    {
        { "Invalid request target: '/secret/hunter2'.", "plain" },
        { "plain", "GET https://api.example/secret/hunter2 failed" },
    };

    [Theory]
    [MemberData(nameof(ExceptionMessages))]
    public void Production_WithoutOtlp_RedactsAnExceptionOfARecordWithNoCredential(string message, string innerMessage)
    {
        foreach (var formatter in new[] { "simple", "json" })
        {
            var output = CaptureConsole(
                Environments.Production,
                logger => logger.LogError(Thrown(message, innerMessage), "Failed {Attempt}", 3),
                settings: new() { ["Logging:Console:FormatterName"] = formatter },
                redactSecrets: true
            );

            output.Should().NotContain("hunter2");
            output.Should().Contain("Failed 3")
                .And.Contain("/secret/{redacted}")
                .And.Contain("System.InvalidOperationException")
                .And.Contain("System.ArgumentException")
                .And.Contain($"{nameof(ServiceDefaultsLoggingTests)}.{nameof(Thrown)}");
        }
    }

    [Theory]
    [MemberData(nameof(ExceptionMessages))]
    public void LogProcessor_RedactsAnExceptionOfARecordWithNoCredential(string message, string innerMessage)
    {
        foreach (var (environment, otlpEndpoint) in new[] { ("Production", OtlpEndpoint), ("Development", "") })
        {
            var capture = new AttributeCapture();

            var output = CaptureConsole(
                environment,
                logger => logger.LogError(Thrown(message, innerMessage), "Failed {Attempt}", 3),
                otlpEndpoint: otlpEndpoint,
                redactSecrets: true,
                configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
            );

            capture.Records.Should().ContainSingle().Which.Should().Be(("Failed 3", (Exception?)null));
            var attributes = capture.Seen.Single()!.ToDictionary(a => a.Key, a => a.Value?.ToString());
            attributes["Attempt"].Should().Be("3");
            attributes["exception.message"].Should().Be(message.Replace("hunter2", "{redacted}"));
            attributes["exception.stacktrace"].Should()
                .Contain("/secret/{redacted}")
                .And.Contain("System.InvalidOperationException")
                .And.Contain("System.ArgumentException")
                .And.Contain($"{nameof(ServiceDefaultsLoggingTests)}.{nameof(Thrown)}");
            attributes.Values.Should().NotContain(value => value!.Contains("hunter2"));
            output.Should().NotContain("hunter2");
        }
    }

    [Fact]
    public void LogProcessor_KeepsAnExceptionThatQuotesNoCredential()
    {
        var capture = new AttributeCapture();
        var exception = Thrown("GET /api/v4/entries?count=1 failed", "plain");

        CaptureConsole(
            Environments.Production,
            logger => logger.LogError(exception, "Failed"),
            otlpEndpoint: OtlpEndpoint,
            redactSecrets: true,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        capture.Records.Should().ContainSingle().Which.Exception.Should().BeSameAs(exception);
    }

    /// <summary>
    /// A redacted exception reaches the collector under the attributes the exporter writes for any
    /// other exception, read from the request the real exporter sends.
    /// </summary>
    [Theory]
    [InlineData("/api/v4/entries")]
    [InlineData("/secret/hunter2")]
    public async Task Otlp_SendsTheTypeMessageAndStackOfAnException(string path)
    {
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var received = ReceiveLogsAsync(listener);

        CaptureConsole(
            Environments.Production,
            logger => logger.LogError(Thrown($"GET {path} failed", "plain"), "Failed"),
            otlpEndpoint: $"http://127.0.0.1:{port}",
            settings: new() { ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf" },
            redactSecrets: true
        );

        var body = await received.WaitAsync(TimeSpan.FromSeconds(30));
        var shown = path.Replace("hunter2", "{redacted}");
        body.Should().NotContain("hunter2");
        body.Should().MatchRegex(@"(?s)exception\.type.{1,6}InvalidOperationException");
        body.Should().MatchRegex(@"(?s)exception\.message.{1,6}GET " + System.Text.RegularExpressions.Regex.Escape(shown));
        body.Should().MatchRegex(@"(?s)exception\.stacktrace.{1,8}System\.InvalidOperationException: GET ");
        System.Text.RegularExpressions.Regex.Count(body, "exception\\.type").Should().Be(1);
    }

    private static int FreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static async Task<string> ReceiveLogsAsync(HttpListener listener)
    {
        while (true)
        {
            var context = await listener.GetContextAsync();
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body);
            context.Response.Close();
            if (context.Request.Url!.AbsolutePath == "/v1/logs")
            {
                return Encoding.Latin1.GetString(body.ToArray());
            }
        }
    }

    private static void LogExceptionTextOutsideTheException(ILogger logger)
    {
        var exception = Thrown("GET /secret/hunter2 failed", "plain");
        logger.LogError("First: {Error}", exception.Message);
        logger.LogError("Second: {Error}", exception);
        logger.Log(LogLevel.Error, 0, "third", exception, (state, e) => $"{state}: {e!.Message}");
        logger.Log(LogLevel.Error, 0, "fourth /secret/hunter2", null, (state, _) => state);
        logger.LogError("Fifth: {Paths}", (object)new[] { "/plain", "/secret/hunter2" });
    }

    [Fact]
    public void Production_WithoutOtlp_AcceptsAFormatterThatReturnsNull()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                logger.Log(LogLevel.Error, 0, "state", null, (_, _) => null!);
                logger.Log(LogLevel.Error, 0, "state", Thrown("GET /secret/hunter2 failed", "plain"), (_, _) => null!);
            },
            redactSecrets: true
        );

        output.Should().Contain("GET /secret/{redacted} failed").And.NotContain("hunter2");
    }

    [Fact]
    public void Production_WithoutOtlp_KeepsNoRawTextInTheStateTheJsonFormatterWrites()
    {
        var output = CaptureConsole(
            Environments.Production,
            logger =>
            {
                LogExceptionTextOutsideTheException(logger);
                logger.Log(LogLevel.Error, 0, "sixth /secret/hunter2", Thrown("GET /secret/hunter2", "plain"), (state, _) => state);
            },
            settings: new() { ["Logging:Console:FormatterName"] = "json" },
            redactSecrets: true
        );

        output.Should().NotContain("hunter2").And.Contain("sixth /secret/{redacted}");
    }

    [Fact]
    public void Production_WithoutOtlp_RedactsExceptionTextInTheMessageOrAnAttribute()
    {
        var output = CaptureConsole(Environments.Production, LogExceptionTextOutsideTheException, redactSecrets: true);

        output.Should().NotContain("hunter2");
        output.Should().Contain("First: GET /secret/{redacted} failed")
            .And.Contain("Second: System.InvalidOperationException: GET /secret/{redacted} failed")
            .And.Contain("third: GET /secret/{redacted} failed")
            .And.Contain("fourth /secret/{redacted}")
            .And.Contain("Fifth: /plain, /secret/{redacted}");
    }

    [Fact]
    public void LogProcessor_RedactsExceptionTextInTheMessageOrAnAttribute()
    {
        var capture = new AttributeCapture();

        CaptureConsole(
            Environments.Production,
            LogExceptionTextOutsideTheException,
            otlpEndpoint: OtlpEndpoint,
            redactSecrets: true,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        capture.Records.Select(r => r.Message).Should().SatisfyRespectively(
            first => first.Should().Be("First: GET /secret/{redacted} failed"),
            second => second.Should().StartWith("Second: System.InvalidOperationException: GET /secret/{redacted} failed"),
            third => third.Should().Be("third: GET /secret/{redacted} failed"),
            fourth => fourth.Should().Be("fourth /secret/{redacted}"),
            fifth => fifth.Should().Be("Fifth: /plain, /secret/{redacted}"));
        capture.Bodies.Should().HaveCount(5).And.NotContain(body => body!.Contains("hunter2"));
        capture.Seen.SelectMany(a => a ?? []).Should().NotContain(a => JsonSerializer.Serialize(a.Value).Contains("hunter2"));
    }

    private sealed class RecordShapeCapture : BaseProcessor<LogRecord>
    {
        public List<(string? Message, List<string> Scopes)> Seen { get; } = [];

        public List<object?> Scopes { get; } = [];

        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<string>();
            data.ForEachScope((scope, list) => list.Add(scope.Scope?.ToString() ?? ""), scopes);
            data.ForEachScope((scope, list) => list.Add(scope.Scope), Scopes);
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
        capture.Seen[1]!.Should().Contain(new KeyValuePair<string, object?>("Path", "/secret/{redacted}"));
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
        scopes[0].GetProperty("Message").GetString().Should().Be("Scope /secret/{redacted}");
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

        output.Should().NotContain("hunter2").And.Contain("/secret/{redacted}");
    }

    [Theory]
    [InlineData("Production", "")]
    [InlineData("Production", OtlpEndpoint)]
    [InlineData("Development", "")]
    public void AScopeThatIsOneValue_IsRedacted(string environment, string otlpEndpoint)
    {
        object[] states =
        [
            "Reading /secret/hunter2 now",
            new Uri("https://api.example/secret/hunter2"),
            new[] { "/plain", "/secret/hunter2" },
        ];
        var capture = new RecordShapeCapture();
        var otlp = environment == "Development" || otlpEndpoint.Length > 0;

        var output = CaptureConsole(
            environment,
            logger =>
            {
                foreach (var state in states)
                {
                    using var scope = logger.BeginScope(state);
                    logger.LogWarning("Inside");
                }

                using var plain = logger.BeginScope<object>("Reading /plain now");
                logger.LogWarning("Inside");
            },
            otlpEndpoint: otlpEndpoint,
            settings: new()
            {
                ["Logging:Console:FormatterName"] = "json",
                ["Logging:Console:FormatterOptions:IncludeScopes"] = "true",
            },
            redactSecrets: true,
            configure: b =>
            {
                if (otlp)
                {
                    b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture));
                }
            }
        );

        output.Should().NotContain("hunter2");
        if (otlp)
        {
            capture.Scopes.Should().BeEquivalentTo<object>(
                [
                    "Reading /secret/{redacted} now",
                    "https://api.example/secret/{redacted}",
                    new[] { "/plain", "/secret/{redacted}" },
                    "Reading /plain now",
                ],
                options => options.WithStrictOrdering().RespectingRuntimeTypes());
        }
        else
        {
            output.Should().Contain("Reading /secret/{redacted} now")
                .And.Contain("https://api.example/secret/{redacted}")
                .And.Contain("Reading /plain now");
        }
    }

    public static TheoryData<string, object, string?[]?> Collections => new()
    {
        { "Uri[]", new[] { new Uri("https://api.example/plain"), new Uri("https://api.example/secret/hunter2") }, ["https://api.example/plain", "https://api.example/secret/{redacted}"] },
        { "List<Uri>", new List<Uri> { new("https://api.example/secret/hunter2") }, ["https://api.example/secret/{redacted}"] },
        { "object[]", new object?[] { 1.5, null, "/secret/hunter2" }, ["1.5", null, "/secret/{redacted}"] },
        { "PathString[]", new Microsoft.AspNetCore.Http.PathString[] { new("/secret/hunter2") }, ["/secret/{redacted}"] },
        { "HashSet<string>", new HashSet<string> { "/secret/hunter2" }, ["/secret/{redacted}"] },
        { "nothing to redact", new object[] { 1, "/plain" }, null },
    };

    [Theory]
    [MemberData(nameof(Collections))]
    public void LogProcessor_RedactsTheItemsOfAnyCollection(string shape, object items, string?[]? expected)
    {
        var capture = new AttributeCapture();

        CaptureConsole(
            Environments.Production,
            logger => logger.LogWarning("Items {Items}", items),
            otlpEndpoint: OtlpEndpoint,
            redactSecrets: true,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        var value = capture.Seen.Should().ContainSingle(shape).Subject!.Single(a => a.Key == "Items").Value;
        if (expected is null)
        {
            value.Should().BeSameAs(items);
        }
        else
        {
            value.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        }

        capture.Records.Single().Message.Should().NotContain("hunter2");
    }

    [Fact]
    public void LogProcessor_DoesNotFollowACollectionThatHoldsItself()
    {
        var items = new object[2];
        items[0] = items;
        items[1] = "/secret/hunter2";
        var capture = new AttributeCapture();

        CaptureConsole(
            Environments.Production,
            logger => logger.LogWarning("Items {Items}", (object)items),
            otlpEndpoint: OtlpEndpoint,
            redactSecrets: true,
            configure: b => b.Logging.AddOpenTelemetry(o => o.AddProcessor(capture))
        );

        capture.Seen.Single()!.Single(a => a.Key == "Items").Value
            .Should().BeOfType<string[]>().Which[1].Should().Be("/secret/{redacted}");
    }

    [Fact]
    public void ASpanTagOfAnyShape_IsRedacted()
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Production }
        );
        builder.Services.AddRequestPathRedactor<SecretPathRedactor>();
        builder.AddServiceDefaults();
        using var host = builder.Build();
        host.Services.GetRequiredService<OpenTelemetry.Trace.TracerProvider>();
        using var source = new System.Diagnostics.ActivitySource("System.Net.Http");
        using var span = source.StartActivity("GET /secret/hunter2", System.Diagnostics.ActivityKind.Client)!;
        span.SetTag("path", "/secret/hunter2");
        span.SetTag("address", new Uri("https://api.example/secret/hunter2"));
        span.SetTag("header", new[] { "/plain", "/secret/hunter2" });
        span.SetTag("count", 3);

        span.Stop();

        span.DisplayName.Should().Be("GET /secret/{redacted}");
        span.GetTagItem("path").Should().Be("/secret/{redacted}");
        span.GetTagItem("address").Should().Be("https://api.example/secret/{redacted}");
        span.GetTagItem("header").Should().BeEquivalentTo(new[] { "/plain", "/secret/{redacted}" });
        span.GetTagItem("count").Should().Be(3);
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
