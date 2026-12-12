using System.Text.RegularExpressions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A v4 controller answers a refusal with a body that carries its status: <c>NotFound()</c> or a
/// <c>Problem</c> for a 404, a <c>Problem</c> or <c>ValidationProblem</c> for a 400, 409 or 422. An
/// action that declares its 4xx gets a client that throws the parsed body as it is, and the web app's
/// remote function forwards a 400, 404, 409 or 429 only when that body carries <c>status</c>
/// (<c>src/Web/remote-codegen.config.ts</c>). A 422 problem still reaches the page as a 500, but with its
/// detail as the message; any other body reaches it as a 500 with no reason. The dev-only controllers answer scripts, not the web app.
/// </summary>
/// <remarks>
/// A source scan, so a backstop and not a proof: it does not see <c>new ObjectResult(body) { StatusCode = 400 }</c>
/// or <c>StatusCode(status, body)</c> with the status in a variable.
/// The inline 400 problem scan reads a <c>new ValidationProblemDetails(</c>, whatever its status, and otherwise only
/// a <c>statusCode:</c> named argument or a <c>Status =</c> initializer with a literal 400, within a call nested at
/// most two parentheses deep, so it does not see a status passed by position, held in a variable, computed in the
/// argument (a conditional or a <c>switch</c>), or set in a <c>ProblemWithCode</c> call, nor a call whose string
/// literal holds an unbalanced parenthesis.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class V4ErrorBodyGuardTests
{
    private const string Folder = "src/API/Nocturne.API/Controllers/V4";

    private const string Validators = "src/API/Nocturne.API/Validators/V4";

    private const string Extensions = "src/API/Nocturne.API/Extensions";

    private static readonly Regex NotFoundWithBody = new(
        @"\bNotFound\(\s*[^)\s]|\bNotFoundObjectResult\(|\bStatusCode\(\s*(404|StatusCodes\.Status404NotFound)\s*,");

    private static readonly Regex RefusalWithBody = new(
        @"\b(BadRequest|Conflict|UnprocessableEntity)\(\s*(?<body>[^)\s][^\r\n]*)"
        + @"|\b(BadRequest|Conflict|UnprocessableEntity)ObjectResult\((?<body>[^\r\n]*)"
        + @"|\bStatusCode\(\s*(400|409|422|StatusCodes\.Status(400BadRequest|409Conflict|422UnprocessableEntity))\s*,(?<body>[^\r\n]*)");

    /// <summary>
    /// Typed refusal bodies that carry <c>status</c> and <c>message</c> themselves, by the file that
    /// sends them and the start of the body expression.
    /// </summary>
    private static readonly (string Path, string Body)[] TypedBodies =
    [
        ($"{Folder}/Monitoring/AlertRulesController.cs", "new ReferencingRulesResponse("),
    ];

    private static readonly Regex InlineBadRequestProblem = new(
        @"\bnew\s+ValidationProblemDetails\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)(?:\s*\{[^{}]*\})?"
        + @"|\bProblem\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*?\bstatusCode:\s*(?:400|StatusCodes\.Status400BadRequest)\b"
        + @"|\bStatus\s*=\s*(?:400|StatusCodes\.Status400BadRequest)\b");

    /// <summary>
    /// The 400 problems built inline because <c>V4Problems</c> cannot say them, by the file and the
    /// start of the call with its whitespace collapsed. Each entry names one call.
    /// </summary>
    private static readonly (string Path, string Call, string Reason)[] InlineBadRequestProblems =
    [
        ($"{Folder}/Base/V4ReadLimits.cs", "Problem(detail: detail, statusCode: 400", "the builder itself"),
        ($"{Folder}/Base/V4ReadLimits.cs", "new ValidationProblemDetails(errors.ToDictionary()) {", "the validation builder itself"),
        ($"{Folder}/Analytics/CustomReportsController.cs", "new ValidationProblemDetails(ErrorsByPath(errors)) { Status = StatusCodes.Status409Conflict", "a 409, not a 400"),
        ($"{Folder}/PlatformAdmin/TenantController.cs", "Problem( detail: result.ErrorDescription, statusCode: 400", "its title is the detail"),
        ($"{Folder}/PlatformAdmin/TenantController.cs", "Problem( detail: \"This provider account is already linked", "carries an extension"),
        ($"{Folder}/SetupController.cs", "Problem(detail: \"Passkey registration failed during setup\"", "its title is Registration Failed"),
    ];

    [Fact]
    public void NoV4ControllerBuildsABadRequestProblemInline()
    {
        var sites = InlineBadRequestSites();

        sites.Where(site => !InlineBadRequestProblems.Any(allowed => Excuses(allowed, site)))
            .Select(site => $"{site.Path}: {site.Call}")
            .Should().BeEmpty("a 400 problem goes through V4Problems, so every refusal of a kind shares one title and body");
        InlineBadRequestProblems.Where(allowed => sites.Count(site => Excuses(allowed, site)) != 1)
            .Select(allowed => $"{allowed.Path}: {allowed.Call}")
            .Should().BeEmpty("an allowlist entry excuses exactly one call: with none it is stale, and with more it hides a new one");
    }

    [Fact]
    public void TheGuardReadsTheHelpersV4ActionsAnswerThroughBesideTheControllers() =>
        V4Sources().Select(file => file.Path).Should().Contain(
            [$"{Validators}/TimestampRule.cs", $"{Extensions}/PasskeyCeremonyHostExtensions.cs"],
            "a ControllerBase helper answers for the action that calls it");

    [Fact]
    public void TheGuardReadsAValidationProblemAndItsInitializerAsOneCall()
    {
        const string source = "return ValidationProblem(new ValidationProblemDetails(errors)\n{\n    Status = StatusCodes.Status400BadRequest,\n});";

        InlineBadRequestProblem.Matches(source).Select(match => match.Value)
            .Should().ContainSingle().Which.Should().StartWith("new ValidationProblemDetails(errors)").And.EndWith("}");
    }

    [Theory]
    [InlineData("return Problem(detail: \"no\", statusCode: 400, title: \"Bad Request\");")]
    [InlineData("return Problem(\n    detail: \"no\",\n    statusCode: 400,\n    title: \"Bad Request\");")]
    [InlineData("return Problem(detail: \"no\", statusCode: StatusCodes.Status400BadRequest);")]
    [InlineData("return controller.Problem(statusCode: StatusCodes.Status400BadRequest, detail: ex.Code);")]
    [InlineData("return Problem(detail: Describe(x, Format(y)), statusCode: 400);")]
    [InlineData("return ValidationProblem(new ValidationProblemDetails(errors) { Status = StatusCodes.Status400BadRequest });")]
    [InlineData("var problem = new ProblemDetails { Status = 400 };")]
    [InlineData("return ValidationProblem(new ValidationProblemDetails(errors));")]
    [InlineData("return ValidationProblem(new ValidationProblemDetails(errors.ToDictionary(e => e.Key, e => e.Value)));")]
    public void TheGuardSeesAnInlineBadRequestProblem(string source) =>
        InlineBadRequestProblem.IsMatch(source).Should().BeTrue();

    [Theory]
    [InlineData("return this.BadRequestProblem(\"x\");")]
    [InlineData("return Problem(detail: \"gone\", statusCode: 404, title: \"Not Found\");")]
    [InlineData("return Problem(\n    detail: Describe(x),\n    statusCode: StatusCodes.Status404NotFound);")]
    [InlineData("return Problem(detail: \"no\", statusCode: 409);\nvar other = 400;")]
    [InlineData("return this.ProblemWithCode(\"code\", \"no\", StatusCodes.Status400BadRequest);")]
    [InlineData("var problem = new ProblemDetails { Status = StatusCodes.Status404NotFound };")]
    public void TheGuardPassesAProblemThatIsNotAnInlineBadRequest(string source) =>
        InlineBadRequestProblem.IsMatch(source).Should().BeFalse();

    [Fact]
    public void TheGuardReadsTheWholeOfAMultiLineCallAndNothingPastIt()
    {
        const string source = "return Problem(\n    detail: \"no\",\n    statusCode: 404);\nreturn Problem(detail: \"no\", statusCode: 400);";

        var calls = InlineBadRequestProblem.Matches(source).Select(match => match.Value).ToList();

        calls.Should().ContainSingle().Which.Should().StartWith("Problem(detail: \"no\"");
    }

    [Fact]
    public void NoV4ControllerAnswersNotFoundWithABody() =>
        OffendersOf(NotFoundWithBody).Should().BeEmpty(
            "a 404 body without a status reaches the web app as a 500; answer with Problem(statusCode: 404, ...)");

    [Fact]
    public void NoV4ControllerAnswersABadRequestConflictOrUnprocessableEntityWithAPlainBody() =>
        OffendersOf(RefusalWithBody).Should().BeEmpty(
            "a 400, 409 or 422 body without a status reaches the web app as a 500; answer with Problem(statusCode: ...), ValidationProblem(...) or ProblemWithCode(...)");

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

    [Theory]
    [InlineData("return BadRequest(new { message = \"no\" });")]
    [InlineData("return BadRequest(\"no\");")]
    [InlineData("return BadRequest(\n    \"no\");")]
    [InlineData("return Conflict(new { error = \"taken\" });")]
    [InlineData("return UnprocessableEntity(new { errors });")]
    [InlineData("return new BadRequestObjectResult(\"no\");")]
    [InlineData("return new ConflictObjectResult(body);")]
    [InlineData("return new UnprocessableEntityObjectResult(body);")]
    [InlineData("return StatusCode(StatusCodes.Status400BadRequest, body);")]
    [InlineData("return StatusCode(StatusCodes.Status409Conflict, body);")]
    [InlineData("return StatusCode(StatusCodes.Status422UnprocessableEntity, body);")]
    [InlineData("return StatusCode(400, body);")]
    [InlineData("return StatusCode(409, body);")]
    [InlineData("return StatusCode(422, body);")]
    public void TheGuardSeesARefusalWithAPlainBody(string source) =>
        RefusalWithBody.IsMatch(source).Should().BeTrue();

    [Theory]
    [InlineData("return BadRequest();")]
    [InlineData("return Conflict( );")]
    [InlineData("return Problem(detail: \"no\", statusCode: StatusCodes.Status400BadRequest, title: \"Bad Request\");")]
    [InlineData("return ValidationProblem(new ValidationProblemDetails(errors));")]
    [InlineData("return this.ProblemWithCode(\"taken\", \"taken\", StatusCodes.Status409Conflict);")]
    [InlineData("return StatusCode(StatusCodes.Status500InternalServerError, body);")]
    [InlineData("return StatusCode(503, body);")]
    [InlineData("if (IsConflict(result)) return SyncOrConflict(result);")]
    public void TheGuardPassesARefusalThatCarriesItsStatus(string source) =>
        RefusalWithBody.IsMatch(source).Should().BeFalse();

    [Fact]
    public void ATypedBodyIsExcusedOnlyInTheFileThatSendsIt()
    {
        const string source = "return Conflict(new ReferencingRulesResponse(referencing));";
        var alertRules = $"{Folder}/Monitoring/AlertRulesController.cs";

        PlainBodies(RefusalWithBody, alertRules, source).Should().BeEmpty();
        PlainBodies(RefusalWithBody, $"{Folder}/Monitoring/DndWindowsController.cs", source).Should().ContainSingle();
        PlainBodies(RefusalWithBody, alertRules, "return Conflict(new { message });").Should().ContainSingle();
    }

    private static List<string> OffendersOf(Regex shape) =>
        V4Sources()
            .Where(file => !file.Path.StartsWith($"{Folder}/DevOnly/", StringComparison.Ordinal))
            .Where(file => PlainBodies(shape, file.Path, file.Source).Any())
            .Select(file => file.Path)
            .ToList();

    private static List<(string Path, string Call)> InlineBadRequestSites() =>
        V4Sources()
            .SelectMany(file => InlineBadRequestProblem.Matches(file.Source)
                .Select(match => (file.Path, Call: string.Join(' ', match.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))))
            .ToList();

    private static bool Excuses((string Path, string Call, string Reason) allowed, (string Path, string Call) site) =>
        allowed.Path == site.Path && site.Call.StartsWith(allowed.Call, StringComparison.Ordinal);

    private static List<(string Path, string Source)> V4Sources()
    {
        return RepoSources.Under(Folder).Concat(RepoSources.Under(Validators)).Concat(RepoSources.Under(Extensions))
            .Select(file => (file.Path, string.Join('\n', file.Text.Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)))))
            .ToList();
    }

    private static IEnumerable<string> PlainBodies(Regex shape, string path, string source) =>
        shape.Matches(source)
            .Where(match => shape != RefusalWithBody
                || !TypedBodies.Any(typed => typed.Path == path
                    && match.Groups["body"].Value.Trim().StartsWith(typed.Body, StringComparison.Ordinal)))
            .Select(match => match.Value.Trim());
}
