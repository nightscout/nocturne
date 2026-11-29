using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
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

        var body = BodyOf(await controller.DeleteTreatment("abc"), 404);

        body["status"]!.GetValue<int>().Should().Be(404);
        body["message"]!.GetValue<string>().Should().Be("Treatment not found");
        body["description"]!.GetValue<string>().Should().Be("No treatment found with ID: abc");
    }

    [Fact]
    public async Task ErrorWithoutDescription_CarriesNoDescriptionKey()
    {
        var controller = WithContext(
            new DeviceStatusController(
                Mock.Of<IDeviceStatusService>(),
                Mock.Of<IDocumentProcessingService>(),
                NullLogger<DeviceStatusController>.Instance));

        var body = BodyOf(await controller.GetDeviceStatusById("abc"), 404);

        body["status"]!.GetValue<int>().Should().Be(404);
        body["message"]!.GetValue<string>().Should().Be("Device status not found");
        body.ContainsKey("description").Should().BeFalse();
    }

    [Fact]
    public async Task ExceptionFromBelowTheController_IsNotAnswered()
    {
        const string internalWording = "Value cannot be null. (Parameter 'storage')";
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessEntry(It.IsAny<Entry>())).Returns<Entry>(e => e);
        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException(internalWording));
        var controller = WithContext(
            new EntriesController(processing.Object, entries.Object, NullLogger<EntriesController>.Instance));

        var result = await controller.CreateEntries([new Entry { Mills = 1_700_000_000_000, Type = "sgv" }]);

        var body = BodyOf(result.Result!, 400);
        body["message"]!.GetValue<string>().Should().Be("Invalid entries data");
        body.ContainsKey("description").Should().BeFalse();
        body.ToJsonString().Should().NotContain("storage");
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
    public void NoV3ErrorAnswersAnExceptionMessageAsItsDescription()
    {
        ExceptionMessageDescriptions(RepoSources.Under("src/API/Nocturne.API/Controllers/V3")).Should().BeEmpty(
            "an exception message can come from anywhere below the controller");
    }

    [Fact]
    public void ADescriptionTakenFromAnExceptionMessageIsReported()
    {
        var sources = new[]
        {
            new SourceFile(
                "src/API/Nocturne.API/Controllers/V3/A.cs",
                "class A { void M() { "
                + "CreateV3ErrorResponse(400, \"kept\", \"literal\"); "
                + "CreateV3ErrorResponse(400, \"dropped\"); "
                + "CreateV3ErrorResponse(400, \"leaks\", ex.Message); "
                + "CreateV3ErrorResponse(400, \"leaks\", description: e.Message); "
                + "TreatmentRefused(ex.Message); } }"),
        };

        ExceptionMessageDescriptions(sources).Should().HaveCount(2);
    }

    private static List<string> ExceptionMessageDescriptions(IEnumerable<SourceFile> sources) =>
        sources
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is IdentifierNameSyntax { Identifier.ValueText: "CreateV3ErrorResponse" })
                .Select(call => call.ArgumentList.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "description")
                                ?? (call.ArgumentList.Arguments.ElementAtOrDefault(2) is { NameColon: null } third ? third : null))
                .Where(argument => argument?.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Message" })
                .Select(argument => $"{file.Path}:{argument!.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
            .ToList();
}
