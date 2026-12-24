using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Platform;

namespace Nocturne.API.Tests.Controllers.V4.Platform;

[Trait("Category", "Unit")]
public class DebugControllerPreviewTests
{
    [Theory]
    [InlineData("""[{"sgv":"s3cret-fragment"}]""", "A field of one of the entries has a value of the wrong type.")]
    [InlineData("""{"sgv":"s3cret-fragment"}""", "The entry must be an object, and each of its fields a value of the right type.")]
    [InlineData("\"s3cret-fragment\"", "The entry must be an object, and each of its fields a value of the right type.")]
    public async Task AnEntryThatDoesNotRead_IsA400WithAFixedDetail(string body, string detail)
    {
        var controller = new DebugController(
            Mock.Of<IWebHostEnvironment>(), NullLogger<DebugController>.Instance);

        var result = await controller.PreviewEntries(JsonDocument.Parse(body).RootElement);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(detail);
    }
}
