using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    [Fact]
    [Trait("Category", "Guard")]
    public void NoV3ErrorAnswersAnExceptionMessageAsItsDescription()
    {
        var compilation = RepoCompilation.Under("src");
        var scans = RepoSources.Src
            .Where(file => file.Text.Contains(Method, StringComparison.Ordinal))
            .Select(file => ExceptionMessageDescriptions(compilation, file.Tree, Method))
            .ToList();

        Problems(scans).Should().BeEmpty();
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M() { CreateV3ErrorResponse(400, \"x\"); } }", "CreateV3ErrorResponseRenamed")]
    [InlineData("class Elsewhere { protected object CreateV3ErrorResponse(int statusCode, string message, string? description = null) => message; }\n"
        + "class A : Elsewhere { void M() { CreateV3ErrorResponse(400, \"x\"); this.CreateV3ErrorResponse(400, \"y\"); } }", Method)]
    public void A_scan_that_binds_no_call_of_the_method_fails_rather_than_passes_empty(string source, string target)
    {
        var scan = ScanSnippet(source, target);

        scan.Bound.Should().Be(0);
        Problems([scan]).Should().ContainSingle().Which.Should().Contain("bound no call");
    }

    private static List<string> Problems(IReadOnlyCollection<Scan> scans)
    {
        var problems = scans.SelectMany(scan => scan.Unbound)
            .Select(line => $"{line}: a {Method} the scan cannot bind may answer an exception message")
            .Concat(scans.SelectMany(scan => scan.Found)
                .Select(line => $"{line}: an exception message can come from anywhere below the controller"))
            .ToList();
        if (scans.Sum(scan => scan.Bound) == 0)
            problems.Add($"the scan bound no call of {Method}, so it has stopped seeing the calls it guards");
        return problems;
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void ADescriptionTakenFromAnExceptionMessageIsReported()
    {
        var scan = ScanSnippet(
            "class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M(Exception ex, Exception? e, Result r) { "
            + "CreateV3ErrorResponse(400, \"kept\", \"literal\"); "
            + "CreateV3ErrorResponse(400, \"dropped\"); "
            + "CreateV3ErrorResponse(400, \"leaks\", ex.Message); "
            + "CreateV3ErrorResponse(400, \"leaks\", description: e!.Message); "
            + "CreateV3ErrorResponse(400, \"kept\", r.Message); } }");

        scan.Unbound.Should().BeEmpty();
        scan.Bound.Should().Be(5);
        scan.Found.Should().HaveCount(2, "a Message of a type that is not an exception is no exception message");
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M(Exception ex) { this.CreateV3ErrorResponse(400, \"leaks\", ex.Message); } }")]
    [InlineData("class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M(Exception? ex) { base.CreateV3ErrorResponse(400, \"leaks\", ex?.Message); } }")]
    [InlineData("class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M(InvalidOperationException ex) { CreateV3ErrorResponse(description: (ex.Message), message: \"leaks\", statusCode: 400); } }")]
    [InlineData("class A : Nocturne.API.Controllers.V3.BaseV3Controller<int> { void M(Exception ex) { CreateV3ErrorResponse(400, \"leaks\", ex.InnerException!.Message); } }")]
    public void The_guard_sees_a_call_the_name_match_missed(string source) =>
        ScanSnippet(source).Found.Should().ContainSingle();

    [Fact]
    [Trait("Category", "Guard")]
    public void A_call_the_scan_cannot_bind_is_reported() =>
        ScanSnippet("class A { void M(Exception ex) { CreateV3ErrorResponse(400, \"x\", ex.Message); } }").Unbound.Should().ContainSingle();

    private const string Method = "CreateV3ErrorResponse";

    private const string Support = """
        class Result { public string Message { get; set; } = ""; }

        namespace Nocturne.API.Controllers.V3
        {
            public abstract class BaseV3Controller<T>
            {
                protected object CreateV3ErrorResponse(int statusCode, string message, string? description = null) => message;
            }
        }
        """;

    private sealed record Scan(List<string> Found, List<string> Unbound, int Bound);

    private static Scan ScanSnippet(string source, string method = Method)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return ExceptionMessageDescriptions(compilation, RepoCompilation.SnippetTree(compilation), method);
    }

    /// <summary>
    /// The calls of <c>BaseV3Controller.CreateV3ErrorResponse</c>, however they are reached, whose
    /// <c>description</c> is <see cref="Exception.Message"/> read off any exception.
    /// </summary>
    private static Scan ExceptionMessageDescriptions(CSharpCompilation compilation, SyntaxTree tree, string method)
    {
        var model = compilation.GetSemanticModel(tree);
        List<string> found = [];
        List<string> unbound = [];
        var bound = 0;

        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var called = call.Expression switch
            {
                SimpleNameSyntax name => name.Identifier.ValueText,
                MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                _ => null,
            };
            if (called != method)
                continue;

            var line = $"{tree.FilePath}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            if (model.GetOperation(call) is not IInvocationOperation invocation)
                unbound.Add(line);
            else if (invocation.TargetMethod.IsMember("Nocturne.API.Controllers.V3.BaseV3Controller<T>", method))
            {
                bound++;
                if (invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "description") is { } description
                    && IsExceptionMessage(description.Value))
                    found.Add(line);
            }
        }

        return new Scan(found, unbound, bound);
    }

    private static bool IsExceptionMessage(IOperation value) => value switch
    {
        IConversionOperation conversion => IsExceptionMessage(conversion.Operand),
        IConditionalAccessOperation access => IsExceptionMessage(access.WhenNotNull),
        IPropertyReferenceOperation property => property.Property.IsMember("System.Exception", "Message"),
        _ => false,
    };
}
