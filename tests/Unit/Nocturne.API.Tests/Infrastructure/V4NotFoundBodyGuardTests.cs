using System.Text.RegularExpressions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A v4 controller answers a missing resource with <c>NotFound()</c> or a <c>Problem</c> that carries the
/// 404, never a 404 with a body of its own. An action that declares its 404 gets a client that throws
/// the parsed body as it is, and the web app's remote function forwards a 404 only when that body
/// carries <c>status</c> (<c>src/Web/remote-codegen.config.ts</c>); any other body reaches the page as
/// a 500. The dev-only controllers answer scripts, not the web app.
/// </summary>
[Trait("Category", "Unit")]
public class V4NotFoundBodyGuardTests
{
    private const string Folder = "src/API/Nocturne.API/Controllers/V4";

    private static readonly Regex NotFoundWithBody = new(
        @"\bNotFound\(\s*[^)\s]|\bNotFoundObjectResult\(|\bStatusCode\(\s*(404|StatusCodes\.Status404NotFound)\s*,");

    [Fact]
    public void NoV4ControllerAnswersNotFoundWithABody()
    {
        var root = RepositoryRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, Folder), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.StartsWith($"{Folder}/DevOnly/", StringComparison.Ordinal))
            .Where(path => NotFoundWithBody.IsMatch(string.Join('\n', File.ReadLines(Path.Combine(root, path))
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)))))
            .ToList();

        offenders.Should().BeEmpty(
            "a 404 body without a status reaches the web app as a 500; answer with Problem(statusCode: 404, ...)");
    }

    [Theory]
    [InlineData("return NotFound(new { message = \"gone\" });")]
    [InlineData("return NotFound(\n    \"gone\");")]
    [InlineData("return new NotFoundObjectResult(body);")]
    [InlineData("return StatusCode(StatusCodes.Status404NotFound, body);")]
    [InlineData("return StatusCode(404, body);")]
    public void TheGuardSeesA404WithABody(string source) =>
        NotFoundWithBody.IsMatch(source).Should().BeTrue();

    [Theory]
    [InlineData("return NotFound();")]
    [InlineData("return Problem(detail: \"gone\", statusCode: StatusCodes.Status404NotFound, title: \"Not Found\");")]
    [InlineData("if (IsNotFound(result)) return NotFound( );")]
    public void TheGuardPassesA404ThatCarriesItsStatus(string source) =>
        NotFoundWithBody.IsMatch(source).Should().BeFalse();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "tests", "Unit")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"No tests/Unit directory above {AppContext.BaseDirectory}.");
    }
}
