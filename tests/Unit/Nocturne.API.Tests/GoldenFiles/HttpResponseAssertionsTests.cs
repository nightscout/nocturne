using System.Net;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;

namespace Nocturne.API.Tests.GoldenFiles;

public class HttpResponseAssertionsTests
{
    [Fact]
    public async Task AFailedWriteReportsItsStatusAndBody()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("{\"message\":\"database is locked\"}"),
        };

        var act = () => response.ShouldSucceedAsync();

        (await act.Should().ThrowAsync<Exception>()).Which.Message
            .Should().Contain("500").And.Contain("database is locked");
    }

    [Fact]
    public async Task ASuccessfulWriteReturnsItsBody()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };

        (await response.ShouldSucceedAsync()).Should().Be("[]");
    }
}
