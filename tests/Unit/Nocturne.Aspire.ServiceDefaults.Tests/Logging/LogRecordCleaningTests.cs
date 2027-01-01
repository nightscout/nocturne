using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace Nocturne.Aspire.ServiceDefaults.Tests.Logging;

/// <summary>
/// No text in a log record can start a line of its own, in each sink that a deployment registers. The same
/// calls run through the console provider of a self-hosted service and through the OpenTelemetry processor.
/// </summary>
[Collection(nameof(Console))]
public class LogRecordCleaningTests
{
    private const string Forged = "2027-01-01T00:00:00.000Z info: Forged";

    /// <summary>What a sink got: the text of the message, of each value and scope, and of the exception.</summary>
    private sealed record Written(string? Message, Dictionary<string, object?> Values, List<string> Scopes, string? Exception)
    {
        public IEnumerable<string> Lines =>
            Values.Where(v => v.Key != "exception.stacktrace")
                .SelectMany(v => v.Value is IEnumerable<object> many ? many.Select(Text) : [Text(v.Value)])
                .Concat(Values.Keys)
                .Concat(Scopes)
                .Append(Message ?? "");

        private static string Text(object? value) => value?.ToString() ?? "";
    }

    private sealed class Capture : BaseProcessor<LogRecord>
    {
        public List<Written> Seen { get; } = [];

        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<string>();
            data.ForEachScope(
                (scope, list) =>
                {
                    list.Add(scope.Scope?.ToString() ?? "");
                    foreach (var (_, value) in scope)
                        list.Add(value?.ToString() ?? "");
                },
                scopes);
            var values = (data.Attributes ?? []).ToDictionary(a => a.Key, a => a.Value);
            Seen.Add(new Written(
                data.FormattedMessage,
                values,
                [.. scopes, data.Body ?? ""],
                data.Exception?.ToString() ?? values.GetValueOrDefault("exception.stacktrace")?.ToString()));
        }
    }

    private static Written OpenTelemetry(Action<ILogger> log)
    {
        var capture = new Capture();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1" });
        builder.AddServiceDefaults();
        builder.Logging.AddOpenTelemetry(o => o.AddProcessor(capture));
        using var host = builder.Build();
        log(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Probe"));
        return capture.Seen.Should().ContainSingle().Subject;
    }

    private static string Console(string formatter, Action<ILogger> log, IRequestPathRedactor? redactor = null)
    {
        var original = System.Console.Out;
        using var captured = new StringWriter();
        System.Console.SetOut(captured);
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "",
                ["Logging:Console:FormatterName"] = formatter,
                ["Logging:Console:FormatterOptions:IncludeScopes"] = "true",
                ["Logging:Console:FormatterOptions:ColorBehavior"] = "Disabled",
            });
            if (redactor is not null)
                builder.Services.AddSingleton(redactor);
            builder.AddServiceDefaults();
            using var host = builder.Build();
            log(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Probe"));
        }
        finally
        {
            System.Console.SetOut(original);
        }

        return captured.ToString();
    }

    private static Written JsonConsole(Action<ILogger> log)
    {
        var record = JsonDocument.Parse(Console("json", log).Trim()).RootElement;
        var scopes = record.TryGetProperty("Scopes", out var found)
            ? found.EnumerateArray().SelectMany(Strings).ToList()
            : [];
        return new Written(
            record.GetProperty("Message").GetString(),
            record.GetProperty("State").EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.ToString()),
            scopes,
            record.TryGetProperty("Exception", out var exception) ? exception.GetString() : null);
    }

    private static IEnumerable<string> Strings(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? element.EnumerateObject().Select(p => p.Value.ToString())
            : [element.ToString()];

    private static IEnumerable<Written> EachSink(Action<ILogger> log) => [OpenTelemetry(log), JsonConsole(log)];

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u001b[2K")]
    [InlineData("\u202e")]
    public void A_character_that_breaks_or_hides_a_line_becomes_a_space(string broken)
    {
        foreach (var written in EachSink(log => log.LogWarning("Id {Id}", $"a{broken}{Forged}")))
        {
            written.Message.Should().StartWith("Id a ").And.EndWith(Forged);
            written.Lines.Should().NotContain(line => line.Any(c => broken.Contains(c) && !char.IsAsciiLetterOrDigit(c) && c != '['));
        }

        OneLine(Console("simple", log => log.LogWarning("Id {Id}", $"a{broken}{Forged}")), broken);
    }

    private sealed class Named(string name)
    {
        public override string ToString() => name;
    }

    /// <summary>The ways in which a text reaches a log call other than as a string argument.</summary>
    public static TheoryData<string, Action<ILogger>> OtherWays => new()
    {
        { "the template", log => log.LogWarning($"Id a\n{Forged}") },
        { "an object", log => log.LogWarning("Id {Id}", new { Name = $"a\n{Forged}" }) },
        { "the objects of a list", log => log.LogWarning("Id {Id}", new List<Named> { new($"a\n{Forged}") }) },
        { "the strings of a list", log => log.LogWarning("Id {Id}", (object)new[] { $"a\n{Forged}" }) },
        { "a dictionary", log => log.LogWarning("Id {Id}", new Dictionary<string, string> { ["a"] = $"b\n{Forged}" }) },
        { "a header", log => log.LogWarning("Id {Id}", (object)new StringValues($"a\n{Forged}")) },
        { "a character", log => log.LogWarning("Id {Id}", '\n') },
        { "an interpolated object", log => log.LogWarning("Id {Id}", (FormattableString)$"{"a\n" + Forged}") },
        { "the name of a value", log => log.LogWarning("Id {I\nd}", 1) },
        { "an exception as a value", log => log.LogWarning("Id {Id}", new InvalidOperationException($"a\n{Forged}")) },
        { "a formatter", log => log.Log(LogLevel.Warning, 0, "state", null, (_, _) => $"a\n{Forged}") },
        { "a scope", log => { using (log.BeginScope("Scope {Id}", $"a\n{Forged}")) log.LogWarning("Id"); } },
        { "a scope of one text", log => { using (log.BeginScope($"a\n{Forged}")) log.LogWarning("Id"); } },
        { "a scope of an object", log => { using (log.BeginScope(new Named($"a\n{Forged}"))) log.LogWarning("Id"); } },
    };

    [Theory]
    [MemberData(nameof(OtherWays))]
    public void A_line_break_is_folded_whichever_way_it_comes(string way, Action<ILogger> logs)
    {
        foreach (var written in EachSink(logs))
            written.Lines.Should().NotContain(line => line.Contains('\n'), way);

        OneLine(Console("simple", logs), way);
    }

    private static void OneLine(string output, string because) =>
        output.TrimEnd('\n').Where(c => char.IsControl(c) || c is '\u2028' or '\u2029' or '\u202e').Should().BeEmpty(because);

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private sealed class Detailed(string detail) : Exception("plain")
    {
        public override string ToString() => $"{base.ToString()}\n  Detail: {detail}";
    }

    public static TheoryData<string, Exception> Exceptions => new()
    {
        { "its own message", new InvalidOperationException($"a\n{Forged}") },
        { "a forged frame", new InvalidOperationException($"a\n   at {Forged}") },
        { "an inner message", new InvalidOperationException("plain", Thrown(new ArgumentException($"a\n{Forged}"))) },
        { "a second inner message", new AggregateException(new IOException("plain"), Thrown(new ArgumentException($"a\n{Forged}"))) },
        { "a forged frame of an inner one", new InvalidOperationException("plain", Thrown(new ArgumentException($"a\n   at {Forged}"))) },
        { "a forged frame of a second inner one", new AggregateException(new IOException("plain"), Thrown(new ArgumentException($"a\n   at {Forged}"))) },
        { "the text that its type adds", new Detailed($"a\n{Forged}") },
        { "a forged frame in the text that its type adds", new Detailed($"a\n   at {Forged}") },
        { "an escape in the text that its type adds", new Detailed($"a\u001b{Forged}") },
        { "a forged inner one in the text that its type adds", new Detailed($"a\n ---> {Forged}") },
    };

    [Theory]
    [MemberData(nameof(Exceptions))]
    public void An_exception_keeps_its_frames_on_their_lines_and_its_messages_on_one(string where, Exception exception)
    {
        foreach (var written in EachSink(log => log.LogError(Thrown(exception), "Failed")))
        {
            var lines = written.Exception!.Split('\n');
            lines.Should().Contain(line => line.StartsWith($"   at {typeof(LogRecordCleaningTests).FullName}.Thrown"), where);
            lines.Where(line => line.Contains(Forged)).Should().NotBeEmpty(where)
                .And.NotContain(line => line.StartsWith(Forged) || line.StartsWith("   at ") || line.StartsWith($" ---> {Forged}"));
            lines.Should().NotContain(line => line.Any(char.IsControl), where);
            written.Lines.Should().NotContain(line => line.Contains('\n'), where);
        }
    }

    public static TheoryData<Exception> CleanExceptions =>
    [
        new InvalidOperationException("plain", Thrown(new ArgumentException("inner"))),
        new AggregateException(Thrown(new IOException("a")), Thrown(new ArgumentException("b", Thrown(new IOException("c"))))),
        new AggregateException(new IOException("a"), new ArgumentException("b")),
    ];

    [Theory]
    [MemberData(nameof(CleanExceptions))]
    public void A_clean_exception_reaches_the_sink_as_it_is(Exception unthrown)
    {
        var exception = Thrown(unthrown);

        foreach (var written in EachSink(log => log.LogError(exception, "Failed")))
        {
            written.Exception.Should().Be(exception.ToString());
            written.Values.Should().NotContainKey("exception.type");
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\n   at ")]
    public void A_message_that_is_a_part_of_every_frame_leaves_the_frames_alone(string message)
    {
        foreach (var written in EachSink(log => log.LogError(Thrown(new IOException("plain", Thrown(new ArgumentException(message)))), "Failed")))
            written.Exception!.Split('\n').Count(line => line.StartsWith("   at ")).Should().Be(2);
    }

    [Fact]
    public void A_short_value_that_is_a_part_of_a_long_one_does_not_keep_it_from_being_cut()
    {
        var command = string.Join('\n', Enumerable.Repeat("SELECT 1", 1000));

        foreach (var written in EachSink(log => log.LogError("Failed{NewLine}{Command}", "\n", command)))
            written.Message.Should().Be($"Failed {command.Replace('\n', ' ')[..4000]}...");
    }

    [Fact]
    public void A_list_and_an_exception_have_a_bounded_length()
    {
        var text = new string('a', 1_000_000);

        foreach (var written in EachSink(log => log.LogError(Thrown(new InvalidOperationException(text)), "Ids {Ids}", (object)new[] { text, text })))
        {
            written.Message!.Length.Should().BeLessThan(20_000);
            written.Exception.Should().Contain("aaa...").And.Contain($".{nameof(Thrown)}").And.Match(shown => shown.Length < 10_000);
        }
    }

    /// <summary>Takes each path for a credential.</summary>
    private sealed class LongestRead : IRequestPathRedactor
    {
        public int Length { get; private set; }

        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = Read(path) ? "/{path}" : null;
            return redacted is not null;
        }

        public bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted)
        {
            Read(text);
            redacted = null;
            return false;
        }

        private bool Read(string text)
        {
            Length = Math.Max(Length, text.Length);
            return text.Length > 1000;
        }
    }

    [Fact]
    public void The_redactor_reads_no_more_of_a_text_than_a_bound_and_the_line_shows_the_cut()
    {
        var redactor = new LongestRead();
        var text = "/" + new string('a', 1_000_000);

        var output = Console("json", log => log.LogError(Thrown(new InvalidOperationException(text)), $"{text} {{Id}} {{Ids}}", text, new[] { text }), redactor);

        redactor.Length.Should().BeInRange(1, 128_000);
        JsonDocument.Parse(output.Trim()).RootElement.GetProperty("State").GetProperty("Id").GetString().Should().Be("/{path}...");
    }

    [Fact]
    public void A_long_value_is_cut_and_the_rest_of_the_line_stays()
    {
        foreach (var written in EachSink(log => log.LogWarning("Id {Id} of {Count}", new string('a', 1_000_000), 7)))
            written.Message.Should().Be($"Id {new string('a', 4000)}... of 7");
    }

    [Fact]
    public void A_value_that_is_no_text_keeps_its_type()
    {
        var id = Guid.NewGuid();
        var values = OpenTelemetry(log => log.LogWarning("{Id} {Count} {Day} {Numbers} {Name}", id, 7, DayOfWeek.Friday, new[] { 1, 2 }, "é ü 糖")).Values;

        values["Id"].Should().Be(id);
        values["Count"].Should().Be(7);
        values["Day"].Should().Be(DayOfWeek.Friday);
        values["Numbers"].Should().BeEquivalentTo(new[] { 1, 2 });
        values["Name"].Should().Be("é ü 糖");
    }
}
