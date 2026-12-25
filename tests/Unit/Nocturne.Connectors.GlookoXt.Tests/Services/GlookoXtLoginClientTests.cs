using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Services;

public class GlookoXtLoginClientTests
{
    private readonly FakeHttpHandler _vendor = new();

    private GlookoXtLoginClient Client() => new(new HttpClient(_vendor), NullLogger<GlookoXtLoginClient>.Instance);

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"id":7,"success":"OK"}""", GlookoXtLoginOutcome.Accepted)]
    [InlineData(HttpStatusCode.OK, """{"error":"WRONG_PASSWORD"}""", GlookoXtLoginOutcome.Refused)]
    [InlineData(HttpStatusCode.Unauthorized, "", GlookoXtLoginOutcome.Refused)]
    [InlineData(HttpStatusCode.Forbidden, "", GlookoXtLoginOutcome.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", GlookoXtLoginOutcome.Unavailable)]
    [InlineData(HttpStatusCode.OK, "<html>", GlookoXtLoginOutcome.Unavailable)]
    public async Task ThePasswordStep_TellsARefusalFromAFault(HttpStatusCode status, string body, GlookoXtLoginOutcome expected)
    {
        _vendor.On(GlookoXtConstants.Endpoints.PatientLogin, FakeHttpHandler.Json(body, status));

        var answer = await Client().RequestCodeAsync("p@example.com", "secret");

        answer.Should().Be(new GlookoXtLoginAnswer(expected));
        _vendor.Requests.Should().ContainSingle("each request emails another code");
    }

    [Theory]
    [InlineData("""{"token":" a.b.c ","role":"PATIENT"}""", GlookoXtLoginOutcome.Accepted, "a.b.c")]
    [InlineData("""{"error":"WRONG_CODE"}""", GlookoXtLoginOutcome.Refused, null)]
    [InlineData("""{"token":" "}""", GlookoXtLoginOutcome.Refused, null)]
    public async Task TheCodeStep_NeedsAToken(string body, GlookoXtLoginOutcome expected, string? token)
    {
        _vendor.On(GlookoXtConstants.Endpoints.CodeAuth, FakeHttpHandler.Json(body));

        (await Client().RedeemCodeAsync("p@example.com", "1234")).Should().Be(new GlookoXtLoginAnswer(expected, token));
    }

    [Fact]
    public async Task ASourceThatDoesNotAnswer_IsUnavailable()
    {
        _vendor.Otherwise = _ => throw new HttpRequestException("no route");

        (await Client().RedeemCodeAsync("p@example.com", "1234")).Outcome.Should().Be(GlookoXtLoginOutcome.Unavailable);
    }
}
