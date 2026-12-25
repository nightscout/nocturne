using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Filters;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A V3 action answers 400 only for what the controller itself refused; an argument exception from
/// a service is a defect below it and is left to the error path.
/// </summary>
[Trait("Category", "Unit")]
public class V3ArgumentRefusalTests
{
    private static readonly ArgumentException ServiceDefect = new("a service rejected its own argument");

    private static ControllerContext Context(string queryString = "") =>
        new() { HttpContext = new DefaultHttpContext { Request = { QueryString = new QueryString(queryString) } } };

    private static EntriesController EntriesControllerOver(Mock<IEntryService> entries, string queryString = "") =>
        new(Mock.Of<IDocumentProcessingService>(), entries.Object, NullLogger<EntriesController>.Instance)
        {
            ControllerContext = Context(queryString),
        };

    private static FoodController FoodController() =>
        new(
            Mock.Of<IFoodRepository>(),
            Mock.Of<IFoodService>(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<FoodController>.Instance)
        {
            ControllerContext = Context(),
        };

    private static async Task<ExceptionContext> ThrownBy(Func<Task> action)
    {
        var exception = (await action.Should().ThrowAsync<Exception>()).Which;
        return V3Pipeline.Filter(exception);
    }

    private static void AssertRefusedWith400(ExceptionContext context, string message)
    {
        context.ExceptionHandled.Should().BeTrue();
        var response = context.Result.Should().BeOfType<ObjectResult>().Subject;
        response.StatusCode.Should().Be(400);
        var body = JsonSerializer.SerializeToNode(response.Value)!;
        body["status"]!.GetValue<int>().Should().Be(400);
        body["message"]!.GetValue<string>().Should().Be(message);
    }

    [Fact]
    public async Task ARead_WhoseServiceThrowsAnArgumentException_IsNotRefusedAs400()
    {
        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ServiceDefect);

        var context = await ThrownBy(() => EntriesControllerOver(entries).GetEntries());

        context.ExceptionHandled.Should().BeFalse();
        context.Exception.Should().BeSameAs(ServiceDefect);
    }

    [Fact]
    public async Task AWrite_WhoseServiceThrowsAnArgumentException_IsNotRefusedAs400()
    {
        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ServiceDefect);
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessEntry(It.IsAny<Entry>())).Returns<Entry>(e => e);
        var controller = new EntriesController(processing.Object, entries.Object, NullLogger<EntriesController>.Instance)
        {
            ControllerContext = Context(),
        };
        controller.Request.Body = new MemoryStream("{}"u8.ToArray());

        var context = await ThrownBy(() => controller.CreateEntry(new Entry { Type = "sgv", Sgv = 120 }));

        context.ExceptionHandled.Should().BeFalse();
        context.Exception.Should().BeSameAs(ServiceDefect);
    }

    [Fact]
    public async Task AMalformedBody_StillAnswers400WithTheActionsBody()
    {
        using var body = JsonDocument.Parse("""{"Name":"Apple","Carbs":"abc","date":1700000000000}""");

        var context = await ThrownBy(() => FoodController().CreateFood(body.RootElement));

        AssertRefusedWith400(context, "Invalid request data");
    }

    [Fact]
    public async Task AWriteWhoseServiceThrowsAJsonException_IsNotRefusedAs400()
    {
        var defect = new JsonException("a service failed to read its own document");
        var foods = new Mock<IFoodService>();
        foods
            .Setup(s => s.UpdateFoodAsync(It.IsAny<string>(), It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);
        var stored = new Mock<IFoodRepository>();
        stored.Setup(s => s.GetFoodByIdAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync(new Food { Id = "abc", Name = "Apple" });
        var controller = new FoodController(
            stored.Object,
            foods.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<FoodController>.Instance)
        {
            ControllerContext = Context(),
        };
        using var body = JsonDocument.Parse("""{"Name":"Apple","Carbs":"12","date":1700000000000}""");

        var context = await ThrownBy(() => controller.UpdateFood("abc", body.RootElement));

        context.ExceptionHandled.Should().BeFalse();
        context.Exception.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task AMalformedUpdateBody_StillAnswers400WithTheActionsBody()
    {
        using var body = JsonDocument.Parse("""{"Name":"Apple","Carbs":"abc","date":1700000000000}""");

        var context = await ThrownBy(() => FoodController().UpdateFood("abc", body.RootElement));

        AssertRefusedWith400(context, "Invalid request data");
    }
}
