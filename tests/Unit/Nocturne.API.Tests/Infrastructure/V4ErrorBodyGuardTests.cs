using System.Text.RegularExpressions;
using Nocturne.API.Controllers.Authentication;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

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
/// The exception text scan reads an exception variable, a catch variable or a parameter typed <c>...Exception</c>
/// (or <c>...Exception?</c>), by its name in the same file. It takes <c>.Message</c>, <c>.StackTrace</c>, <c>.ToString(</c>, the
/// variable in an interpolation hole, and the variable beside a <c>+</c>, each through any chain of <c>.InnerException</c>
/// and <c>.GetBaseException()</c>; those two alone are not text, so <c>when (ex.InnerException is X)</c> passes. It does not see
/// a message copied into another variable first, one read through another property chain, <c>string.Format</c> given the
/// exception, or the exception passed on as a value. A name is matched across the whole file, so a lambda parameter that
/// shares a name with a catch variable, as in <c>e.ToString()</c>, is refused too: rename one of them.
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
        ($"{Folder}/Base/V4ReadLimits.cs", "Problem( detail: detail, statusCode: StatusCodes.Status400BadRequest", "the builder itself"),
        ($"{Folder}/Base/V4ReadLimits.cs", "new ValidationProblemDetails(errors.ToDictionary()) {", "the validation builder itself"),
        ($"{Folder}/Analytics/CustomReportsController.cs", "new ValidationProblemDetails(ErrorsByPath(errors)) { Status = StatusCodes.Status409Conflict", "a 409, not a 400"),
    ];

    private static readonly Regex ExceptionVariable = new(@"\b\w*Exception\??\s+(?<name>\w+)\b");

    private const string NotConverted = "not yet converted";

    /// <summary>
    /// The sites that put an exception's message into a response or a log line, by the file, the start of
    /// the line with its whitespace collapsed and how many lines of that file start so. The statistics,
    /// prediction, setup, sign-in, access, device and secret controllers are not here, and none may be added.
    /// </summary>
    private static readonly (string Path, string Line, int Count, string Reason)[] ExceptionTextSites =
    [
        ($"{Folder}/Connectors/ConfigurationController.cs", "return this.BadRequestProblem(ex.Message);", 1, NotConverted),
        ($"{Folder}/Health/GoogleHealth/GoogleHealthController.cs", "if (ex.Message == \"rate_limited\"", 1, NotConverted),
        ($"{Folder}/Health/GoogleHealth/GoogleHealthController.cs", "statusCode: ex.Message switch", 1, NotConverted),
        ($"{Folder}/Health/GoogleHealth/GoogleHealthController.cs", "}, detail: ex.Message);", 1, NotConverted),
        ($"{Folder}/Health/PatientRecordController.cs", "return this.BadRequestProblem(ex.Message);", 2, NotConverted),
        ($"{Folder}/Monitoring/AlertReplayController.cs", "return this.BadRequestProblem(ex.Message);", 2, NotConverted),
        ($"{Folder}/Monitoring/AlertReplayController.cs", "private ObjectResult StepLimit(ReplayStepLimitException ex) => this.BadRequestProblem(ex.Message);", 1, NotConverted),
        ($"{Folder}/Monitoring/NotificationsController.cs", "return this.BadRequestProblem(ex.Message);", 1, NotConverted),
        ($"{Folder}/Platform/CompatibilityController.cs", "result.NocturneError = $\"Failed to connect: {ex.Message}\";", 1, NotConverted),
        ($"{Folder}/Platform/ContentContributionsController.cs", "return this.BadRequestProblem(ex.Message);", 1, NotConverted),
        ($"{Folder}/Platform/DebugController.cs", "this.BadRequestProblem($\"Invalid JSON format for entry array: {ex.Message}\")", 1, NotConverted),
        ($"{Folder}/Platform/DebugController.cs", "this.BadRequestProblem($\"Invalid JSON format for entry: {ex.Message}\")", 1, NotConverted),
        ($"{Folder}/Platform/TranslationsController.cs", "return this.BadRequestProblem(ex.Message);", 3, NotConverted),
        ($"{Folder}/Profiles/UISettingsController.cs", "return this.BadRequestProblem($\"Invalid {section} patch: {ex.Message}\");", 1, NotConverted),
        ($"{Folder}/TenantAdmin/DeduplicationController.cs", "return Problem(detail: ex.Message, statusCode: 403", 1, NotConverted),
        ($"{Folder}/Treatments/FoodsController.cs", "this.BadRequestProblem(ex.Message);", 1, NotConverted),
        ($"{Folder}/DevOnly/DevAdminController.cs", "message = ex.Message,", 1, "dev-only, not served in production"),
        ("src/API/Nocturne.API/Services/Auth/OidcAuthService.cs", "return CallbackParseResult.Fail(\"token_exchange_failed\", ex.Message);", 1, "the failed sign-in audit row; the redirect carries only the code"),
        ("src/API/Nocturne.API/Services/Auth/OidcAuthService.cs", "return CallbackParseResult.Fail(\"invalid_id_token\", ex.Message);", 1, "the failed sign-in audit row; the redirect carries only the code"),
        ("src/API/Nocturne.API/Controllers/Authentication/PasskeyController.cs", "return await RefuseLoginAsync(ex.Message, ip, ua);", 3, "the failed sign-in audit row, which answers the caller a fixed detail"),
    ];

    [Fact]
    public void NoV4ControllerPutsAnExceptionMessageIntoAResponse()
    {
        var sites = ExceptionTextUses();

        sites.Where(site => !ExceptionTextSites.Any(allowed => Excuses(allowed.Path, allowed.Line, site)))
            .Select(site => $"{site.Path}: {site.Call}")
            .Should().BeEmpty("an exception's message is written for the developer: answer with a fixed detail, or a typed refusal whose text is written for people");
        ExceptionTextSites.Where(allowed => sites.Count(site => Excuses(allowed.Path, allowed.Line, site)) != allowed.Count)
            .Select(allowed => $"{allowed.Path}: {allowed.Line}")
            .Should().BeEmpty("an allowlist entry excuses exactly its count of lines: with fewer it is stale, and with more it hides a new one");
    }

    [Theory]
    [InlineData("catch (ArgumentException ex)\n{\n    return this.BadRequestProblem(ex.Message);\n}")]
    [InlineData("catch (InvalidOperationException e) { return Problem(detail: e.Message, statusCode: 409); }")]
    [InlineData("private ObjectResult Refused(StepLimitException ex) => this.BadRequestProblem(ex.Message);")]
    [InlineData("catch (Exception ex) { return Problem(detail: $\"failed: {ex.Message}\"); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex?.Message); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex.InnerException?.Message); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex.InnerException!.Message); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex.GetBaseException().Message); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex.ToString()); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem($\"failed: {ex}\"); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem($\"failed: {ex:G}\"); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(\"failed: \" + ex); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(\"failed: \" + ex.InnerException);}")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex + \" failed\"); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(ex.StackTrace); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem($\"failed: {ex.InnerException}\"); }")]
    [InlineData("private ObjectResult Refused(StepLimitException? ex) => this.BadRequestProblem(ex?.Message);")]
    public void TheGuardSeesAnExceptionsTextInAResponse(string source) =>
        ExceptionTextIn("X.cs", source).Should().ContainSingle();

    [Theory]
    [InlineData("catch (ArgumentException ex) { _logger.LogWarning(ex, \"no\"); return this.BadRequestProblem(\"Fixed.\"); }")]
    [InlineData("var texts = errors.Select(e => e.Message).ToArray();")]
    [InlineData("catch (ArgumentException ex) { return this.BadRequestProblem(ex.ParamName); }")]
    [InlineData("catch (ArgumentException ex) { return this.BadRequestProblem($\"Bad {ex.ParamName}.\"); }")]
    [InlineData("catch (ArgumentException ex) { return this.BadRequestProblem($\"Bad {exact}.\"); }")]
    [InlineData("catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: \"23505\" }) { return this.BadRequestProblem(\"Taken.\"); }")]
    [InlineData("catch (Exception ex) when (ex.GetBaseException() is TimeoutException) { return this.BadRequestProblem(\"Slow.\"); }")]
    [InlineData("catch (Exception ex) { return this.BadRequestProblem(\"Bad \" + ex.ParamName); }")]
    public void TheGuardPassesAResponseThatCarriesNoExceptionText(string source) =>
        ExceptionTextIn("X.cs", source).Should().BeEmpty();

    [Fact]
    public void NoRefusalWrapsAnExceptionsText() =>
        RefusalsReadingAnException().Should().BeEmpty(
            "the refusal filter answers a refusal's text as it is, so it has to be written for people and not read from a deeper exception");

    [Theory]
    [InlineData("catch (ArgumentException ex) { throw new InputRefusedException(ex.Message); }")]
    [InlineData("catch (InvalidOperationException e) { throw new ConflictRefusedException(e.InnerException?.Message ?? \"x\"); }")]
    [InlineData("catch (Exception ex) { throw new InputRefusedException($\"Failed: {ex}\"); }")]
    [InlineData("catch (Exception ex) { throw new InputRefusedException(\n    Describe(ex.Message)); }")]
    public void TheGuardSeesARefusalThatReadsAnException(string source) =>
        RefusalsReading("X.cs", source).Should().ContainSingle();

    [Theory]
    [InlineData("catch (ArgumentException ex) { _logger.LogWarning(ex, \"no\"); throw new InputRefusedException(\"Fixed.\"); }")]
    [InlineData("throw new ConflictRefusedException($\"{key} is done.\");")]
    [InlineData("catch (ArgumentException ex) { throw new InputRefusedException(badChannel); }")]
    public void TheGuardPassesARefusalThatReadsNoException(string source) =>
        RefusalsReading("X.cs", source).Should().BeEmpty();

    /// <summary>
    /// A source scan of <c>new</c> calls of the two refusal types and every type derived from them (found by reflection),
    /// in the folders below only: it does not see a refusal built by a target-typed <c>new(...)</c> in a helper, an argument
    /// nested deeper than two parentheses (the call then does not match at all), or a refusal thrown from outside those folders.
    /// </summary>
    private static readonly string[] RefusalServices =
    [
        "src/API/Nocturne.API/Services/SetupHub",
        "src/API/Nocturne.API/Services/Identity",
        "src/API/Nocturne.API/Services/ClientDevices",
        "src/API/Nocturne.API/Services/Auth",
        "src/API/Nocturne.API/Services/Chat",
        "src/Core/Nocturne.Core.Models/Authorization",
    ];

    private static readonly string[] RefusalTypeNames =
        new[] { typeof(InputRefusedException), typeof(ConflictRefusedException) }
            .SelectMany(root => new[] { typeof(OAuthController).Assembly, typeof(ITenantService).Assembly, root.Assembly }
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type => root.IsAssignableFrom(type)))
            .Select(type => type.Name)
            .Distinct()
            .ToArray();

    private static readonly Regex Refusal = new(
        @"\bnew\s+(?:" + string.Join("|", RefusalTypeNames) + @")\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)");

    private static List<string> RefusalsReadingAnException() =>
        RefusalServices.SelectMany(RepoSources.Under)
            .SelectMany(file => RefusalsReading(file.Path, file.Text))
            .ToList();

    private static List<string> RefusalsReading(string path, string source)
    {
        var names = ExceptionNames(source);
        return Refusal.Matches(source)
            .Select(match => match.Value)
            .Where(call => names.Any(name => ReadsException(call, name)))
            .Select(call => $"{path}: {string.Join(' ', call.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}")
            .ToList();
    }

    /// <summary>
    /// The directories and files outside <c>Controllers/V4</c> whose responses answer for sign-in, access
    /// and secrets, scanned for exception text as the v4 controllers are.
    /// </summary>
    private static readonly string[] AuthFolders =
    [
        "src/API/Nocturne.API/Controllers/Authentication",
        "src/API/Nocturne.API/Controllers/V2",
    ];

    private static readonly string[] AuthFiles =
    [
        "src/API/Nocturne.API/Services/Auth/OidcAuthService.cs",
        "src/API/Nocturne.API/Services/Identity/MembershipRequestService.cs",
    ];

    private static List<(string Path, string Source)> ExceptionTextSources()
    {
        var files = RepoSources.Src.Where(file => AuthFiles.Contains(file.Path)).ToList();
        files.Select(file => file.Path).Should().BeEquivalentTo(AuthFiles, "a listed file that is gone or renamed scans nothing");
        var auth = AuthFolders.SelectMany(RepoSources.Under).Concat(files)
            .Select(file => (file.Path, file.Text))
            .ToList();
        return V4Sources().Concat(auth).ToList();
    }

    private static List<(string Path, string Call)> ExceptionTextUses() =>
        ExceptionTextSources()
            .SelectMany(file => ExceptionTextIn(file.Path, file.Source))
            .ToList();

    private static List<(string Path, string Call)> ExceptionTextIn(string path, string source)
    {
        var names = ExceptionNames(source);
        return source.Split('\n')
            .Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(line => names.Any(name => ReadsException(line, name)))
            .Select(line => (path, line))
            .ToList();
    }

    private static List<string> ExceptionNames(string source) =>
        ExceptionVariable.Matches(source).Select(match => match.Groups["name"].Value).Distinct().ToList();

    private static bool ReadsException(string text, string name)
    {
        var variable = Regex.Escape(name);
        const string link = @"(?:\s*[?!]?\s*\.\s*(?:InnerException\b|GetBaseException\(\s*\)))*";
        return Regex.IsMatch(
            text,
            $@"\b{variable}{link}\s*[?!]?\s*\.\s*(?:Message\b|StackTrace\b|ToString\()"
            + $@"|\{{\s*{variable}{link}\s*[,:}}]"
            + $@"|\+\s*{variable}{link}\s*(?:[;,)+]|$)"
            + $@"|\b{variable}\s*\+\s*\$?""");
    }

    private static bool Excuses(string allowedPath, string allowedLine, (string Path, string Call) site) =>
        allowedPath == site.Path && site.Call.StartsWith(allowedLine, StringComparison.Ordinal);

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
