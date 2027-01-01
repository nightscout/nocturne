using System.Collections.Concurrent;
using System.Net;
using Activity = System.Diagnostics.Activity;
using ActivityKind = System.Diagnostics.ActivityKind;
using ActivitySource = System.Diagnostics.ActivitySource;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace Nocturne.API.Tests.Configuration;

/// <summary>
/// A credential in a route segment must not reach a log record, a log scope or a span, since anyone
/// who can read telemetry could replay it. Logs are read from each sink a deployment registers: the
/// redacting console provider, which is all a self-hosted service without an OTLP endpoint has, and
/// the OpenTelemetry processor, which a service with an OTLP endpoint has.
/// </summary>
[Trait("Category", "Unit")]
public partial class CredentialPathRedactionTests
    : IClassFixture<CredentialPathRedactionTests.ConsoleSinkFactory>,
        IClassFixture<CredentialPathRedactionTests.OtlpSinkFactory>
{
    private readonly ConsoleSinkFactory _factory;
    private readonly OtlpSinkFactory _otlpFactory;
    private readonly HttpClient _client;
    private HttpStatusCode? _lastStatus;

    public CredentialPathRedactionTests(ConsoleSinkFactory factory, OtlpSinkFactory otlpFactory)
    {
        _factory = factory;
        _otlpFactory = otlpFactory;
        _factory.Services.GetRequiredService<TracerProvider>();
        _otlpFactory.Services.GetRequiredService<TracerProvider>();
        _client = factory.CreateClient();
    }

    private IEnumerable<(string Sink, TelemetryCaptureFactory Factory)> Sinks =>
        [("console", _factory), ("OpenTelemetry", _otlpFactory)];

    [Fact]
    public void EachSinkIsTheOneItsDeploymentRegisters()
    {
        _factory.Services.GetServices<ILoggerProvider>().Should().NotContain(p => p is OpenTelemetryLoggerProvider);
        _factory.Services.GetServices<ILoggerProvider>()
            .Should().Contain(p => p.GetType().Name == "CleaningLoggerProvider");
        _otlpFactory.Services.GetServices<ILoggerProvider>().Should().ContainSingle(p => p is OpenTelemetryLoggerProvider);
    }

    [Fact]
    public void A_credential_with_a_line_break_in_it_is_redacted_whole_and_stays_on_one_line()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.BrokenCredential");

            logger.LogWarning("Broken credential {Path} of {Name}", $"/api/v1/entries?token=a\u0001{guid}", "a\nb");

            var log = factory.Logs.Single(l => l.Message.StartsWith("Broken credential"));
            log.Message.Should().Be("Broken credential /api/v1/entries?token={token} of a b", "the {0} sink is clean", sink);
            log.AllText.Should().NotContain(text => text.Contains(guid) || text.Contains('\n'));
        }
    }

    [Fact]
    public void A_share_host_that_the_length_limit_breaks_leaves_no_token()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var start = guid[..8];
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.BrokenHost");

            for (var at = 7940; at < 8000; at += 7)
                logger.LogWarning("Broken host {Value}", $"/clock/{new string('a', at - 8)} https://{guid}.share.example.com/{new string('b', 9000)}");

            factory.Logs.SelectMany(l => l.AllText).Should().NotContain(text => text.Contains(start), "the {0} sink is redacted", sink);
        }
    }

    [Theory]
    [InlineData("GET", "/api/v2/authorization/request/{0}", "/api/v2/authorization/request/{accessToken}")]
    [InlineData("GET", "/api/v4/member-invites/{0}/info", "/api/v4/member-invites/{token}/info")]
    [InlineData("POST", "/api/v4/member-invites/{0}/accept", "/api/v4/member-invites/{token}/accept")]
    [InlineData("GET", "/api/v4/alert-invites/{0}", "/api/v4/alert-invites/{token}")]
    [InlineData("POST", "/api/v4/alert-invites/{0}/redeem", "/api/v4/alert-invites/{token}/redeem")]
    [InlineData("GET", "/api/v4/chat-identity/links/pending/{0}", "/api/v4/chat-identity/links/pending/{token}")]
    public async Task CredentialRoute_LeavesNoTokenInLogsScopesOrSpans(
        string method,
        string pathFormat,
        string redactedPath
    )
    {
        foreach (var (sink, factory) in Sinks)
        {
            var token = $"noc_{Guid.NewGuid():N}";

            var (logs, spans) = await SendAsync(method, string.Format(pathFormat, token), redactedPath, factory);

            logs.Should().Contain(l => l.ScopeValues.Contains(redactedPath), "the {0} hosting scope carries the path", sink);
            logs.Should().Contain(
                l => l.Message.StartsWith("Request starting") && l.Message.Contains(redactedPath),
                "the {0} request line carries the path",
                sink
            );
            logs.Should().Contain(l => l.AttributeValues.Contains(redactedPath), "the {0} request line carries the path", sink);
            logs.SelectMany(l => l.AllText).Should().NotContain(text => text.Contains(token), "the {0} sink is redacted", sink);
            spans.SelectMany(s => s.AllText).Should().NotContain(text => text.Contains(token));
        }
    }

    [Theory]
    [InlineData("token", "?token={0}&count=1", "?token={token}&count=1")]
    [InlineData("secret", "?count=1&secret={0}", "?count=1&secret={secret}")]
    [InlineData("TOKEN", "?TOKEN={0}", "?TOKEN={token}")]
    [InlineData("access_token", "?access_token={0}", "?access_token={access_token}")]
    [InlineData("code", "?code={0}&count=1", "?code={code}&count=1")]
    [InlineData("state", "?count=1&state={0}", "?count=1&state={state}")]
    [InlineData("user_code", "?user_code={0}", "?user_code={user_code}")]
    public async Task QueryCredential_LeavesNoValueInLogsScopesOrSpans(string name, string queryFormat, string redactedQuery)
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var secret = $"noc_{guid}%2Fz";

            var (logs, spans) = await SendAsync(
                "GET",
                "/api/v1/entries" + string.Format(queryFormat, secret),
                "/api/v1/entries",
                factory
            );

            logs.Should().Contain(
                l => l.Message.StartsWith("Request starting") && l.Message.Contains("/api/v1/entries" + redactedQuery),
                $"the {name} value is replaced and the parameter name kept in the {sink} sink"
            );
            logs.SelectMany(l => l.AllText).Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
            spans.SelectMany(s => s.AllText).Should().NotContain(text => text.Contains(guid));
        }
    }

    [Fact]
    public void UriLogAttribute_HasItsQueryCredentialRedacted()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var uri = new Uri($"https://nightscout.example/api/v1/entries?count=1&token=noc_{guid}");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.UriAttribute");

            logger.LogWarning("Sending request to Nightscout: {Uri}", uri);

            var log = factory.Logs.Single(l => l.Message.StartsWith("Sending request to Nightscout"));
            log.Message.Should().Contain("?count=1&token={token}", "the {0} sink is redacted", sink);
            log.AllText.Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
        }
    }

    [Fact]
    public void ExceptionLoggedAsAnAttribute_KeepsItsReasonInnerExceptionAndFrames()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.ExceptionAttribute");
            Exception thrown;
            try
            {
                throw new InvalidOperationException(
                    $"GET https://h.example/api?token=noc_{guid} failed: No such host", new IOException("inner reason"));
            }
            catch (InvalidOperationException exception)
            {
                thrown = exception;
            }

            logger.LogError("Attribute probe {Error}", thrown);
            logger.LogError("Message probe {Error}", thrown.Message);

            var whole = factory.Logs.Single(l => l.Message.StartsWith("Attribute probe"));
            whole.Message.Should().Contain("GET https://h.example/api?token={token} failed: No such host", "the {0} sink stays readable", sink)
                .And.Contain("System.IO.IOException: inner reason")
                .And.Contain(nameof(ExceptionLoggedAsAnAttribute_KeepsItsReasonInnerExceptionAndFrames));
            whole.AllText.Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
            factory.Logs.Single(l => l.Message.StartsWith("Message probe")).Message
                .Should().Be("Message probe GET https://h.example/api?token={token} failed: No such host");
        }
    }

    [Fact]
    public void QueryStringLogAttribute_HasItsCredentialRedacted()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.QueryStringAttribute");

            logger.LogWarning("Refused query {Query}", new Microsoft.AspNetCore.Http.QueryString($"?count=1&token=noc_{guid}"));

            var log = factory.Logs.Single(l => l.Message.StartsWith("Refused query"));
            log.Message.Should().Be("Refused query ?count=1&token={token}", "the {0} sink is redacted", sink);
            log.AllText.Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
        }
    }

    /// <summary>The credential is only in the exception, or only in its inner exception.</summary>
    [Theory]
    [InlineData("GET /api/v4/alert-invites/{0} failed", "GET /api/v4/alert-invites/{token} failed")]
    [InlineData("Invalid request target: '/api/v4/member-invites/{0}/info'.", "Invalid request target: '/api/v4/member-invites/{token}/info'.")]
    [InlineData("Bad target (/api/v1/entries?count=1&token={0}).", "Bad target (/api/v1/entries?count=1&token={token}).")]
    [InlineData("/plain then /api/v1/entries?find='x'&token={0}", "/plain then /api/v1/entries?find='x'&token={token}")]
    [InlineData("{\"path\":\"/a\",\"next\":\"/api/v4/alert-invites/{0}\"}", "{\"path\":\"/a\",\"next\":\"/api/v4/alert-invites/{token}\"}")]
    [InlineData("No answer from https://nightscout.example:8080/api/v4/alert-invites/{0}: timeout", "No answer from https://nightscout.example:8080/api/v4/alert-invites/{token}: timeout")]
    [InlineData("No answer from https://nightscout.example?secret={0}", "No answer from https://nightscout.example?secret={secret}")]
    [InlineData("[GET /api/v4/member-invites/{0}/info]", "[GET /api/v4/member-invites/{token}/info]")]
    [InlineData("{path=/api/v4/member-invites/{0}/info}", "{path=/api/v4/member-invites/{token}/info}")]
    [InlineData("No /api/v4/member-invites/{0}/info!", "No /api/v4/member-invites/{token}/info!")]
    [InlineData("At https://h.example/api/v4/member-invites/{0}/info#top failed", "At https://h.example/api/v4/member-invites/{token}/info#top failed")]
    [InlineData("{\\\"/api/v4/member-invites/{0}/info\\\"}", "{\\\"/api/v4/member-invites/{token}/info\\\"}")]
    [InlineData("Tried /a,/api/v4/alert-invites/{0}, gave up", "Tried /a,/api/v4/alert-invites/{token}, gave up")]
    [InlineData("Bad ?secret=pass'!{0} sent", "Bad ?secret={secret} sent")]
    [InlineData("Bad ?find=''&secret=a\"-{0}' sent", "Bad ?find=''&secret={secret}' sent")]
    [InlineData("No answer from https://{0}.share.example.com/api/v1/status: timeout", "No answer from https://{token}.share.example.com/api/v1/status: timeout")]
    [InlineData("Refused '/auth/login?returnUrl=%2Fguest%2F{0}'.", "Refused '/auth/login?returnUrl=%2Fguest%2F%7Bcode%7D'.")]
    [InlineData("[\"?a=1\",true,\"/api/v4/alert-invites/{0}\"]", "[\"?a=1\",true,\"/api/v4/alert-invites/{token}\"]")]
    [InlineData("[\"?a=1\",7,\"?token={0}\"]", "[\"?a=1\",7,\"?token={token}\"]")]
    [InlineData("{\"url\":\"/api/v1/entries?a=1\\u0026token={0}\\u0026b=2\"}", "{\"url\":\"/api/v1/entries?a=1\\u0026token={token}\\u0026b=2\"}")]
    [InlineData("Unknown query ?access_token={0}\nsecond line", "Unknown query ?access_token={access_token} second line")]
    public void ExceptionText_HasItsCredentialsRedacted(string format, string expected)
    {
        foreach (var (sink, factory) in Sinks)
        {
            foreach (var inner in new[] { false, true })
            {
                var guid = Guid.NewGuid().ToString("N");
                var quoting = new InvalidOperationException(format.Replace("{0}", $"noc_{guid}"));
                var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.ExceptionText");

                logger.LogError(inner ? new IOException("outer", quoting) : quoting, "Probe {Id}", guid[..8]);

                var log = factory.Logs.Single(l => l.Message == $"Probe {guid[..8]}");
                log.AllText.Should().Contain(text => text.Contains($"System.InvalidOperationException: {expected}"), "the {0} sink stays readable", sink);
                log.AllText.Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
            }
        }
    }

    [Fact]
    public void RecordMixingARedactedValueAndAnUntouchedUri_LogsWithoutThrowing()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var clean = new Uri("https://nightscout.example/api/v1/entries?count=1");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.MixedAttributes");

            var log = () => logger.LogWarning("Forwarding {Path} to {Uri}", $"?token=noc_{guid}", clean);

            log.Should().NotThrow();
            var record = factory.Logs.Single(l => l.Message.StartsWith("Forwarding"));
            record.Message.Should().Be(
                "Forwarding ?token={token} to https://nightscout.example/api/v1/entries?count=1",
                "the {0} sink is redacted",
                sink
            );
            record.AllText.Should().NotContain(text => text.Contains(guid));
        }
    }

    [Theory]
    [InlineData("/api/v1/entries?count=1&find[type]=sgv", null)]
    [InlineData("/api/v1/entries?tokens=abc&mytoken=abc", null)]
    [InlineData("/api/v1/entries?codes=abc&statement=abc", null)]
    [InlineData("/api/auth/oidc/callback?code=abc&State=def", "/api/auth/oidc/callback?code={code}&State={state}")]
    [InlineData("/api/v1/entries", null)]
    [InlineData("?token=", null)]
    [InlineData("/api/v1/entries?a=1&token=abc&b=2#top", "/api/v1/entries?a=1&token={token}&b=2#top")]
    [InlineData("/api/v1/entries?Secret=a%20b&token=c", "/api/v1/entries?Secret={secret}&token={token}")]
    [InlineData("?token=abc", "?token={token}")]
    [InlineData("/hubs/data?access_token=eyJ.abc.def", "/hubs/data?access_token={access_token}")]
    [InlineData("?a=#&token=abc", "?a=#&token={token}")]
    [InlineData("?%74oken=abc&se%63ret=def", "?%74oken={token}&se%63ret={secret}")]
    [InlineData("/api/v1/entries?token=abc&token=def", "/api/v1/entries?token={token}&token={token}")]
    public void Query_RedactsOnlyCredentialValues(string input, string? expected)
    {
        var redacted = new CredentialPathRedactor().TryRedact(input, out var result);

        redacted.Should().Be(expected is not null);
        result.Should().Be(expected);
    }

    /// <summary>
    /// A query found in a text can run on into the text after it, and a serializer can escape its separators.
    /// </summary>
    [Theory]
    [InlineData("?a=1\\u0026token=secret-1\\u0026b=2", "?a=1\\u0026token={token}\\u0026b=2")]
    [InlineData("?a=1&amp;token=secret-1&amp;b=2", "?a=1&amp;token={token}&amp;b=2")]
    [InlineData("?token=secret\\u002B1\\u0026b=2", "?token={token}\\u0026b=2")]
    [InlineData("?a=1\",true,\"/api/v4/alert-invites/secret-1\"", "?a=1\",true,\"/api/v4/alert-invites/{token}\"")]
    [InlineData("?a=1\",true,\"/guest/secret-1?token=secret-1\"", "?a=1\",true,\"/guest/{code}?token={token}")]
    [InlineData("?flag\",true,\"/guest/secret-1\"", "?flag\",true,\"/guest/{code}\"")]
    [InlineData("?flag?token=secret-1", "?flag?token={token}")]
    [InlineData("?a=/x\",1,\"https://nightscout.example/guest/secret-1\"", "?a=/x\",1,\"https://nightscout.example/guest/{code}\"")]
    [InlineData("?a=/guest/secret-1&b=/guest/secret-1", "?a=/guest/{code}&b=/guest/{code}")]
    [InlineData("?next=/x\",true,\"/guest/secret-1\"", "?next=/x\",true,\"/guest/{code}\"")]
    [InlineData("?next=/guest/secret-1\",true,\"/guest/secret-1\"", "?next=%2Fguest%2F%7Bcode%7D\",true,\"/guest/{code}\"")]
    [InlineData("?next=/guest/secret-1\\u0022,\\u0022/guest/secret-1\\u0022", "?next=%2Fguest%2F%7Bcode%7D\\u0022,\\u0022/guest/{code}\\u0022")]
    [InlineData("?token=secret-1\"secret-2&b=2", "?token={token}&b=2")]
    [InlineData("?token=secret-1?secret-2&b=2", "?token={token}&b=2")]
    [InlineData("?a=1?b=/dashboard&c=3/4", null)]
    [InlineData("?next=x,/guest/secret-1&b=2", "?next=x,/guest/{code}&b=2")]
    [InlineData("?next=%22?next=%22?token=secret-1", "?next=%22%3Fnext%3D%22%3Ftoken%3D%7Btoken%7D")]
    [InlineData("?a=https://guest/x", null)]
    public void A_query_is_searched_past_its_own_end(string query, string? expected)
    {
        _factory.Services.GetRequiredService<CredentialPathRedactor>().TryRedact("/api/v1/entries" + query, out var redacted)
            .Should().Be(expected is not null);
        redacted.Should().Be(expected is null ? null : "/api/v1/entries" + expected);
    }

    /// <summary>
    /// A file path in a text reads as a page path. It stays redacted, as nothing tells it from an address
    /// behind a host of one word.
    /// </summary>
    [Fact]
    public void A_page_path_after_a_single_word_is_redacted()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var guid = Guid.NewGuid().ToString("N");
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nocturne.Tests.WordHost");

            logger.LogWarning("Word host probe: no answer from nocturne-web/clock/" + guid);

            factory.Logs.Single(l => l.Message.StartsWith("Word host probe")).AllText
                .Should().NotContain(text => text.Contains(guid), "the {0} sink is redacted", sink);
        }
    }

    [Theory]
    [InlineData("&")]
    [InlineData("?")]
    [InlineData("?a=")]
    [InlineData("?next=")]
    [InlineData("?next=%22")]
    [InlineData("?next=%2522")]
    [InlineData("?next=%5Cu0022")]
    [InlineData("?next=%26")]
    [InlineData("?next=/x\"")]
    [InlineData("\\")]
    [InlineData("\\u0026a=/x")]
    [InlineData("://")]
    [InlineData("/")]
    public async Task A_long_query_costs_one_pass(string part)
    {
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();

        await RelativeCost.OfOnePassAsync(query => redactor.TryRedact(query, out _), part, length: 200_000, start: "?");
    }

    /// <summary>
    /// A clock face id is the face's public link. A request for an existing face runs its controller and
    /// service, and the id reaches no log record, scope or span.
    /// </summary>
    [Theory]
    [InlineData("/api/v4/clockfaces/{0}", "/api/v4/clockfaces/{id}")]
    [InlineData("/api/v4/clockfaces/{0}/glucose", "/api/v4/clockfaces/{id}/glucose")]
    [InlineData("/api/v4/clockfaces/{0}/data", "/api/v4/clockfaces/{id}/data")]
    [InlineData("/api/v4/clockfaces/{0}/chart", "/api/v4/clockfaces/{id}/chart")]
    [InlineData("/api/v4/clockfaces/{0}/alerts", "/api/v4/clockfaces/{id}/alerts")]
    public async Task An_existing_clock_faces_id_reaches_no_log_scope_or_span(string pathFormat, string redactedPath)
    {
        foreach (var (sink, factory) in Sinks)
        {
            var faceId = await SeedClockFaceAsync(factory);

            var (logs, spans) = await SendAsync("GET", string.Format(pathFormat, faceId), redactedPath, factory);

            _lastStatus.Should().Be(HttpStatusCode.OK, "the face exists, so the controller and service ran");
            logs.Should().Contain(
                l => l.Message.StartsWith("Request starting") && l.Message.Contains(redactedPath),
                "the {0} request line carries the path",
                sink
            );
            logs.SelectMany(l => l.AllText).Should().NotContain(text => text.Contains(faceId.ToString()), "the {0} sink is redacted", sink);
            spans.SelectMany(s => s.AllText).Should().NotContain(text => text.Contains(faceId.ToString()));
        }
    }

    /// <summary>A clock face id is the face's public link, so no read or mutation audit row records it.</summary>
    [Theory]
    [InlineData("/api/v4/clockfaces/{0}", "/api/v4/clockfaces/{{id}}")]
    [InlineData("/api/v4/clockfaces/{0}/glucose", "/api/v4/clockfaces/{{id}}/glucose")]
    [InlineData("/api/v4/clockfaces/{0}/data", "/api/v4/clockfaces/{{id}}/data")]
    [InlineData("/api/v4/clockfaces/{0}/chart", "/api/v4/clockfaces/{{id}}/chart")]
    [InlineData("/api/v4/clockfaces/{0}/alerts", "/api/v4/clockfaces/{{id}}/alerts")]
    [InlineData("/api/v4/clockfaces/{0}/alerts/{1}/seen", "/api/v4/clockfaces/{{id}}/alerts/{1}/seen")]
    public void A_clock_face_path_is_recorded_without_the_face_id(string pathFormat, string redactedFormat)
    {
        var faceId = Guid.NewGuid();
        var excursionId = Guid.NewGuid();
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();

        redactor.Redact(string.Format(pathFormat, faceId, excursionId))
            .Should().Be(string.Format(redactedFormat, faceId, excursionId));
    }

    [Fact]
    public void CredentialRouteWithQueryCredential_RedactsBoth()
    {
        var redactor = CredentialRouteRedactor.Create();

        redactor.Redact("/api/v4/alert-invites/abc?token=def")
            .Should().Be("/api/v4/alert-invites/{token}?token={token}");
    }

    [Fact]
    public async Task TokenExchange_RejectionWarning_CarriesTheRedactedPathScope()
    {
        const string redactedPath = "/api/v2/authorization/request/{accessToken}";

        foreach (var (sink, factory) in Sinks)
        {
            var token = $"noc_{Guid.NewGuid():N}";

            var (logs, _) = await SendAsync("GET", $"/api/v2/authorization/request/{token}", redactedPath, factory);

            var warning = logs.Should()
                .ContainSingle(l => l.Message == "JWT generation failed - invalid access token", "the {0} sink carries the warning", sink)
                .Subject;
            warning.ScopeValues.Should().Contain(redactedPath, "the {0} scope carries the redacted path", sink);
            warning.AllText.Should().NotContain(text => text.Contains(token), "the {0} sink is redacted", sink);
        }
    }

    [Fact]
    public async Task NonCredentialRoute_KeepsItsPathInLogsAndSpans()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var path = $"/api/v4/member-invites/members/{Guid.NewGuid()}/effective-permissions";

            var (logs, spans) = await SendAsync("GET", path, path, factory);

            logs.Should().Contain(l => l.ScopeValues.Contains(path), "the {0} sink keeps a path with no credential", sink);
            spans.Should().Contain(s => s.UrlPath == path);
        }
    }

    /// <summary>
    /// An outbound span records the absolute URL rather than a path.
    /// </summary>
    [Fact]
    public void ClientSpan_AbsoluteUrl_HasItsCredentialPathRedacted()
    {
        var token = $"noc_{Guid.NewGuid():N}";
        var url = $"https://nightscout.example/api/v2/authorization/request/{token}?count=1#top";
        using var source = new ActivitySource("System.Net.Http");

        using (var activity = source.StartActivity("GET", ActivityKind.Client))
        {
            activity.Should().NotBeNull("the tracer listens to HttpClient spans");
            activity!.SetTag("url.full", url);
        }

        var span = _factory.Spans.Single(s => s.AllText.Any(t => t.Contains("nightscout.example")));
        span.Tags.Should().Contain("https://nightscout.example/api/v2/authorization/request/{accessToken}?count=1#top");
        span.AllText.Should().NotContain(text => text.Contains(token));
    }

    [Theory]
    [InlineData("/api/v4/clockfaces/8f14e45f-ceea-4a7a-9d6b-7f3b2f0c1a11", "/api/v4/clockfaces/{id}")]
    [InlineData("/api/v4/clockfaces/8f14e45f-ceea-4a7a-9d6b-7f3b2f0c1a11/glucose", "/api/v4/clockfaces/{id}/glucose")]
    public void ConstrainedRouteParameter_IsRedactedByItsName(string input, string expected)
    {
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();

        redactor.TryRedact(input, out var redacted).Should().BeTrue();
        redacted.Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/v2//authorization/request/sample", "/api/v2//authorization/request/{accessToken}")]
    [InlineData("/api/v2/authorization/request//sample", "/api/v2/authorization/request//{accessToken}")]
    [InlineData("//api/v2/authorization/request/sample", "//api/v2/authorization/request/{accessToken}")]
    [InlineData("/api/v2/authorization/request/sample//", "/api/v2/authorization/request/{accessToken}//")]
    [InlineData("/api//v4///member-invites//sample//info?token=abc", "/api//v4///member-invites//{token}//info?token={token}")]
    public void DoubledSlash_KeepsThePathAsWrittenApartFromTheCredential(string input, string expected)
    {
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();

        redactor.TryRedact(input, out var redacted).Should().BeTrue();
        redacted.Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/v2/authorization//other/sample")]
    [InlineData("/api/v2//authorization/request")]
    public void DoubledSlash_LeavesAPathOfNoCredentialRouteAlone(string input)
    {
        _factory.Services.GetRequiredService<CredentialPathRedactor>().TryRedact(input, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v2/authorizatio%6E/request/sample", "/api/v2/authorizatio%6E/request/{accessToken}")]
    [InlineData("/%61pi/v4/clockfaces/sample%20id/glucose", "/%61pi/v4/clockfaces/{id}/glucose")]
    [InlineData("/api/v4/member-invites/%zz/info", "/api/v4/member-invites/{token}/info")]
    public void An_escaped_route_name_is_the_name(string input, string expected)
    {
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();

        redactor.TryRedact(input, out var redacted).Should().BeTrue();
        redacted.Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/v2/authorization/request/sample/extra", "/api/v2/authorization/request/{accessToken}/extra")]
    [InlineData("/api/v4/clockfaces/sample/no/route", "/api/v4/clockfaces/{id}/no/route")]
    [InlineData("/wrapped-link/sample/card.png", "/wrapped-link/{token}/card.png")]
    public void A_path_below_a_credential_is_redacted_where_no_route_answers_it(string input, string expected)
    {
        _factory.Services.GetRequiredService<CredentialPathRedactor>().Redact(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/v4/clockfaces/starter")]
    [InlineData("/api/v4/member-invites/members/sample/effective-permissions")]
    [InlineData("/api/v4/clockfaces/%73tarter")]
    [InlineData("/clock/config")]
    [InlineData("/dashboard")]
    public void A_literal_route_beside_a_credential_is_left_alone(string path)
    {
        _factory.Services.GetRequiredService<CredentialPathRedactor>().TryRedact(path, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("?returnUrl=%2Fclock%2Fconfig%2Fsecret-1", "?returnUrl=%2Fclock%2Fconfig%2F%7Bid%7D")]
    [InlineData("?RETURNURL=/guest/secret-1&x=1", "?RETURNURL=%2Fguest%2F%7Bcode%7D&x=1")]
    [InlineData("?redirect=%2Fjoin%3Ftoken%3Dsecret-1", "?redirect=%2Fjoin%3Ftoken%3D%7Btoken%7D")]
    [InlineData("?next=%2Fwrapped-link%2Fsecret-1", "?next=%2Fwrapped-link%2F%7Btoken%7D")]
    [InlineData("?next=clock%2Fsecret-1", "?next=clock%2F%7Bid%7D")]
    [InlineData("?next=%2Fapi%2Fv4%2Falert-invites%2Fsecret-1", "?next=%2Fapi%2Fv4%2Falert-invites%2F%7Btoken%7D")]
    [InlineData(
        "?returnUrl=https%3A%2F%2Fsecret-1.share.example.com%2Fclock%2Fsecret-1%3Fx%3D1",
        "?returnUrl=https%3A%2F%2F%7Btoken%7D.share.example.com%2Fclock%2F%7Bid%7D%3Fx%3D1")]
    [InlineData("?returnUrl=%2Fauth%2Flogin%3Fnext%3D%252Fguest%252Fsecret-1", "?returnUrl=%2Fauth%2Flogin%3Fnext%3D%252Fguest%252F%257Bcode%257D")]
    [InlineData("?returnUrl=%2F%2Fsecret-1.share.example.com%2Fx", "?returnUrl=%2F%2F%7Btoken%7D.share.example.com%2Fx")]
    [InlineData("?code=secret-1&state=secret-1", "?code={code}&state={state}")]
    [InlineData("?user_code=secret-1&claim=secret-1", "?user_code={user_code}&claim={claim}")]
    [InlineData("?platform=whatsapp&platformUserId=%2B15550001111", "?platform=whatsapp&platformUserId={platformUserId}")]
    [InlineData("?returnUrl=%2Fdashboard%3Fdays%3D7", null)]
    [InlineData("?returnUrl=", null)]
    [InlineData("?returnUrl=%E0", null)]
    public void A_return_address_is_redacted_inside(string query, string? expected)
    {
        _factory.Services.GetRequiredService<CredentialPathRedactor>().TryRedact("/api/oidc/login" + query, out var redacted)
            .Should().Be(expected is not null);
        redacted.Should().Be(expected is null ? null : "/api/oidc/login" + expected);
    }

    [Fact]
    public void Return_addresses_nested_past_the_limit_are_replaced_whole()
    {
        var address = "/join?token=secret-1";
        for (var i = 0; i < 400; i++)
        {
            address = "/a?next=" + (i < 6 ? Uri.EscapeDataString(address) : address);
        }

        var redacted = CredentialRouteRedactor.Create().Redact(address);

        redacted.Should().NotContain("secret-1").And.Contain("%2525257Bnext%2525257D");
        redacted.Length.Should().BeLessThan(200);
    }

    [Theory]
    [InlineData("secret-1.share.example.com", "{token}.share.example.com")]
    [InlineData("SECRET-1.Share.example.com:8443", "{token}.Share.example.com:8443")]
    [InlineData("the host secret-1.share.example.com, and b", "the host {token}.share.example.com, and b")]
    [InlineData("https%3A%2F%2Fsecret-1.share.example.com", "https%3A%2F%2F{token}.share.example.com")]
    [InlineData("share.example.com", null)]
    [InlineData("tenant.example.com", null)]
    [InlineData("{token}.share.example.com", null)]
    public void The_token_of_a_share_host_is_replaced(string text, string? expected)
    {
        new CredentialPathRedactor().TryRedactHost(text, out var redacted).Should().Be(expected is not null);
        redacted.Should().Be(expected);
    }

    [Fact]
    public async Task A_share_hosts_token_reaches_no_log_scope_or_span()
    {
        foreach (var (sink, factory) in Sinks)
        {
            var token = Guid.NewGuid().ToString("N")[..16];

            var (logs, spans) = await SendAsync("GET", $"http://{token}.share.example.com/api/v1/status", "/api/v1/status", factory);

            logs.Should().Contain(
                l => l.Message.StartsWith("Request starting") && l.Message.Contains("{token}.share.example.com/api/v1/status"),
                "the {0} request line carries the host",
                sink);
            spans.Should().Contain(s => s.Tags.Contains("{token}.share.example.com"), "the span carries the host");
            logs.SelectMany(l => l.AllText).Should().NotContain(text => text.Contains(token), "the {0} sink is redacted", sink);
            spans.SelectMany(s => s.AllText).Should().NotContain(text => text.Contains(token));
        }
    }

    /// <summary>
    /// Scans every route, not only controller actions: <see cref="CredentialPathRedactor"/> reads
    /// <see cref="CredentialRouteValueAttribute"/> from controller actions alone, so a credential
    /// parameter on any other endpoint cannot be marked and fails here.
    /// </summary>
    [Fact]
    public void EveryCredentialNamedRouteParameter_IsMarked()
    {
        var unmarked = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => e.RoutePattern.Parameters
                .Where(p => CredentialName().IsMatch(p.Name)
                    && !NotCredentials.ContainsKey($"{e.RoutePattern.RawText} {p.Name}")
                    && !IsMarked(e, p.Name))
                .Select(p => $"{e.RoutePattern.RawText} {p.Name}"))
            .Distinct()
            .ToList();

        unmarked.Should().BeEmpty();
    }

    [Fact]
    public void CredentialRouteValue_IsOnlyUsedOnControllerActions()
    {
        var elsewhere = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() is null
                && e.Metadata.GetMetadata<MethodInfo>() is { } method
                && method.GetParameters().Any(p => p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null))
            .Select(e => e.DisplayName)
            .ToList();

        elsewhere.Should().BeEmpty();
    }

    [Fact]
    public void EveryMarkedRouteParameter_IsRedactedFromItsPath()
    {
        var redactor = _factory.Services.GetRequiredService<CredentialPathRedactor>();
        var marked = ControllerEndpoints()
            .Where(e => e.Action.MethodInfo.GetParameters()
                .Any(p => p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null))
            .ToList();

        marked.Should().HaveCountGreaterThanOrEqualTo(6);
        foreach (var (endpoint, action) in marked)
        {
            var path = "/" + string.Join('/', endpoint.RoutePattern.PathSegments.Select(s =>
                s.Parts.Single() switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternParameterPart parameter => $"sample-{parameter.Name}",
                    _ => throw new InvalidOperationException(endpoint.RoutePattern.RawText),
                }));

            redactor.TryRedact(path, out var redacted).Should().BeTrue(path);
            foreach (var parameter in action.MethodInfo.GetParameters()
                .Where(p => p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null))
            {
                redacted.Should().NotContain($"sample-{parameter.Name}").And.Contain($"{{{parameter.Name}}}");
            }
        }
    }

    /// <summary>
    /// Sends one request and returns the telemetry it produced. The server span and the closing
    /// request line can land after the response does, so the capture waits for a span whose
    /// <c>url.path</c> is <paramref name="expectedPath"/> before it is read.
    /// </summary>
    private async Task<(List<CapturedLog> Logs, List<CapturedSpan> Spans)> SendAsync(
        string method,
        string path,
        string expectedPath,
        TelemetryCaptureFactory? on = null
    )
    {
        var factory = on ?? _factory;
        var client = on is null ? _client : on.CreateClient();
        var logsBefore = factory.Logs.Count;
        var spansBefore = factory.Spans.Count;

        _lastStatus = (await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path))).StatusCode;

        await Eventually.UntilAsync(
            "the request's server span and closing request line to be captured",
            () => factory.Spans.Skip(spansBefore).Any(s => s.UrlPath == expectedPath)
                && factory.Logs.Skip(logsBefore).Any(l => l.Message.StartsWith("Request finished")),
            step: TimeSpan.FromMilliseconds(20));

        return (factory.Logs.Skip(logsBefore).ToList(), factory.Spans.Skip(spansBefore).ToList());
    }

    private static async Task<Guid> SeedClockFaceAsync(TelemetryCaptureFactory factory)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<NocturneDbContext>>()
            .CreateDbContextAsync();
        db.TenantId = TestDatabaseSeeder.TenantId;
        var face = new ClockFaceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestDatabaseSeeder.TenantId,
            UserId = TestDatabaseSeeder.TestSubjectId.ToString(),
            Name = "Bedside",
            ConfigJson = """{"rows":[{"elements":[{"type":"sg"}]}],"settings":{}}""",
        };
        db.ClockFaces.Add(face);
        await db.SaveChangesAsync();
        return face.Id;
    }

    [GeneratedRegex("token|secret|password|nonce|apikey|code$|key$|hash|sig|otp|ticket", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialName();

    /// <summary>Route parameters the name heuristic matches that are not credentials.</summary>
    private static readonly Dictionary<string, string> NotCredentials = new()
    {
        ["api/v4/coach-marks/{key} key"] = "names a coach mark in the UI, not a credential",
        ["api/v4/setup-hub/items/{key} key"] = "names a setup hub item, not a credential",
        ["api/v4/admin/tenants/{tenantId:guid}/notifications/{key} key"] =
            "names the sender's notice, which the sender chose, not a credential",
        ["api/v4/notifications/external/{key} key"] = "names the app's notice, which the app chose, not a credential",
    };

    private static bool IsMarked(RouteEndpoint endpoint, string parameterName) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo.GetParameters()
            .Any(p => string.Equals(p.Name, parameterName, StringComparison.OrdinalIgnoreCase)
                && p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null) == true;

    private IEnumerable<(RouteEndpoint Endpoint, ControllerActionDescriptor Action)> ControllerEndpoints() =>
        _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Where(e => e.Action is not null)
            .Select(e => (e.Endpoint, e.Action!));

    public sealed record CapturedLog(string Message, List<string> AttributeValues, List<string> ScopeValues, string? ExceptionText)
    {
        public IEnumerable<string> AllText => [Message, .. AttributeValues, .. ScopeValues, ExceptionText ?? ""];
    }

    public sealed record CapturedSpan(string DisplayName, string? UrlPath, List<string> Tags)
    {
        public IEnumerable<string> AllText => [DisplayName, .. Tags];
    }

    /// <summary>
    /// Captures what the exporters would receive, with the hosting request lines raised to
    /// Information as an operator debugging a request would. A subclass captures logs at the one
    /// sink its deployment registers, without changing which logger providers the host registers.
    /// </summary>
    public abstract class TelemetryCaptureFactory : AuthenticationTestFactory
    {
        public ConcurrentQueue<CapturedLog> Logs { get; } = new();

        public ConcurrentQueue<CapturedSpan> Spans { get; } = new();

        protected abstract void CaptureLogs(IServiceCollection services);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureServices(services =>
            {
                CaptureLogs(services);
                services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(new SpanCapture(Spans)));
            });
        }

        protected override void ConfigureTestLogging(ILoggingBuilder logging)
        {
            logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information);
            logging.AddFilter("Nocturne", LogLevel.Warning);
            logging.AddFilter("Nocturne.API.Services.Platform", LogLevel.Debug);
            logging.AddFilter("Nocturne.API.Controllers", LogLevel.Debug);
            logging.AddFilter("Microsoft.AspNetCore", LogLevel.Debug);
        }
    }

    /// <summary>
    /// No OTLP endpoint: the host registers the redacting console provider and no OpenTelemetry
    /// logger. The console formatter reads each record after the redacting wrapper has rewritten it.
    /// </summary>
    public sealed class ConsoleSinkFactory : TelemetryCaptureFactory
    {
        protected override void CaptureLogs(IServiceCollection services)
        {
            services.AddSingleton<ConsoleFormatter>(new ConsoleCapture(Logs));
            services.Configure<ConsoleLoggerOptions>(options => options.FormatterName = ConsoleCapture.FormatterName);
        }
    }

    /// <summary>An OTLP endpoint is set, so the host registers the OpenTelemetry logger and its processor.</summary>
    public sealed class OtlpSinkFactory : TelemetryCaptureFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:1");
        }

        protected override void CaptureLogs(IServiceCollection services) =>
            services.ConfigureOpenTelemetryLoggerProvider(logging => logging.AddProcessor(new LogCapture(Logs)));
    }

    private sealed class ConsoleCapture(ConcurrentQueue<CapturedLog> logs) : ConsoleFormatter(FormatterName)
    {
        public const string FormatterName = "credential-capture";

        public override void Write<TState>(
            in LogEntry<TState> logEntry,
            IExternalScopeProvider? scopeProvider,
            TextWriter textWriter
        )
        {
            var scopes = new List<string>();
            scopeProvider?.ForEachScope(
                (scope, values) =>
                {
                    values.Add(scope?.ToString() ?? "");
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        values.AddRange(pairs.Select(p => p.Value?.ToString() ?? ""));
                    }
                },
                scopes
            );

            logs.Enqueue(new CapturedLog(
                logEntry.Formatter(logEntry.State, logEntry.Exception),
                logEntry.State is IEnumerable<KeyValuePair<string, object?>> state
                    ? state.Select(a => a.Value?.ToString() ?? "").ToList()
                    : [],
                scopes,
                logEntry.Exception?.ToString()
            ));
        }
    }

    private sealed class LogCapture(ConcurrentQueue<CapturedLog> logs) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<string>();
            data.ForEachScope(
                (scope, values) =>
                {
                    values.Add(scope.Scope?.ToString() ?? "");
                    foreach (var value in scope)
                    {
                        values.Add(value.Value?.ToString() ?? "");
                    }
                },
                scopes
            );

            logs.Enqueue(new CapturedLog(
                data.FormattedMessage ?? "",
                data.Attributes?.Select(a => a.Value?.ToString() ?? "").ToList() ?? [],
                scopes,
                data.Exception?.ToString()
            ));
        }
    }

    private sealed class SpanCapture(ConcurrentQueue<CapturedSpan> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) =>
            spans.Enqueue(new CapturedSpan(
                data.DisplayName,
                data.GetTagItem("url.path") as string,
                data.TagObjects.Select(t => t.Value?.ToString() ?? "").ToList()
            ));
    }
}
