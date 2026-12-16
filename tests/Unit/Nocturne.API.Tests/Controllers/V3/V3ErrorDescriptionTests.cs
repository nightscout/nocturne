using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Nocturne.API.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

[Trait("Category", "Unit")]
public class V3ErrorDescriptionTests
{
    private static JsonObject BodyOf(ActionResult result, int status)
    {
        var response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        response.StatusCode.Should().Be(status);
        return JsonSerializer.SerializeToNode(response.Value)!.AsObject();
    }

    private static T WithContext<T>(T controller)
        where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    [Fact]
    public async Task ErrorWithDescription_CarriesStatusMessageAndDescription()
    {
        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(s => s.DeleteTreatmentAsync("abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var controller = WithContext(
            new TreatmentsController(
                Mock.Of<IDocumentProcessingService>(),
                treatments.Object,
                NullLogger<TreatmentsController>.Instance));

        var body = BodyOf(await controller.DeleteTreatment("abc", null, TombstoneStoreDoubles.LiveOnly()), 404);

        body["status"]!.GetValue<int>().Should().Be(404);
        body["message"]!.GetValue<string>().Should().Be("Treatment not found");
        body["description"]!.GetValue<string>().Should().Be("No treatment found with ID: abc");
    }

    [Fact]
    public async Task ErrorWithoutDescription_CarriesNoDescriptionKey()
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses
            .Setup(s => s.GetDeviceStatusTombstonesAsync("abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var controller = WithContext(
            new DeviceStatusController(
                deviceStatuses.Object,
                Mock.Of<IDocumentProcessingService>(),
                NullLogger<DeviceStatusController>.Instance));

        var body = BodyOf(await controller.GetDeviceStatusById("abc"), 404);

        body["status"]!.GetValue<int>().Should().Be(404);
        body["message"]!.GetValue<string>().Should().Be("Device status not found");
        body.ContainsKey("description").Should().BeFalse();
    }

    [Fact]
    public async Task RefusalWithCallerFacingReason_KeepsItAsDescription()
    {
        var controller = WithContext(
            new EntriesController(
                Mock.Of<IDocumentProcessingService>(),
                Mock.Of<IEntryService>(),
                NullLogger<EntriesController>.Instance));

        var result = await controller.CreateEntries(new Entry[1001]);

        var body = BodyOf(result.Result!, 400);
        body["message"]!.GetValue<string>().Should().Be("Too many entries");
        body["description"]!.GetValue<string>()
            .Should().Be("Bulk operations are limited to 1000 entries per request");
    }

    [Fact]
    public async Task FoodWithoutAName_AnswersItsReasonAsDescription()
    {
        var controller = WithContext(
            new FoodController(
                Mock.Of<IFoodRepository>(),
                Mock.Of<IFoodService>(),
                Mock.Of<IDocumentProcessingService>(),
                NullLogger<FoodController>.Instance));

        var result = await controller.CreateFood(JsonSerializer.SerializeToElement(new { date = 1_700_000_000_000, type = "food" }));

        var body = BodyOf(result, 400);
        body["message"]!.GetValue<string>().Should().Be("Invalid request data");
        body["description"]!.GetValue<string>().Should().Be("Food name is required");
    }

    [Fact]
    public async Task SettingsWithoutAKey_AnswersItsReasonAsDescription()
    {
        var controller = WithContext(
            new SettingsController(
                Mock.Of<ISettingsRepository>(),
                Mock.Of<IDocumentProcessingService>(),
                NullLogger<SettingsController>.Instance));

        var result = await controller.CreateSettings(JsonSerializer.SerializeToElement(new { identifier = "x" }));

        var body = BodyOf(result, 400);
        body["message"]!.GetValue<string>().Should().Be("Invalid request data");
        body["description"]!.GetValue<string>().Should().Be("Settings key is required");
    }

    private const string ErrorResponse = "Nocturne.API.Controllers.V3.BaseV3Controller<T>";

    private const string Stub = "namespace Nocturne.API.Controllers.V3 { abstract class BaseV3Controller<T> { protected object CreateV3ErrorResponse(int statusCode, string message, string? description = null) => message; } }";

    [Fact]
    [Trait("Category", "Guard")]
    public void NoV3ErrorAnswersAnExceptionMessageAsItsDescription()
    {
        var compilation = RepoCompilation.Under("src");
        var scans = RepoSources.Under("src/API/Nocturne.API/Controllers/V3")
            .Select(file => (file.Path, Scan: ExceptionMessageDescriptions(compilation, file)))
            .ToList();

        scans.Sum(scan => scan.Scan.Calls).Should().BeGreaterThan(0, "the scan binds the calls it reads, or it checks nothing");
        scans.SelectMany(scan => scan.Scan.Unbound.Select(line => $"{scan.Path}:{line}")).Should().BeEmpty(
            "a call the scan cannot bind proves nothing about its description");
        scans.SelectMany(scan => scan.Scan.Leaks.Select(line => $"{scan.Path}:{line}")).Should().BeEmpty(
            "an exception message can come from anywhere below the controller");
    }

    [Theory]
    [InlineData("CreateV3ErrorResponse(400, \"kept\", \"literal\");", 0)]
    [InlineData("CreateV3ErrorResponse(400, \"dropped\");", 0)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", ex.Message);", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", description: ex.Message);", 1)]
    [InlineData("CreateV3ErrorResponse(400, description: ex.Message, message: \"leaks\");", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", ex.InnerException!.Message);", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", ex?.Message);", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", (ex.Message));", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", $\"failed: {ex.Message}\");", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", \"failed: \" + ex.Message);", 1)]
    [InlineData("CreateV3ErrorResponse(400, \"leaks\", Failure(ex).Message);", 0)]
    [InlineData("CreateV3ErrorResponse(400, ex.Message);", 0)]
    [InlineData("CreateV3ErrorResponse(400, \"kept\", Other.Message);", 0)]
    [InlineData("TreatmentRefused(ex.Message);", 0)]
    [Trait("Category", "Guard")]
    public void ADescriptionTakenFromAnExceptionMessageIsReported(string call, int expected)
    {
        var compilation = RepoCompilation.OfSnippet(
            "class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { Other Other = new(); void TreatmentRefused(string m) { } Failure Failure(Exception e) => new(); "
            + "void M(Exception ex) { " + call + " } }\nclass Other { public string Message => \"\"; }\nclass Failure { public string Message => \"\"; }",
            Stub);
        var scan = ExceptionMessageDescriptions(compilation, SourceFile.Of(RepoCompilation.SnippetTree(compilation)));

        scan.Unbound.Should().BeEmpty();
        scan.Leaks.Should().HaveCount(expected);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void ACallTheScanCannotBindIsReported()
    {
        var compilation = RepoCompilation.OfSnippet("class A { void M(Missing m, Exception ex) { m.CreateV3ErrorResponse(400, \"leaks\", ex.Message); } }");

        ExceptionMessageDescriptions(compilation, SourceFile.Of(RepoCompilation.SnippetTree(compilation))).Unbound.Should().NotBeEmpty();
    }

    private static (List<string> Leaks, List<string> Unbound, int Calls) ExceptionMessageDescriptions(CSharpCompilation compilation, SourceFile file)
    {
        var model = compilation.GetSemanticModel(file.Tree);
        var leaks = new List<string>();
        var unbound = new List<string>();
        var calls = 0;

        if (!file.Text.Contains("CreateV3ErrorResponse", StringComparison.Ordinal))
            return (leaks, unbound, calls);

        foreach (var call in file.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

            if (model.BoundLoosely(call) is not IMethodSymbol method)
            {
                if (call.Expression is SimpleNameSyntax { Identifier.ValueText: "CreateV3ErrorResponse" }
                    or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CreateV3ErrorResponse" })
                    unbound.Add(line.ToString());
                continue;
            }

            if (!method.IsMember(ErrorResponse, "CreateV3ErrorResponse")
                || model.GetOperation(call) is not IInvocationOperation operation)
                continue;

            calls++;

            var description = operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "description" && argument.ArgumentKind != ArgumentKind.DefaultValue);
            if (description?.Value.Syntax.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                    .Any(name => name.Identifier.ValueText == "Message" && model.BoundLoosely(name).IsMember("System.Exception", "Message")) == true)
                leaks.Add(line.ToString());
        }

        return (leaks, unbound, calls);
    }
}
