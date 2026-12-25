using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// The read side of <see cref="StateSpanWriteScopeTests"/>: the list and by-id reads narrow to the
/// categories the caller may read, and each per-category route declares its category's read scope.
/// </summary>
/// <seealso cref="StateSpanReadScopeGuard"/>
public class StateSpanReadScopeTests
{
    [Theory]
    [InlineData(StateSpanCategory.PumpMode, Scope.DevicesRead)]
    [InlineData(StateSpanCategory.PumpConnectivity, Scope.DevicesRead)]
    [InlineData(StateSpanCategory.DataExclusion, Scope.GlucoseRead)]
    [InlineData(StateSpanCategory.Override, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.Exercise, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.Illness, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.Travel, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.TemporaryTarget, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.Motion, Scope.TreatmentsRead)]
    [InlineData(StateSpanCategory.Profile, Scope.TherapyRead)]
    public void EveryCategory_IsReadByItsDataCategoryScope(StateSpanCategory category, string expected)
    {
        StateSpanReadScopeGuard.RequiredReadScope(category).Should().Be(expected);
    }

    [Fact]
    public void EveryEnumMember_IsClassified()
    {
        Enum.GetValues<StateSpanCategory>()
            .Should().OnlyContain(c => StateSpanReadScopeGuard.CategoryReadScopes.ContainsKey(c));
    }

    [Theory]
    [InlineData(nameof(StateSpansController.GetPumpModes), StateSpanCategory.PumpMode)]
    [InlineData(nameof(StateSpansController.GetConnectivity), StateSpanCategory.PumpConnectivity)]
    [InlineData(nameof(StateSpansController.GetOverrides), StateSpanCategory.Override)]
    [InlineData(nameof(StateSpansController.GetTemporaryTargets), StateSpanCategory.TemporaryTarget)]
    [InlineData(nameof(StateSpansController.GetExercise), StateSpanCategory.Exercise)]
    [InlineData(nameof(StateSpansController.GetIllness), StateSpanCategory.Illness)]
    [InlineData(nameof(StateSpansController.GetTravel), StateSpanCategory.Travel)]
    [InlineData(nameof(StateSpansController.GetActivities), StateSpanCategory.Exercise)]
    public void EveryCategoryRoute_DeclaresItsCategorysReadScope(string action, StateSpanCategory category)
    {
        typeof(StateSpansController).GetMethod(action)!
            .GetCustomAttribute<RequireScopeAttribute>()!
            .Scopes.Should().Equal(StateSpanReadScopeGuard.RequiredReadScope(category));
    }

    [Fact]
    public async Task TheList_AsksOnlyForTheCategoriesTheCallerReads()
    {
        var service = new Mock<IStateSpanService>();
        var controller = Build(service, Scope.DevicesRead);

        await controller.GetStateSpans();

        service.Verify(s => s.GetStateSpansInCategoriesAsync(
            It.Is<IReadOnlyCollection<StateSpanCategory>>(c =>
                c.Count == 2
                && c.Contains(StateSpanCategory.PumpMode)
                && c.Contains(StateSpanCategory.PumpConnectivity)),
            null, null, null, null, null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once());
        service.Verify(s => s.CountStateSpansInCategoriesAsync(
            It.Is<IReadOnlyCollection<StateSpanCategory>>(c => c.Count == 2),
            null, null, null, null, null, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task TheList_NamesTheCategoriesItLeftOut()
    {
        var page = await ListAsync(null, Scope.DevicesRead, Scope.GlucoseRead);

        page.OmittedCategories.Should().BeEquivalentTo(
            Enum.GetValues<StateSpanCategory>().Except(
            [
                StateSpanCategory.PumpMode, StateSpanCategory.PumpConnectivity, StateSpanCategory.DataExclusion,
            ]));
    }

    [Fact]
    public async Task TheList_ForACallerWithEveryScope_LeftNothingOut()
    {
        (await ListAsync(null, Scope.DevicesRead, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead))
            .OmittedCategories.Should().BeEmpty();
        (await ListAsync(null, Scope.FullAccess)).OmittedCategories.Should().BeEmpty();
    }

    [Fact]
    public async Task TheList_OfOneCategory_LeftNothingOut()
    {
        (await ListAsync(StateSpanCategory.PumpMode, Scope.DevicesRead)).OmittedCategories.Should().BeEmpty();
    }

    [Fact]
    public async Task TheList_KeepsThePageAndAddsTheLeftOutCategoriesByName()
    {
        var page = await ListAsync(null, Scope.DevicesRead, Scope.GlucoseRead, Scope.TreatmentsRead);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(page, JsonSerializerOptions.Web));
        json.RootElement.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Array);
        json.RootElement.GetProperty("pagination").GetProperty("limit").GetInt32().Should().Be(100);
        json.RootElement.GetProperty("omittedCategories").EnumerateArray().Select(e => e.GetString())
            .Should().Equal(nameof(StateSpanCategory.Profile));
    }

    private static async Task<StateSpanPage> ListAsync(StateSpanCategory? category, params string[] scopes) =>
        (await Build(new Mock<IStateSpanService>(), scopes).GetStateSpans(category: category))
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<StateSpanPage>().Subject;

    [Fact]
    public async Task TheList_RefusesACategoryTheCallerCannotRead()
    {
        var service = new Mock<IStateSpanService>(MockBehavior.Strict);
        var controller = Build(service, Scope.TreatmentsRead);

        var result = await controller.GetStateSpans(category: StateSpanCategory.PumpMode);

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task TheOpenSpans_AreThoseTheCallerCanRead_AndSayWhetherItCanEndThem()
    {
        var now = new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero);
        var service = new Mock<IStateSpanService>();
        service.Setup(s => s.GetOpenAtAsync(It.IsAny<StateSpanCategory>(), now.UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpanCategory category, DateTime at, CancellationToken _) =>
            [
                new StateSpan { Id = $"{category}-old", Category = category, StartTimestamp = at.AddHours(-24).AddMilliseconds(-1) },
                new StateSpan { Id = $"{category}-day", Category = category, StartTimestamp = at.AddHours(-24) },
            ]);
        async Task<IEnumerable<(string?, bool, bool)>> OpenAsync(params string[] scopes)
        {
            var result = await Build(service, scopes).GetOpenStateSpans(new FixedTime(now), CancellationToken.None);
            return ((OpenStateSpan[])((OkObjectResult)result.Result!).Value!).Select(s => (s.Id, s.EndUnknown, s.CanEnd));
        }

        (await OpenAsync(Scope.TreatmentsReadWrite)).Should().Equal(("Exercise-day", false, true), ("Exercise-old", true, true));
        (await OpenAsync(Scope.DevicesRead)).Should().Equal(
            ("PumpConnectivity-day", false, false), ("PumpConnectivity-old", true, false));
        (await OpenAsync(Scope.AlertsRead)).Should().BeEmpty();
        (await OpenAsync(Scope.TreatmentsReadWrite, Scope.DevicesRead)).Should().HaveCount(4)
            .And.OnlyContain(s => s.Item3 == s.Item1!.StartsWith("Exercise"));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ById_HidesASpanOfACategoryTheCallerCannotRead()
    {
        var service = new Mock<IStateSpanService>();
        service.Setup(s => s.GetStateSpanByIdAsync("span", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Id = "span", Category = StateSpanCategory.PumpMode });

        (await Build(service, Scope.TreatmentsRead).GetStateSpan("span"))
            .Result.Should().BeOfType<NotFoundResult>();
        (await Build(service, Scope.DevicesRead).GetStateSpan("span"))
            .Result.Should().BeOfType<OkObjectResult>();
    }

    private static StateSpansController Build(Mock<IStateSpanService> service, params string[] scopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(scopes);
        return new StateSpansController(service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
