using System.Net;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Sdk;

namespace Nocturne.API.Tests.TestSuite;

public class HttpResponseAssertionsTests
{
    [Fact]
    public async Task AFailedWriteReportsItsRequestStatusAndBody()
    {
        using var response = Answer(HttpStatusCode.InternalServerError, """{"message":"database is locked"}""");

        var act = () => response.ShouldSucceedAsync();

        (await act.Should().ThrowAsync<XunitException>()).Which.Message
            .Should().Contain("DELETE http://localhost/api/v4/insulin/boluses/1 answered 500: {\"message\":\"database is locked\"}");
    }

    [Fact]
    public async Task ASuccessfulWriteReturnsItsBody()
    {
        using var response = Answer(HttpStatusCode.OK, "[]");

        (await response.ShouldSucceedAsync()).Should().Be("[]");
    }

    [Fact]
    public async Task TheStateOfAnEarlierAssertionIsNotUsed()
    {
        using var response = Answer(HttpStatusCode.InternalServerError, "");
        _ = new[] { 1 }.Should().ContainSingle("the next assertion takes this one's state").Subject;

        var failure = await Assert.ThrowsAnyAsync<XunitException>(response.ShouldSucceedAsync);
        var next = Assert.ThrowsAny<XunitException>(() => false.Should().BeTrue());

        Assert.DoesNotContain("[0]", failure.Message);
        Assert.Contains("[0]", next.Message);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body),
        RequestMessage = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/api/v4/insulin/boluses/1"),
    };
}
