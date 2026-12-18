using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Models.Compatibility;
using Nocturne.API.Services.Compatibility;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Multitenancy;
using Xunit;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Services.CompatibilityProxy.Tests.Unit;

public class RequestForwardingServiceTests
{
    private const NightscoutBreakerTraffic Proxy = NightscoutBreakerTraffic.CompatibilityProxy;

    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<ICorrelationService> _correlationServiceMock;
    private readonly NightscoutCircuitBreaker _circuitBreaker;
    private readonly ILogger<RequestForwardingService> _logger;

    public RequestForwardingServiceTests()
    {
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _correlationServiceMock = new Mock<ICorrelationService>();
        _circuitBreaker = new NightscoutCircuitBreaker(TimeProvider.System);
        _logger = new LoggerFactory().CreateLogger<RequestForwardingService>();
    }

    private RequestForwardingService CreateService(
        CompatibilityProxyConfiguration? proxyConfig = null,
        NightscoutConnectorConfiguration? nightscoutConfig = null)
    {
        var options = Options.Create(proxyConfig ?? new CompatibilityProxyConfiguration());
        return new RequestForwardingService(
            _httpClientFactoryMock.Object,
            options,
            nightscoutConfig ?? new NightscoutConnectorConfiguration(),
            _circuitBreaker,
            Mock.Of<ITenantAccessor>(),
            _correlationServiceMock.Object,
            CredentialRouteRedactor.Create(),
            _logger
        );
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_CircuitBreakerOpen_ShouldReturnNull()
    {
        // Arrange — trip the circuit breaker
        for (int i = 0; i < 10; i++)
            _circuitBreaker.RecordFailure(Guid.Empty, Proxy);

        var service = CreateService();
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/entries" };

        // Act
        var result = await service.ForwardToNightscoutAsync(request);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_NoUrl_ShouldReturnErrorResponse()
    {
        // Arrange — connector config with empty URL
        var nightscoutConfig = new NightscoutConnectorConfiguration { Url = "" };
        var service = CreateService(nightscoutConfig: nightscoutConfig);
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/entries" };

        // Act
        var result = await service.ForwardToNightscoutAsync(request);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Nightscout URL not configured", result.ErrorMessage);
    }

    [Fact]
    public void FilterSensitiveErrorMessage_ContainsSensitiveData_ShouldRedactFieldNames()
    {
        // Arrange
        var config = new CompatibilityProxyConfiguration
        {
            Redaction = new RedactionSettings
            {
                SensitiveFields = new List<string> { "custom_field" },
            },
        };

        var service = CreateService(proxyConfig: config);
        var errorMessage = "Authentication failed with api_secret=12345 and token=abcdef";

        // Use reflection to access the private FilterSensitiveErrorMessage method
        var filterMethod = typeof(RequestForwardingService).GetMethod(
            "FilterSensitiveErrorMessage",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        );

        // Act
        var filtered = (string)filterMethod!.Invoke(service, new object[] { errorMessage })!;

        // Assert
        Assert.Contains("[REDACTED]", filtered);
        Assert.DoesNotContain("api_secret", filtered);
        Assert.DoesNotContain("token", filtered);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        }
    }

    [Theory]
    [InlineData("https://ns.example", "/api/v1/entries.json?count=10", "https://ns.example/api/v1/entries.json?count=10")]
    [InlineData("https://ns.example/nightscout", "/api/v1/entries.json?count=10", "https://ns.example/nightscout/api/v1/entries.json?count=10")]
    [InlineData("https://ns.example/nightscout/", "/api/v1/entries.json", "https://ns.example/nightscout/api/v1/entries.json")]
    [InlineData("ns.example/nightscout", "/api/v1/status", "https://ns.example/nightscout/api/v1/status")]
    [InlineData("https://ns.example?token=abc", "/api/v1/status", "https://ns.example/api/v1/status?token=abc")]
    [InlineData("https://ns.example/nightscout?token=abc", "/api/v1/status", "https://ns.example/nightscout/api/v1/status?token=abc")]
    [InlineData("https://ns.example/nightscout/?token=abc&key=k", "/api/v1/entries.json?count=10", "https://ns.example/nightscout/api/v1/entries.json?count=10&token=abc&key=k")]
    public async Task ForwardToNightscoutAsync_KeepsTheConfiguredSubPathAndQuery(
        string nightscoutUrl, string path, string expected)
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = nightscoutUrl });

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = path });

        Assert.NotNull(result);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(expected, handler.RequestUri?.AbsoluteUri);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("secret")]
    [InlineData("access_token")]
    public async Task ForwardToNightscoutAsync_SendsTheSiteQueryInPlaceOfTheCallersCredential(string credential)
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://ns.example/?token=abc" });

        var result = await service.ForwardToNightscoutAsync(
            new ClonedRequest { Method = "GET", Path = $"/api/v1/entries.json?count=1&{credential}=caller" });

        Assert.NotNull(result);
        Assert.Equal("count=1&token=abc", handler.RequestUri?.Query.TrimStart('?'));
    }

    [Theory]
    [InlineData("/http://other.example/api/v1/status")]
    [InlineData("/../api/v1/status")]
    public async Task ForwardToNightscoutAsync_DoesNotLeaveTheConfiguredBase(string path)
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://ns.example/nightscout?token=abc" });

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = path });

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(NightscoutAddress.OutsideBaseMessage, result.ErrorMessage);
        Assert.Null(handler.RequestUri);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_ARefusedAddressIsNotARequest()
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "ftp://ns.example?token=abc" });

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/api/v1/status" });

        Assert.NotNull(result);
        Assert.Equal(NightscoutAddress.InvalidUrlMessage, result.ErrorMessage);
        Assert.Null(handler.RequestUri);
    }

    [Theory]
    [InlineData("https://ns.example/nightscout?token=abc123")]
    [InlineData("https://ns.example/AGYLdvgzOeq?token=abc123&key=k")]
    public async Task ForwardToNightscoutAsync_NoLogLineCarriesTheSiteQuery(string nightscoutUrl)
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var logger = new ListLogger<RequestForwardingService>();
        var service = new RequestForwardingService(
            _httpClientFactoryMock.Object,
            Options.Create(new CompatibilityProxyConfiguration()),
            new NightscoutConnectorConfiguration { Url = nightscoutUrl },
            _circuitBreaker,
            Mock.Of<ITenantAccessor>(),
            _correlationServiceMock.Object,
            CredentialRouteRedactor.Create(),
            logger);

        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/api/v1/status?token=caller456" });
        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/../status" });

        Assert.Contains("token=abc123", handler.RequestUri!.Query);
        Assert.NotEmpty(logger.Text);
        Assert.All(logger.Text, line =>
        {
            Assert.DoesNotContain("abc123", line);
            Assert.DoesNotContain("caller456", line);
            Assert.DoesNotContain("token=", line);
            Assert.DoesNotContain("AGYLdvgzOeq", line);
        });
    }

    private sealed class UncallableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"A request was sent to {request.RequestUri}.");
    }

    [Theory]
    [InlineData("/api/v2/authorization/request/noc_synthetic9f3c")]
    [InlineData("/api/v2/authorization/request/noc_synthetic9f3c?count=1&token=noc_synthetic9f3c")]
    [InlineData("/API/v2/authorization/request/noc_synthetic9f3c/")]
    [InlineData("/api/v2/authorization/request/./noc_synthetic9f3c")]
    [InlineData("/api/v2/authorization/x/../request/noc_synthetic9f3c")]
    [InlineData(@"/api\v2\authorization\request\noc_synthetic9f3c")]
    [InlineData("/api/v2/%61uthorization/request/noc_synthetic9f3c")]
    [InlineData("/api/v2//authorization/request/noc_synthetic9f3c")]
    [InlineData("/api/v2/authorization/request//noc_synthetic9f3c")]
    [InlineData("https:api/v2/authorization/request/noc_synthetic9f3c")]
    [InlineData("/api/v4/alert-invites/noc_synthetic9f3c")]
    public async Task ForwardToNightscoutAsync_NeverSendsAPathThatHoldsANocturneCredential(string path)
    {
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new UncallableHandler()));
        var logger = new ListLogger<RequestForwardingService>();
        var service = new RequestForwardingService(
            _httpClientFactoryMock.Object,
            Options.Create(new CompatibilityProxyConfiguration()),
            new NightscoutConnectorConfiguration { Url = "https://ns.example/nightscout?token=abc123" },
            _circuitBreaker,
            Mock.Of<ITenantAccessor>(),
            _correlationServiceMock.Object,
            CredentialRouteRedactor.Create(),
            logger);
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (spans) spans.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest
        {
            Method = "GET",
            Path = path,
            Headers = { ["Authorization"] = ["Bearer noc_synthetic9f3c"] },
        });

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(CredentialPathRedactor.CredentialRouteMessage, result.ErrorMessage);
        Assert.Null(result.Body);
        _httpClientFactoryMock.Verify(f => f.CreateClient(It.IsAny<string>()), Times.Never);
        Assert.All(logger.Text, line => Assert.DoesNotContain("synthetic9f3c", line));
        lock (spans)
        {
            Assert.DoesNotContain(spans, span =>
                span.DisplayName.Contains("synthetic9f3c")
                || span.TagObjects.Any(tag => tag.Value?.ToString()?.Contains("synthetic9f3c") == true));
        }
    }

    [Theory]
    [InlineData("/api/v1/entries.json?count=1", "https://ns.example/api/v1/entries.json?count=1")]
    [InlineData("/api/v2/authorization/permissions", "https://ns.example/api/v2/authorization/permissions")]
    [InlineData("/api/v2/authorization/request", "https://ns.example/api/v2/authorization/request")]
    [InlineData("/api/v2/authorization/request/a/b", "https://ns.example/api/v2/authorization/request/a/b")]
    public async Task ForwardToNightscoutAsync_SendsAPathThatHoldsNoNocturneCredential(string path, string expected)
    {
        var handler = new RecordingHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://ns.example" });

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = path });

        Assert.NotNull(result);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(expected, handler.RequestUri?.AbsoluteUri);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("unreachable");
    }

    private sealed class HeaderHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static NightscoutAddress Address(string url)
    {
        Assert.True(NightscoutAddress.TryResolve(url, out var address));
        return address;
    }

    [Fact]
    public async Task ForwardManualTestAsync_UsesTheManualTestClientAndNeverTheConfiguredSecret()
    {
        var handler = new HeaderHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(Nocturne.API.Extensions.CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration
        {
            Url = "https://configured.example",
            ApiSecret = "configured-secret",
        });
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/status" };
        request.Headers["api-secret"] = ["typed-secret"];

        var result = await service.ForwardManualTestAsync(Address("https://typed.example"), request);

        Assert.False(result.Refused);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("https://typed.example/api/v1/status", handler.Request!.RequestUri!.AbsoluteUri);
        Assert.Equal(["typed-secret"], handler.Request.Headers.GetValues("api-secret"));
        _httpClientFactoryMock.Verify(f => f.CreateClient("NightscoutClient"), Times.Never);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsTheConfiguredSecretHashedOnTheNightscoutClient()
    {
        var handler = new HeaderHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration
        {
            Url = "https://configured.example",
            ApiSecret = "configured-secret",
        });

        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/api/v1/status" });

        Assert.Equal(
            Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("configured-secret"u8.ToArray())).ToLowerInvariant(),
            handler.Request!.Headers.GetValues("api-secret").Single());
    }

    [Theory]
    [InlineData("api-secret")]
    [InlineData("API-SECRET")]
    [InlineData("Api-Secret")]
    public async Task ForwardToNightscoutAsync_SendsTheCallersSecretAloneWhenTheCallerSentOne(string headerName)
    {
        var handler = new HeaderHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration
        {
            Url = "https://configured.example",
            ApiSecret = "configured-secret",
        });
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/status" };
        request.Headers[headerName] = ["callers-own-hash"];

        await service.ForwardToNightscoutAsync(request);

        Assert.Equal(["callers-own-hash"], handler.Request!.Headers.GetValues("api-secret"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task ForwardToNightscoutAsync_SendsTheConfiguredSecretAloneWhenTheCallersIsEmpty(string? empty)
    {
        var handler = new HeaderHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration
        {
            Url = "https://configured.example",
            ApiSecret = "configured-secret",
        });
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/status" };
        request.Headers["API-SECRET"] = [empty!];

        await service.ForwardToNightscoutAsync(request);

        Assert.Equal(
            [Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("configured-secret"u8.ToArray())).ToLowerInvariant()],
            handler.Request!.Headers.GetValues("api-secret"));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsNoSecretWhenNoneIsConfiguredAndTheCallerSentNone()
    {
        var handler = new HeaderHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://configured.example" });

        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/api/v1/status" });

        Assert.False(handler.Request!.Headers.Contains("api-secret"));
    }

    [Fact]
    public async Task ForwardManualTestAsync_AFailureLeavesTheCircuitBreakerAlone()
    {
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(Nocturne.API.Extensions.CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(new ThrowingHandler(), disposeHandler: false));
        var service = CreateService();

        for (var i = 0; i < 6; i++)
        {
            var result = await service.ForwardManualTestAsync(
                Address("https://typed.example"), new ClonedRequest { Method = "GET", Path = "/api/v1/status" });
            Assert.NotNull(result.ErrorMessage);
            Assert.False(result.Refused);
        }

        Assert.False(_circuitBreaker.IsOpen(Guid.Empty, Proxy));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_FailuresOpenTheCircuitBreakerAndASuccessClosesIt()
    {
        var handler = new HeaderHandler();
        var failing = true;
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(failing ? new ThrowingHandler() : handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://configured.example" });
        var request = new ClonedRequest { Method = "GET", Path = "/api/v1/status" };

        for (var i = 0; i < 5; i++)
        {
            await service.ForwardToNightscoutAsync(request);
        }

        Assert.True(_circuitBreaker.IsOpen(Guid.Empty, Proxy));

        _circuitBreaker.RecordSuccess(Guid.Empty, Proxy);
        failing = false;
        for (var i = 0; i < 4; i++)
        {
            _circuitBreaker.RecordFailure(Guid.Empty, Proxy);
        }

        await service.ForwardToNightscoutAsync(request);

        Assert.False(_circuitBreaker.IsOpen(Guid.Empty, Proxy));
    }

    [Fact]
    public async Task ForwardManualTestAsync_ARefusedPathIsMarkedRefused()
    {
        var service = CreateService();

        var credential = await service.ForwardManualTestAsync(
            Address("https://typed.example"), new ClonedRequest { Method = "GET", Path = "/api/v2/authorization/request/abc" });
        var outside = await service.ForwardManualTestAsync(
            Address("https://typed.example/nightscout"), new ClonedRequest { Method = "GET", Path = "/../admin" });

        Assert.True(credential.Refused);
        Assert.Equal("Nightscout", credential.Target);
        Assert.Equal("Nightscout", outside.Target);
        Assert.Equal(CredentialPathRedactor.CredentialRouteMessage, credential.ErrorMessage);
        Assert.True(outside.Refused);
        Assert.Equal(NightscoutAddress.OutsideBaseMessage, outside.ErrorMessage);
        Assert.Equal(500, outside.StatusCode);
        _httpClientFactoryMock.Verify(f => f.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_AnInvalidConfiguredAddressIsAnErrorThatIsNotARefusal()
    {
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "ftp://ns.example" });

        var result = await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "GET", Path = "/api/v1/status" });

        Assert.NotNull(result);
        Assert.Equal(500, result.StatusCode);
        Assert.False(result.Refused);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await respond(request);
        }
    }

    private RequestForwardingService ConfiguredService(ScriptedHandler handler)
    {
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://configured.example" });
    }

    private static ClonedRequest Get() => new() { Method = "GET", Path = "/api/v1/status" };

    private static Task<HttpResponseMessage> Ok(HttpRequestMessage _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsTheCorrelationIdAndCopiesResponseAndContentHeaders()
    {
        _correlationServiceMock.Setup(c => c.GetCurrentCorrelationId()).Returns("cid-1");
        var handler = new ScriptedHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("body") };
            response.Headers.Add("X-From-Nightscout", "a");
            return Task.FromResult(response);
        });

        var result = await ConfiguredService(handler).ForwardToNightscoutAsync(Get());

        Assert.Equal(["cid-1"], handler.Request!.Headers.GetValues("X-Correlation-ID"));
        Assert.Equal("Nightscout", result!.Target);
        Assert.Equal(["a"], result.Headers["X-From-Nightscout"]);
        Assert.Contains("Content-Type", result.Headers.Keys);
        Assert.Equal("body", System.Text.Encoding.UTF8.GetString(result.Body!));
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_ListsItsOwnCorrelationIdBeforeTheCallers()
    {
        _correlationServiceMock.Setup(c => c.GetCurrentCorrelationId()).Returns("cid-1");
        var handler = new ScriptedHandler(Ok);

        await ConfiguredService(handler).ForwardToNightscoutAsync(new ClonedRequest
        {
            Method = "GET",
            Path = "/api/v1/status",
            Headers = { ["X-Correlation-ID"] = ["caller-cid"] },
        });

        Assert.Equal(["cid-1", "caller-cid"], handler.Request!.Headers.GetValues("X-Correlation-ID"));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsNoCorrelationHeaderWithoutAnId()
    {
        var handler = new ScriptedHandler(Ok);

        await ConfiguredService(handler).ForwardToNightscoutAsync(Get());

        Assert.False(handler.Request!.Headers.Contains("X-Correlation-ID"));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsABodyWithItsContentTypeAndNoneWhenThereIsNoBody()
    {
        var handler = new ScriptedHandler(Ok);
        var service = ConfiguredService(handler);

        await service.ForwardToNightscoutAsync(new ClonedRequest
        {
            Method = "POST",
            Path = "/api/v1/treatments",
            Body = "{}"u8.ToArray(),
            ContentType = "application/json",
        });
        Assert.Equal("{}", handler.Sent);
        Assert.Equal("application/json", handler.Request!.Content!.Headers.ContentType!.MediaType);

        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "POST", Path = "/api/v1/treatments", Body = [] });
        Assert.Null(handler.Request!.Content);

        await service.ForwardToNightscoutAsync(new ClonedRequest { Method = "POST", Path = "/api/v1/treatments", Body = "{}"u8.ToArray() });
        Assert.Null(handler.Request!.Content!.Headers.ContentType);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_SendsNoApiSecretWhenNoneIsConfigured()
    {
        var handler = new ScriptedHandler(Ok);

        await ConfiguredService(handler).ForwardToNightscoutAsync(Get());

        Assert.False(handler.Request!.Headers.Contains("api-secret"));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_KeepsTheAddressQueryOutOfTheDisplayedUrl()
    {
        var handler = new ScriptedHandler(Ok);
        _httpClientFactoryMock
            .Setup(f => f.CreateClient("NightscoutClient"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "https://ns.example?token=synthetic-token" });

        await service.ForwardToNightscoutAsync(Get());

        Assert.True(handler.Request!.Options.TryGetValue(Nocturne.Core.Constants.OutboundTelemetry.DisplayUrl, out var shown));
        Assert.DoesNotContain("synthetic-token", shown);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_ATimeoutIsA408AndCountsAgainstTheCircuitBreaker()
    {
        var handler = new ScriptedHandler(_ => throw new TaskCanceledException("timed out", new TimeoutException()));
        var service = ConfiguredService(handler);

        TargetResponse? result = null;
        for (var i = 0; i < 5; i++)
        {
            result = await service.ForwardToNightscoutAsync(Get());
        }

        Assert.Equal(408, result!.StatusCode);
        Assert.Equal("Request timed out", result.ErrorMessage);
        Assert.True(_circuitBreaker.IsOpen(Guid.Empty, Proxy));
    }

    [Fact]
    public async Task ForwardManualTestAsync_ATimeoutIsA408AndLeavesTheCircuitBreakerAlone()
    {
        var handler = new ScriptedHandler(_ => throw new TaskCanceledException("timed out", new TimeoutException()));
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(Nocturne.API.Extensions.CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = CreateService();

        TargetResponse? result = null;
        for (var i = 0; i < 5; i++)
        {
            result = await service.ForwardManualTestAsync(Address("https://typed.example"), Get());
        }

        Assert.Equal(408, result!.StatusCode);
        Assert.False(_circuitBreaker.IsOpen(Guid.Empty, Proxy));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_ASuccessResetsTheFailureCountAndAManualSuccessDoesNot()
    {
        var handler = new ScriptedHandler(Ok);
        var service = ConfiguredService(handler);
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(Nocturne.API.Extensions.CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        for (var i = 0; i < 4; i++) _circuitBreaker.RecordFailure(Guid.Empty, Proxy);
        await service.ForwardManualTestAsync(Address("https://typed.example"), Get());
        _circuitBreaker.RecordFailure(Guid.Empty, Proxy);
        Assert.True(_circuitBreaker.IsOpen(Guid.Empty, Proxy));

        _circuitBreaker.RecordSuccess(Guid.Empty, Proxy);
        for (var i = 0; i < 4; i++) _circuitBreaker.RecordFailure(Guid.Empty, Proxy);
        await service.ForwardToNightscoutAsync(Get());
        _circuitBreaker.RecordFailure(Guid.Empty, Proxy);
        Assert.False(_circuitBreaker.IsOpen(Guid.Empty, Proxy));
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_RecordsTheTimeTheRequestTook()
    {
        var handler = new ScriptedHandler(async _ =>
        {
            await Task.Delay(30);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await ConfiguredService(handler).ForwardToNightscoutAsync(Get());

        Assert.True(result!.ResponseTimeMs > 0);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_ARequestThatCannotBeMadeIsAnErrorTheCallerCanSee()
    {
        var handler = new ScriptedHandler(_ => throw new HttpRequestException("unreachable with token=abc"));

        var result = await ConfiguredService(handler).ForwardToNightscoutAsync(Get());

        Assert.Equal(500, result!.StatusCode);
        Assert.Equal("Nightscout", result.Target);
        Assert.DoesNotContain("token=abc", result.ErrorMessage);
    }

    [Fact]
    public async Task ForwardToNightscoutAsync_AMissingUrlIsAnErrorNamingNightscoutAndNotARefusal()
    {
        var noUrl = await CreateService(nightscoutConfig: new NightscoutConnectorConfiguration { Url = "" })
            .ForwardToNightscoutAsync(Get());

        Assert.Equal("Nightscout", noUrl!.Target);
        Assert.False(noUrl.Refused);
    }

    [Fact]
    public async Task ForwardManualTestAsync_ATimeoutLogNamesTheTimeoutTheClientUsed()
    {
        var logger = new ListLogger<RequestForwardingService>();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(Nocturne.API.Extensions.CompatibilityProxyServiceExtensions.ManualTestHttpClientName))
            .Returns(() => new HttpClient(
                new ScriptedHandler(_ => throw new TaskCanceledException("timed out", new TimeoutException())),
                disposeHandler: false)
            { Timeout = TimeSpan.FromSeconds(7) });
        var service = new RequestForwardingService(
            _httpClientFactoryMock.Object,
            Options.Create(new CompatibilityProxyConfiguration { TimeoutSeconds = 99 }),
            new NightscoutConnectorConfiguration(),
            _circuitBreaker,
            Mock.Of<ITenantAccessor>(),
            _correlationServiceMock.Object,
            CredentialRouteRedactor.Create(),
            logger);

        await service.ForwardManualTestAsync(Address("https://typed.example"), Get());

        Assert.Contains(logger.Properties, p => p.TryGetValue("Timeout", out var t) && Equals(t, 7d));
    }
}
