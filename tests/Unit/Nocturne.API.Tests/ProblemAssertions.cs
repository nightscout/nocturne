using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests;

internal static class ProblemAssertions
{
    /// <summary>
    /// The problem a refusal carries, asserted to have the status the web app's remote function reads
    /// off the thrown body and to be the one that status was set on, not only the result's.
    /// </summary>
    public static ProblemDetails ShouldBeProblem(this IActionResult? result, int statusCode, string? code = null, string? detail = null)
    {
        var answered = result.Should().BeAssignableTo<ObjectResult>().Subject;
        answered.StatusCode.Should().Be(statusCode);
        var problem = answered.Value.Should().BeAssignableTo<ProblemDetails>().Subject;
        problem.Status.Should().Be(statusCode);
        JsonSerializer.SerializeToNode(problem, problem.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .AsObject()["status"]!.GetValue<int>().Should().Be(statusCode);
        if (code is not null)
            problem.Extensions.Should().Contain(ProblemCodeExtensions.CodeExtension, code);
        if (detail is not null)
            problem.Detail.Should().Be(detail);
        return problem;
    }

    /// <summary>A response body asserted to serialize to exactly <paramref name="json"/>, whatever the order of its members.</summary>
    public static void ShouldSerializeTo(this object? body, string json)
    {
        var actual = JsonSerializer.SerializeToNode(body, body?.GetType() ?? typeof(object), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        JsonNode.DeepEquals(actual, JsonNode.Parse(json)).Should().BeTrue($"the body is {actual?.ToJsonString()}");
    }

    /// <summary>
    /// The body <paramref name="result"/> writes, asserted to serialize to exactly <paramref name="json"/>. Formatting copies the
    /// result's status onto a problem that carries none, as MVC does before it writes.
    /// </summary>
    public static void ShouldWriteBody(this IActionResult? result, string json)
    {
        var written = result.Should().BeAssignableTo<ObjectResult>().Subject;
        written.OnFormatting(new ActionContext { HttpContext = new DefaultHttpContext() });
        written.Value.ShouldSerializeTo(json);
    }
}
