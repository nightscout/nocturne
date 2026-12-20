using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Compatibility;
using Nocturne.API.Services.Compatibility;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Abstractions;
using Xunit;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

/// <summary>
/// The manual compatibility test names the Nightscout side by its origin in every log line, and the
/// configured URL is never shown with its token.
/// </summary>
[Trait("Category", "Unit")]
public class CompatibilityManualTestTests
{
    /// <summary>Nothing listens on the discard port, so both sides fail at once without leaving the machine.</summary>
    private const string Unanswered = "127.0.0.1:9";

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Sent { get; } = [];
        public string Body { get; init; } = "{}";
        public bool Unreachable { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Sent.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            if (Unreachable)
            {
                throw new HttpRequestException("unreachable");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) };
        }
    }

    private static (CompatibilityController Controller, IRequestForwardingService Forwarding) Rig(
        ListLogger<CompatibilityController> logger,
        NightscoutConnectorConfiguration? nightscoutConfig = null,
        RecordingHandler? nightscout = null,
        RecordingHandler? nocturne = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory
            .Setup(f => f.CreateClient(CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(nightscout ?? new RecordingHandler(), disposeHandler: false));
        factory
            .Setup(f => f.CreateClient(CompatibilityProxyServiceExtensions.ManualTestNocturneHttpClientName))
            .Returns(() => new HttpClient(nocturne ?? new RecordingHandler(), disposeHandler: false));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new HostString(Unanswered);

        var controller = new CompatibilityController(
            Mock.Of<IDiscrepancyPersistenceService>(),
            Mock.Of<IDiscrepancyAnalysisRepository>(),
            factory.Object,
            Options.Create(new CompatibilityProxyConfiguration()),
            logger,
            nightscoutConfig)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
        var forwarding = new RequestForwardingService(
            factory.Object,
            nightscoutConfig ?? new NightscoutConnectorConfiguration(),
            new NightscoutCircuitBreaker(TimeProvider.System),
            Mock.Of<ITenantAccessor>(),
            Mock.Of<ICorrelationService>(),
            CredentialRouteRedactor.Create(),
            new ListLogger<RequestForwardingService>());
        return (controller, forwarding);
    }

    private static CompatibilityController Controller(
        ListLogger<CompatibilityController> logger,
        NightscoutConnectorConfiguration? nightscoutConfig = null) => Rig(logger, nightscoutConfig).Controller;

    private static Task<ActionResult<ManualTestResult>> Test(
        ListLogger<CompatibilityController> logger,
        ManualTestRequest request,
        RecordingHandler? nightscout = null,
        RecordingHandler? nocturne = null)
    {
        var (controller, forwarding) = Rig(logger, nightscout: nightscout, nocturne: nocturne);
        return controller.TestApiComparison(request, forwarding);
    }

    [Theory]
    [InlineData($"http://{Unanswered}?token=abc", "/api/v1/status", $"http://{Unanswered}/api/v1/status?token=abc")]
    [InlineData($"http://{Unanswered}/nightscout?token=abc", "/api/v1/status", $"http://{Unanswered}/nightscout/api/v1/status?token=abc")]
    [InlineData($"http://{Unanswered}/nightscout/?token=abc", "api/v1/entries.json?count=1", $"http://{Unanswered}/nightscout/api/v1/entries.json?count=1&token=abc")]
    [InlineData($"http://{Unanswered}/nightscout", "/api/v1/status", $"http://{Unanswered}/nightscout/api/v1/status")]
    public async Task The_nightscout_side_is_read_under_the_configured_path_with_its_query(
        string nightscoutUrl, string queryPath, string expected)
    {
        var nightscout = new RecordingHandler();

        var response = await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = nightscoutUrl,
            QueryPath = queryPath,
        }, nightscout: nightscout);

        response.Result.Should().BeOfType<OkObjectResult>();
        nightscout.Requests.Should().ContainSingle().Which.RequestUri!.AbsoluteUri.Should().Be(expected);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/?count=1")]
    public async Task The_span_url_of_a_request_to_the_base_itself_shows_the_base_marked(string queryPath)
    {
        var nightscout = new RecordingHandler();

        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}/api/v2/s3cr3t?token=synthetic-token",
            QueryPath = queryPath,
        }, nightscout: nightscout);

        nightscout.Requests.Should().ContainSingle().Subject.Options
            .TryGetValue(OutboundTelemetry.DisplayUrl, out var url).Should().BeTrue();
        url.Should().Be($"http://{Unanswered}/…");
    }

    [Theory]
    [InlineData($"http://{Unanswered}/nightscout?token=synthetic-token", "/api/v1/status")]
    [InlineData($"http://{Unanswered}/AGYLdvgzOeq/?token=synthetic-token&key=k", "api/v1/entries.json?count=1")]
    public async Task No_log_line_carries_the_nightscout_urls_path_or_query(string nightscoutUrl, string queryPath)
    {
        var logger = new ListLogger<CompatibilityController>();

        var response = await Test(logger, new ManualTestRequest
        {
            NightscoutUrl = nightscoutUrl,
            QueryPath = queryPath,
        });

        response.Result.Should().BeOfType<OkObjectResult>();
        logger.Properties.Should().Contain(p => p.ContainsKey("NightscoutOrigin"))
            .Which["NightscoutOrigin"].Should().Be($"http://{Unanswered}");
        logger.Text.Should().NotBeEmpty().And.OnlyContain(line =>
            !line.Contains("synthetic-token") && !line.Contains("AGYLdvgzOeq") && !line.Contains("nightscout/"));
    }

    [Theory]
    [InlineData("/api/v1/entries.json?token=synthetic-value")]
    [InlineData("/api/v1/entries.json?count=1&secret=synthetic-value")]
    [InlineData("/api/v1/entries.json?key=synthetic-value")]
    public async Task No_log_line_carries_the_query_of_the_nocturne_request(string queryPath)
    {
        var logger = new ListLogger<CompatibilityController>();

        var response = await Test(logger, new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = queryPath,
        }, nocturne: new RecordingHandler { Unreachable = true });

        response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ManualTestResult>()
            .Which.NocturneFailed.Should().BeTrue("the Nocturne side was tried and its failure logged");
        logger.Properties.Should().Contain(p => p.ContainsKey("NocturneUrl"))
            .Which["NocturneUrl"].Should().Be($"http://{Unanswered}/api/v1/entries.json");
        logger.Properties.Should().Contain(p => p.ContainsKey("Url"))
            .Which["Url"].Should().Be($"http://{Unanswered}/api/v1/entries.json");
        logger.Text.Should().NotBeEmpty().And.OnlyContain(line => !line.Contains("synthetic-value"));
    }

    [Theory]
    [InlineData(null, "/api/v1/status", CompatibilityProblemCodes.UrlMissing)]
    [InlineData("  ", "/api/v1/status", CompatibilityProblemCodes.UrlMissing)]
    [InlineData("http://ns.example", null, CompatibilityProblemCodes.PathMissing)]
    [InlineData("http://ns.example", " ", CompatibilityProblemCodes.PathMissing)]
    public async Task A_request_missing_its_url_or_path_is_refused_with_a_code(string? url, string? path, string code)
    {
        var response = await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = url!,
            QueryPath = path!,
        });

        var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Extensions["code"].Should().Be(code);
    }

    [Fact]
    public async Task An_address_that_is_not_http_is_refused()
    {
        var response = await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = "ftp://ns.example/nightscout",
            QueryPath = "/api/v1/status",
        });

        response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ManualTestResult>()
            .Which.Should().Match<ManualTestResult>(r => r.NightscoutFailure == ForwardingFailure.InvalidUrl && r.Refused);
    }

    [Theory]
    [InlineData("https://user:pass@ns.example/nightscout/?token=synthetic-token", "ns.example/…")]
    [InlineData("https://ns.example/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/", "ns.example/…")]
    [InlineData("https://ns.example:8443/?token=synthetic-token", "ns.example:8443")]
    [InlineData("", "")]
    public void The_configuration_shows_the_nightscout_url_as_its_host_with_no_path(string configured, string expected)
    {
        var response = Controller(new ListLogger<CompatibilityController>(), new NightscoutConnectorConfiguration { Url = configured })
            .GetConfiguration();

        response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ProxyConfigurationDto>()
            .Which.NightscoutUrl.Should().Be(expected);
    }

    [Theory]
    [InlineData("/http://other.example/api/v1/status")]
    [InlineData("/../api/v1/status")]
    public async Task A_query_path_that_leaves_the_nightscout_url_is_refused(string queryPath)
    {
        var logger = new ListLogger<CompatibilityController>();
        var nightscout = new RecordingHandler();

        var response = await Test(logger, new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}/nightscout",
            QueryPath = queryPath,
        }, nightscout: nightscout);

        response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ManualTestResult>()
            .Which.Should().Match<ManualTestResult>(r => r.NightscoutFailure == ForwardingFailure.OutsideBase && r.Refused);
        logger.Entries.Should().BeEmpty("nothing is fetched");
        nightscout.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http", "/api/v2/authorization/request/noc_synthetictoken")]
    [InlineData("http", "api/v2/authorization/request/noc_synthetictoken?count=1")]
    [InlineData("http", "/api/v2/authorization/x/../request/noc_synthetictoken")]
    [InlineData("http", "/api/v2//authorization/request/noc_synthetictoken")]
    [InlineData("https", "https:api/v2/authorization/request/noc_synthetictoken")]
    [InlineData("http", "/api/v4/alert-invites/noc_synthetictoken")]
    public async Task A_query_path_that_holds_a_nocturne_credential_is_refused(string scheme, string queryPath)
    {
        var logger = new ListLogger<CompatibilityController>();
        var nightscout = new RecordingHandler();

        var response = await Test(logger, new ManualTestRequest
        {
            NightscoutUrl = $"{scheme}://{Unanswered}/nightscout",
            QueryPath = queryPath,
        }, nightscout: nightscout);

        response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ManualTestResult>()
            .Which.Should().Match<ManualTestResult>(r => r.NightscoutFailure == ForwardingFailure.CredentialRoute && r.Refused);
        logger.Entries.Should().BeEmpty("nothing is fetched");
        nightscout.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_typed_api_secret_is_sent_as_typed_and_the_configured_one_is_never_added()
    {
        var nightscout = new RecordingHandler();
        var configured = new NightscoutConnectorConfiguration { Url = "https://configured.example", ApiSecret = "configured-secret" };
        var (controller, forwarding) = Rig(new ListLogger<CompatibilityController>(), configured, nightscout);

        await controller.TestApiComparison(new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/status",
            ApiSecret = "typed-secret",
        }, forwarding);

        nightscout.Requests.Should().ContainSingle().Which.Headers.GetValues("api-secret")
            .Should().Equal("typed-secret");
    }

    [Fact]
    public async Task A_post_sends_its_body_as_json_and_a_get_sends_none()
    {
        var nightscout = new RecordingHandler();
        var (controller, forwarding) = Rig(new ListLogger<CompatibilityController>(), nightscout: nightscout);

        await controller.TestApiComparison(new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/treatments",
            Method = "POST",
            RequestBody = "{\"eventType\":\"Note\"}",
        }, forwarding);
        await controller.TestApiComparison(new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/treatments",
            RequestBody = "{\"eventType\":\"Note\"}",
        }, forwarding);

        nightscout.Requests.Should().HaveCount(2);
        nightscout.Requests[0].Method.Should().Be(HttpMethod.Post);
        nightscout.Requests[0].Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
        nightscout.Requests[1].Method.Should().Be(HttpMethod.Get);
        nightscout.Requests[1].Content.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"a\":1}", "{|  \"a\": 1|}")]
    [InlineData("not json", "not json")]
    public async Task Both_bodies_are_shown_indented_when_they_are_json_and_as_received_when_they_are_not(
        string body, string expected)
    {
        var (controller, forwarding) = Rig(
            new ListLogger<CompatibilityController>(), nightscout: new RecordingHandler { Body = body });

        var response = await controller.TestApiComparison(new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/status",
        }, forwarding);

        var result = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ManualTestResult>().Subject;
        result.NightscoutResponse.Should().Be(expected.Replace("|", Environment.NewLine));
        result.NocturneResponse.Should().Be("{}");
    }

    [Fact]
    public async Task The_nocturne_side_gets_the_same_method_body_and_api_secret()
    {
        var nocturne = new RecordingHandler();

        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/treatments",
            Method = "POST",
            RequestBody = "{\"eventType\":\"Note\"}",
            ApiSecret = "typed-secret",
        }, nocturne: nocturne);
        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/treatments",
            RequestBody = "{\"eventType\":\"Note\"}",
        }, nocturne: nocturne);

        nocturne.Requests.Should().HaveCount(2);
        nocturne.Requests[0].Method.Should().Be(HttpMethod.Post);
        nocturne.Sent[0].Should().Be("{\"eventType\":\"Note\"}");
        nocturne.Requests[0].Headers.GetValues("api-secret").Should().Equal("typed-secret");
        nocturne.Requests[1].Method.Should().Be(HttpMethod.Get);
        nocturne.Sent[1].Should().BeNull();
    }

    [Fact]
    public async Task The_nocturne_request_carries_the_typed_secret_and_the_json_body_and_nothing_else()
    {
        var nocturne = new RecordingHandler();

        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "api/v1/treatments?count=1&token=x",
            Method = "post",
            RequestBody = "{\"notes\":\"é\"}",
            ApiSecret = "typed-secret",
        }, nocturne: nocturne);

        var sent = nocturne.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Post);
        sent.RequestUri!.AbsoluteUri.Should().Be($"http://{Unanswered}/api/v1/treatments?count=1&token=x");
        sent.Headers.Select(h => h.Key).Should().Equal("api-secret");
        sent.Headers.GetValues("api-secret").Should().Equal("typed-secret");
        sent.Content!.Headers.ContentType!.ToString().Should().Be("application/json; charset=utf-8");
        nocturne.Sent.Should().Equal("{\"notes\":\"é\"}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task No_api_secret_is_sent_to_either_side_when_none_is_typed(string? apiSecret)
    {
        var nightscout = new RecordingHandler();
        var nocturne = new RecordingHandler();

        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/status",
            ApiSecret = apiSecret,
        }, nightscout: nightscout, nocturne: nocturne);

        nightscout.Requests.Should().ContainSingle().Which.Headers.Contains("api-secret").Should().BeFalse();
        nocturne.Requests.Should().ContainSingle().Which.Headers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_nightscout_that_cannot_be_reached_is_reported_and_nocturne_is_still_read()
    {
        var nocturne = new RecordingHandler();

        var response = await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/status",
        }, nightscout: new RecordingHandler { Unreachable = true }, nocturne: nocturne);

        var result = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ManualTestResult>().Subject;
        result.NightscoutFailure.Should().Be(ForwardingFailure.Failed);
        result.Refused.Should().BeFalse();
        System.Text.Json.JsonSerializer.Serialize(result).Should().NotContain("unreachable");
        result.NightscoutStatusCode.Should().BeNull();
        result.NocturneStatusCode.Should().Be(200);
        nocturne.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_nocturne_that_cannot_be_reached_is_reported_and_the_nightscout_result_is_kept()
    {
        var response = await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/status",
        }, nocturne: new RecordingHandler { Unreachable = true });

        var result = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ManualTestResult>().Subject;
        result.NocturneFailed.Should().BeTrue();
        result.Refused.Should().BeFalse();
        result.NightscoutStatusCode.Should().Be(200);
        result.NightscoutFailure.Should().BeNull();
    }

    [Fact]
    public async Task A_credential_in_the_query_is_sent_to_nocturne_and_not_to_nightscout()
    {
        var nightscout = new RecordingHandler();
        var nocturne = new RecordingHandler();

        await Test(new ListLogger<CompatibilityController>(), new ManualTestRequest
        {
            NightscoutUrl = $"http://{Unanswered}",
            QueryPath = "/api/v1/entries?count=1&token=x",
        }, nightscout: nightscout, nocturne: nocturne);

        nightscout.Requests.Should().ContainSingle().Which.RequestUri!.Query.Should().NotContain("token");
        nocturne.Requests.Should().ContainSingle().Which.RequestUri!.Query.Should().Contain("token=x");
    }
}
