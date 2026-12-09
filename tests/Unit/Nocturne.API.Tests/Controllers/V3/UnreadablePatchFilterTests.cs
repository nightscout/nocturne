using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Helpers;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A patch the merge cannot read is the caller's fault and answers 400 in the v3 shape; a
/// <see cref="JsonException"/> from anywhere else is not, and stays a server error.
/// </summary>
[Trait("Category", "Unit")]
public class UnreadablePatchFilterTests
{
    [Fact]
    public void AnUnreadablePatchAnswers400InTheV3Shape()
    {
        var context = V3Pipeline.Filter(new UnreadablePatchException("The patch is not an object."));

        context.ExceptionHandled.Should().BeTrue();
        var result = context.Result.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(400);
        result.Value.Should().BeOfType<V3ErrorResponse>().Which.Message.Should().Be("Invalid request data");
    }

    [Fact]
    public void AJsonExceptionFromAnywhereElseIsLeftToTheErrorHandler()
    {
        var context = V3Pipeline.Filter(new JsonException("a stored document did not read"));

        context.ExceptionHandled.Should().BeFalse();
        context.Result.Should().BeNull();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("null")]
    public void TheMergeThrowsItForABodyItCannotRead(string body)
    {
        var apply = () => JsonMergePatch.ApplyClientPatch(new Entry(), JsonDocument.Parse(body).RootElement);

        apply.Should().Throw<UnreadablePatchException>().WithMessage("The patch is not an object.");
    }

    [Fact]
    public void TheMergeThrowsItForAFieldOfTheWrongType()
    {
        var apply = () => JsonMergePatch.ApplyClientPatch(new Entry(), JsonDocument.Parse("""{"device":["a","b"]}""").RootElement);

        apply.Should().Throw<UnreadablePatchException>();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"device":["a","b"]}""")]
    public void AMergeTheServerRunsOnItsOwnDataThrowsAPlainJsonException(string body)
    {
        var apply = () => JsonMergePatch.ApplyInPlace(new Entry(), JsonDocument.Parse(body).RootElement);

        apply.Should().Throw<JsonException>().Which.Should().NotBeOfType<UnreadablePatchException>();
    }
}
