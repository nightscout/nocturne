using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V1;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Xunit;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Tests.Controllers.V1;

[Trait("Category", "Unit")]
public class CountControllerTests
{
    private readonly Mock<IEntryService> _mockEntryService;
    private readonly Mock<ITreatmentService> _mockTreatmentService;
    private readonly Mock<IDeviceStatusService> _mockDeviceStatusService;
    private readonly Mock<IProfileProjectionService> _mockProfileProjectionService;
    private readonly Mock<IFoodRepository> _mockFoodRepository;
    private readonly Mock<IActivityService> _mockActivityService;
    private readonly Mock<ILogger<CountController>> _mockLogger;
    private readonly CountController _controller;

    public CountControllerTests()
    {
        _mockEntryService = new Mock<IEntryService>();
        _mockTreatmentService = new Mock<ITreatmentService>();
        _mockDeviceStatusService = new Mock<IDeviceStatusService>();
        _mockProfileProjectionService = new Mock<IProfileProjectionService>();
        _mockFoodRepository = new Mock<IFoodRepository>();
        _mockActivityService = new Mock<IActivityService>();
        _mockLogger = new Mock<ILogger<CountController>>();

        _controller = new CountController(
            _mockEntryService.Object,
            _mockTreatmentService.Object,
            _mockDeviceStatusService.Object,
            _mockProfileProjectionService.Object,
            _mockFoodRepository.Object,
            _mockActivityService.Object,
            TimeProvider.System,
            _mockLogger.Object
        );

        // CountGeneric resolves the required scope from the storage selector, so these delegation
        // tests need a scope set. Full access keeps them about delegation;
        // CountGeneric_RefusesAStorageOutsideTheGrant covers the refusal.
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = Scope.Normalize([Scope.FullAccess]);

        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    [Fact]
    public async Task CountGeneric_RefusesAStorageOutsideTheGrant()
    {
        // The route serves five collections, so an attribute could only OR across them and would
        // let a glucose-only grant learn a treatment row count.
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = Scope.Normalize([Scope.GlucoseRead]);
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var refused = await _controller.CountGeneric("treatments");

        refused.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _mockTreatmentService.Verify(
            s => s.CountTreatmentsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        var allowed = await _controller.CountGeneric("entries");
        allowed.Result.Should().NotBeOfType<ObjectResult>();
    }

    [Fact]
    public async Task CountEntries_DelegatesToEntryService()
    {
        // Arrange
        var find = "{\"type\":\"sgv\",\"date\":{\"$gte\":1}}";
        var type = "sgv";
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(find, type, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42L);

        // Act
        var result = await _controller.CountEntries(find, type);

        // Assert
        Rows(result).Should().ContainSingle().Which.Count.Should().Be(42L);

        _mockEntryService.Verify(
            s => s.CountEntriesAsync(find, type, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task CountGeneric_Entries_DelegatesToEntryService()
    {
        // Arrange
        var find = "{\"dateString\":{\"$gte\":\"2024-01-01\"}}";
        var type = "mbg";
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(find, type, It.IsAny<CancellationToken>()))
            .ReturnsAsync(7L);

        // Act
        var result = await _controller.CountGeneric("entries", find, type);

        // Assert
        Rows(result).Should().ContainSingle().Which.Count.Should().Be(7L);

        _mockEntryService.Verify(
            s => s.CountEntriesAsync(find, type, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    [InlineData("activity")]
    public async Task CountGeneric_NoMatch_AnswersNoRow(string storage)
    {
        var result = await _controller.CountGeneric(storage);

        Rows(result).Should().BeEmpty();
    }

    [Fact]
    public async Task CountEvery_NoMatch_AnswersNoRow()
    {
        Rows(await _controller.CountEntries()).Should().BeEmpty();
        Rows(await _controller.CountTreatments()).Should().BeEmpty();
        Rows(await _controller.CountDeviceStatus()).Should().BeEmpty();
        Rows(await _controller.CountActivity()).Should().BeEmpty();
    }

    [Fact]
    public async Task CountEvery_Match_AnswersOneGroupRow()
    {
        _mockTreatmentService
            .Setup(s => s.CountTreatmentsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3L);
        _mockDeviceStatusService
            .Setup(s => s.CountDeviceStatusesAsync(It.Is<FindQuery>(q => !q.HasFieldFilters), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);
        _mockActivityService
            .Setup(s => s.CountActivitiesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5L);
        _mockProfileProjectionService
            .Setup(s => s.CountProfilesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(6L);
        _mockFoodRepository
            .Setup(s => s.CountFoodAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(8L);

        Rows(await _controller.CountTreatments()).Should().ContainSingle().Which.Count.Should().Be(3L);
        Rows(await _controller.CountDeviceStatus()).Should().ContainSingle().Which.Count.Should().Be(4L);
        Rows(await _controller.CountActivity()).Should().ContainSingle().Which.Count.Should().Be(5L);
        Rows(await _controller.CountGeneric("treatments")).Should().ContainSingle().Which.Count.Should().Be(3L);
        Rows(await _controller.CountGeneric("devicestatus")).Should().ContainSingle().Which.Count.Should().Be(4L);
        Rows(await _controller.CountGeneric("activity")).Should().ContainSingle().Which.Count.Should().Be(5L);
        Rows(await _controller.CountGeneric("profile")).Should().ContainSingle().Which.Count.Should().Be(6L);
        Rows(await _controller.CountGeneric("food")).Should().ContainSingle().Which.Count.Should().Be(8L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountEntries_FieldFilteredFindWithNoDate_CountsTheLastFourDays(bool generic)
    {
        const string find = "{\"sgv\":{\"$gte\":100}}";
        string? counted = null;
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string? asked, string? _, CancellationToken _) => counted = asked)
            .ReturnsAsync(1L);
        var oldest = DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeMilliseconds();

        _ = generic ? await _controller.CountGeneric("entries", find) : await _controller.CountEntries(find);

        FindQuery.Parse(counted).FromMills.Should().BeGreaterThanOrEqualTo(oldest);
    }

    [Fact]
    public async Task CountEntries_BracketedFind_ReachesTheStore()
    {
        const string queryString = "find[type]=sgv&find[sgv][$gte]=100&find[date][$gte]=1";
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?" + queryString);
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(queryString, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2L);

        var result = await _controller.CountEntries(find: null);

        Rows(result).Should().ContainSingle().Which.Count.Should().Be(2L);
    }

    [Fact]
    public async Task CountGeneric_Entries_BracketedFind_ReachesTheStore()
    {
        const string queryString = "find%5Btype%5D=mbg&find%5Bdate%5D%5B$gte%5D=1";
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?" + queryString);
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(queryString, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);

        var result = await _controller.CountGeneric("entries", find: null);

        Rows(result).Should().ContainSingle().Which.Count.Should().Be(1L);
    }

    [Theory]
    [InlineData("food")]
    [InlineData("activity")]
    public async Task CountGeneric_BracketedFind_ReachesTheStorage(string storage)
    {
        const string queryString = "find[category]=synthetic";
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?" + queryString);
        _mockFoodRepository
            .Setup(s => s.CountFoodAsync(queryString, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2L);
        _mockActivityService
            .Setup(s => s.CountActivitiesAsync(queryString, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2L);

        var result = await _controller.CountGeneric(storage, find: null);

        Rows(result).Should().ContainSingle().Which.Count.Should().Be(2L);
    }

    [Fact]
    public async Task CountActivity_BracketedFind_ReachesTheService()
    {
        const string queryString = "find[type]=exercise";
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?" + queryString);
        _mockActivityService
            .Setup(s => s.CountActivitiesAsync(queryString, It.IsAny<CancellationToken>()))
            .ReturnsAsync(3L);

        Rows(await _controller.CountActivity(find: null)).Should().ContainSingle().Which.Count.Should().Be(3L);
    }

    [Fact]
    public async Task CountGeneric_Food_FindOnAFieldTheCollectionLacks_AnswersBadRequest()
    {
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?find[bogus]=1");

        var result = await _controller.CountGeneric("food", find: null);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _mockFoodRepository.Verify(
            s => s.CountFoodAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountActivity_FindWhoseKeysTheParserCannotRead_AnswersBadRequest(bool viaGenericRoute)
    {
        _controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?find[]=1");

        var result = viaGenericRoute
            ? await _controller.CountGeneric("activity", find: null)
            : await _controller.CountActivity(find: null);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _mockActivityService.Verify(
            s => s.CountActivitiesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void LegacyCountResult_SerializesAsTheAggregateRow()
    {
        var options = NightscoutJsonOptions.Create();

        JsonSerializer.Serialize(new[] { new LegacyCountResult { Count = 1 } }, options)
            .Should().Be("""[{"_id":null,"count":1}]""");
        JsonSerializer.Serialize(Array.Empty<LegacyCountResult>(), options).Should().Be("[]");
    }

    [Fact]
    public async Task CountEntries_StoreFailure_TheExceptionEscapes()
    {
        _mockEntryService
            .Setup(s => s.CountEntriesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("synthetic"));

        await FluentActions.Awaiting(() => _controller.CountEntries())
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => _controller.CountGeneric("entries"))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CountDeviceStatus_BracketedFind_BoundsTheCount()
    {
        _controller.ControllerContext.HttpContext.Request.QueryString =
            new QueryString("?find[created_at][$gte]=2026-01-01T00:00:00Z&find[created_at][$lt]=2026-01-02T00:00:00Z");
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var to = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - 1;
        _mockDeviceStatusService
            .Setup(s => s.CountDeviceStatusesAsync(
                It.Is<FindQuery>(q => q.FromMills == from && q.ToMills == to), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);

        Rows(await _controller.CountDeviceStatus(find: null)).Should().ContainSingle().Which.Count.Should().Be(2L);
        Rows(await _controller.CountGeneric("devicestatus", find: null)).Should().ContainSingle().Which.Count.Should().Be(2L);
    }

    [Fact]
    public async Task CountDeviceStatus_JsonFind_BoundsTheCount()
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        _mockDeviceStatusService
            .Setup(s => s.CountDeviceStatusesAsync(
                It.Is<FindQuery>(q => q.FromMills == from && q.ToMills == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var result = await _controller.CountDeviceStatus("{\"created_at\":{\"$gte\":\"2026-01-01T00:00:00Z\"}}");

        Rows(result).Should().ContainSingle().Which.Count.Should().Be(1L);
    }

    /// <summary>
    /// A count that names no date covers four days, one with no find included, and one that names its own
    /// collection's date, or an id, does not.
    /// </summary>
    [Theory]
    [InlineData("entries", "", true)]
    [InlineData("entries", "find[sgv][$gte]=100", true)]
    [InlineData("entries", "find[created_at][$gte]=2026-01-01", true)]
    [InlineData("entries", "find[date][$gte]=1", false)]
    [InlineData("entries", "find[dateString][$gte]=2026-01-01", false)]
    [InlineData("entries", "find[_id]=5f8d0c1e8a7b4c3d9e5f0001", false)]
    [InlineData("treatments", "", true)]
    [InlineData("treatments", "find[eventType]=Note", true)]
    [InlineData("treatments", "find[created_at][$gte]=2026-01-01", false)]
    [InlineData("treatments", "find[_id]=5f8d0c1e8a7b4c3d9e5f0001", false)]
    [InlineData("devicestatus", "", true)]
    [InlineData("devicestatus", "find[device]=synthetic", true)]
    [InlineData("devicestatus", "find[created_at][$gte]=2026-01-01", false)]
    [InlineData("devicestatus", "find[_id]=5f8d0c1e8a7b4c3d9e5f0001", false)]
    public async Task Count_ThatNamesNoDate_CoversFourDaysWithNoUpperEnd(string storage, string find, bool windowed)
    {
        var now = new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);
        var passed = new List<FindQuery>();
        _mockEntryService.Setup(s => s.CountEntriesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string? f, string? _, CancellationToken _) => passed.Add(FindQuery.Parse(f)));
        _mockTreatmentService.Setup(s => s.CountTreatmentsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string? f, CancellationToken _) => passed.Add(FindQuery.Parse(f)));
        _mockDeviceStatusService.Setup(s => s.CountDeviceStatusesAsync(It.IsAny<FindQuery>(), It.IsAny<CancellationToken>()))
            .Callback((FindQuery f, CancellationToken _) => passed.Add(f));
        var controller = new CountController(
            _mockEntryService.Object, _mockTreatmentService.Object, _mockDeviceStatusService.Object,
            _mockProfileProjectionService.Object, _mockFoodRepository.Object, _mockActivityService.Object,
            new FakeTimeProvider(now), _mockLogger.Object)
        {
            ControllerContext = _controller.ControllerContext,
        };
        controller.HttpContext.Request.QueryString = new QueryString("?" + find);

        await controller.CountGeneric(storage);
        await (storage switch
        {
            "entries" => controller.CountEntries(),
            "treatments" => controller.CountTreatments(),
            _ => controller.CountDeviceStatus(),
        });

        passed.Should().HaveCount(2);
        passed.Should().OnlyContain(f => (f.FromMills == now.AddDays(-4).ToUnixTimeMilliseconds()) == windowed);
        if (windowed)
            passed.Should().OnlyContain(f => f.ToMills == null);
    }

    private static LegacyCountResult[] Rows(ActionResult<LegacyCountResult[]> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<LegacyCountResult[]>().Subject;
}
