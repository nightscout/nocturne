using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Platform;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// AAPS parses every V3 ETag it reads by stripping the first three characters (<c>W/"</c>)
/// and the trailing quote, then calling <c>toLong()</c>. A non-numeric ETag payload (such as
/// the content-hash ETags V3 collection endpoints used to emit) crashes the AAPS sync loop
/// with <c>NumberFormatException</c> on every cycle (#522).
/// </summary>
[Trait("Category", "Unit")]
public class V3CursorETagTests
{
    private static ProfileController CreateProfileController(
        Mock<IProfileProjectionService> projectionService
    )
    {
        return new ProfileController(
            projectionService.Object,
            Mock.Of<IProfileWriteService>(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
    }

    private static FoodController CreateFoodController(Mock<IFoodRepository> foods)
    {
        return new FoodController(
            foods.Object,
            Mock.Of<IFoodService>(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<FoodController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
    }

    [Fact]
    public async Task GetProfiles_SetsAapsParseableCursorETag()
    {
        var mills = new DateTimeOffset(2024, 3, 26, 12, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var projectionService = new Mock<IProfileProjectionService>();
        projectionService
            .Setup(s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Profile { Mills = mills } });
        projectionService
            .Setup(s => s.CountProfilesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var controller = CreateProfileController(projectionService);
        await controller.GetProfiles();

        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{mills}\"");
    }

    [Fact]
    public async Task GetProfiles_ReturnsEnvelopeDirectly_NotDoubleWrapped()
    {
        var projectionService = new Mock<IProfileProjectionService>();
        projectionService
            .Setup(s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Profile { Mills = 1 } });
        projectionService
            .Setup(s => s.CountProfilesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var controller = CreateProfileController(projectionService);
        var result = await controller.GetProfiles();

        var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
        var envelope = okResult.Value.Should()
            .BeOfType<V3Envelope<object>>()
            .Subject;
        envelope.Status.Should().Be(200);
        envelope.Result.Should().BeAssignableTo<IEnumerable<object>>().Which.Should().ContainSingle();
    }

    [Fact]
    public async Task GetEntry_ETagFollowsTheLastWrite_AndNotTheTimeOfTheReading()
    {
        var read = new DateTimeOffset(2024, 3, 26, 12, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var entries = new Mock<IEntryService>();
        entries
            .SetupSequence(s => s.GetEntryByIdAsync("abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Id = "abc", Mills = read, SrvModified = read + 1_000 })
            .ReturnsAsync(new Entry { Id = "abc", Mills = read, SrvModified = read + 60_000 });
        var controller = new EntriesController(
            Mock.Of<IDocumentProcessingService>(),
            entries.Object,
            NullLogger<EntriesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.GetEntry("abc");
        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{read + 1_000}\"");

        await controller.GetEntry("abc");
        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{read + 60_000}\"");
    }

    [Fact]
    public async Task GetProfileHistory_ReturnsThePage_AndSetsItsCursor()
    {
        var cursor = new DateTimeOffset(2024, 3, 26, 11, 55, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var older = new DateTimeOffset(2024, 3, 26, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var newer = new DateTimeOffset(2024, 3, 26, 12, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var projectionService = new Mock<IProfileProjectionService>();
        projectionService
            .Setup(s => s.GetProfilesModifiedSinceAsync(cursor, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModifiedSincePage<Profile>(
                [new Profile { SrvModified = older }, new Profile { SrvModified = newer }], newer));

        var controller = CreateProfileController(projectionService);
        var result = await controller.GetProfileHistory(cursor);

        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{newer}\"");

        var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
        var profiles = okResult.Value.Should().BeOfType<V3Envelope<object>>().Subject.Result
            .Should().BeAssignableTo<IEnumerable<JsonObject>>().Subject.ToList();

        // Ascending order matters: AAPS activates the LAST element of the page.
        profiles.Select(p => p["srvModified"]!.GetValue<long>()).Should().Equal(older, newer);
    }

    [Fact]
    public async Task GetProfileHistory_EmptyResult_EchoesRequestCursorInETag()
    {
        var cursor = new DateTimeOffset(2024, 3, 26, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var projectionService = new Mock<IProfileProjectionService>();
        projectionService
            .Setup(s => s.GetProfilesModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModifiedSincePage<Profile>([], null));

        var controller = CreateProfileController(projectionService);
        await controller.GetProfileHistory(cursor);

        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{cursor}\"");
    }

    [Fact]
    public async Task GetFoodHistory_EmptyResult_EchoesRequestCursorInETag()
    {
        var cursor = new DateTimeOffset(2024, 3, 26, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var foods = new Mock<IFoodRepository>();
        foods
            .Setup(f => f.GetFoodModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModifiedSincePage<Food>([], null));

        var controller = CreateFoodController(foods);
        await controller.GetFoodHistory(cursor);

        // AAPS's food loader throws when the ETag is missing, so an empty page must
        // still carry a parseable cursor.
        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{cursor}\"");
    }

    [Fact]
    public async Task GetFoodHistory_ReturnsThePage_AndAdvancesCursor()
    {
        var cursor = new DateTimeOffset(2024, 3, 26, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var modified = cursor + 300_000;

        var foods = new Mock<IFoodRepository>();
        foods
            .Setup(f => f.GetFoodModifiedSinceAsync(cursor, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModifiedSincePage<Food>([new Food { Name = "edited" }], modified));

        var controller = CreateFoodController(foods);
        var result = await controller.GetFoodHistory(cursor);

        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{modified}\"");

        var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
        var returned = okResult.Value.Should().BeOfType<V3Envelope<object>>().Subject.Result
            .Should().BeAssignableTo<IEnumerable<JsonObject>>().Subject.ToList();
        returned.Should().ContainSingle().Which["name"]!.GetValue<string>().Should().Be("edited");
    }

    [Fact]
    public async Task GetTreatment_SingleRecord_SetsAapsParseableCursorETag()
    {
        var mills = new DateTimeOffset(2024, 3, 26, 12, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var treatmentService = new Mock<ITreatmentService>();
        treatmentService
            .Setup(s => s.GetTreatmentByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { EventType = "Note", SrvModified = mills });

        var controller = new TreatmentsController(
            Mock.Of<IDocumentProcessingService>(),
            treatmentService.Object,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };

        await controller.GetTreatment("abc");

        controller.Response.Headers["ETag"].ToString().Should().Be($"W/\"{mills}\"");
    }
}
