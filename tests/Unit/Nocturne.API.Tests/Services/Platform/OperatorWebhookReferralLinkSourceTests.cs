using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Platform;

namespace Nocturne.API.Tests.Services.Platform;

[Trait("Category", "Unit")]
public class OperatorWebhookReferralLinkSourceTests
{
    private static readonly string[] LinkDomains = ["example.com"];

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return answer(request);
        }
    }

    private static Handler Answering(HttpStatusCode status, string json) => new(_ => new HttpResponseMessage(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    });

    private static OperatorWebhookReferralLinkSource Source(Handler handler, string? webhookUrl = "https://operator.example/referral")
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(OperatorWebhook.ReferralLinkClient))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return new OperatorWebhookReferralLinkSource(
            clients.Object,
            Options.Create(new OperatorConfiguration
            {
                ReferralLinkWebhookUrl = webhookUrl,
                NotificationLinkDomains = [.. LinkDomains],
            }),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.run" }),
            NullLogger<OperatorWebhookReferralLinkSource>.Instance);
    }

    [Theory]
    [InlineData("https://nocturne.run/r/abc", "https://nocturne.run/r/abc")]
    [InlineData("https://example.com/join?ref=abc", "https://example.com/join?ref=abc")]
    [InlineData("https://www.example.com/join", "https://www.example.com/join")]
    public void AnHttpsLinkOnADomainOfTheInstanceIsTaken(string link, string expected) =>
        OperatorWebhookReferralLinkSource.Accept(link, "nocturne.run", LinkDomains).Should().Be(expected);

    [Theory]
    [InlineData("http://nocturne.run/r/abc")]
    [InlineData("https://elsewhere.test/r/abc")]
    [InlineData("https://user:pass@nocturne.run/r/abc")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/r/abc")]
    [InlineData("")]
    [InlineData(null)]
    public void AnyOtherLinkIsRefused(string? link) =>
        OperatorWebhookReferralLinkSource.Accept(link, "nocturne.run", LinkDomains).Should().BeNull();

    [Fact]
    public void ALinkOverTheLimitIsRefused() =>
        OperatorWebhookReferralLinkSource.Accept(
                "https://nocturne.run/" + new string('a', OperatorWebhookReferralLinkSource.MaxLinkLength), "nocturne.run", LinkDomains)
            .Should().BeNull();

    [Fact]
    public async Task TheWebhookIsToldTheTenantTheSiteAndThePurpose()
    {
        var handler = Answering(HttpStatusCode.OK, """{"link":"https://nocturne.run/r/abc"}""");
        var tenantId = Guid.NewGuid();

        var link = await Source(handler).GetLinkAsync(tenantId, "alex", CancellationToken.None);

        link.Should().Be("https://nocturne.run/r/abc");
        handler.Bodies.Should().ContainSingle().Which.Should()
            .Contain(tenantId.ToString()).And.Contain("\"siteSlug\":\"alex\"").And.Contain("\"purpose\":\"wrapped\"");
    }

    [Fact]
    public async Task ALinkOffTheInstancesDomainsIsNotReturned()
    {
        var handler = Answering(HttpStatusCode.OK, """{"link":"https://elsewhere.test/r/abc"}""");

        (await Source(handler).GetLinkAsync(Guid.NewGuid(), "alex", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task AnyAnswerButOkGivesNoLink()
    {
        var handler = Answering(HttpStatusCode.NotFound, """{"link":"https://nocturne.run/r/abc"}""");

        (await Source(handler).GetLinkAsync(Guid.NewGuid(), "alex", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task WithNoWebhookNothingIsAsked()
    {
        var handler = Answering(HttpStatusCode.OK, """{"link":"https://nocturne.run/r/abc"}""");

        (await Source(handler, webhookUrl: null).GetLinkAsync(Guid.NewGuid(), "alex", CancellationToken.None)).Should().BeNull();
        handler.Bodies.Should().BeEmpty();
    }
}
