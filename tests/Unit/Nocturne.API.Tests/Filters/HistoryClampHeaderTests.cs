using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Filters;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Filters;

/// <summary>A v3 read says when it covers the last 24 hours only, which the bridge asks before it relays a collection.</summary>
[Trait("Category", "Unit")]
public class HistoryClampHeaderTests
{
    private const string Header = "X-Nocturne-History-Clamped";

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "")]
    public void A_read_of_the_last_day_is_marked(bool clamped, string expected)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(Mock.Of<ICategoryReadContext>(c => c.IsHistoryClamped == clamped))
                .BuildServiceProvider(),
        };
        var context = new ResultExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), [], new OkResult(), new object());

        new HistoryClampHeaderAttribute().OnResultExecuting(context);

        http.Response.Headers[Header].ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(typeof(EntriesController))]
    [InlineData(typeof(TreatmentsController))]
    [InlineData(typeof(DeviceStatusController))]
    [InlineData(typeof(ProfileController))]
    [InlineData(typeof(FoodController))]
    [InlineData(typeof(SettingsController))]
    public void Every_collection_of_the_storage_namespace_marks_its_reads(Type controller) =>
        controller.GetCustomAttribute<HistoryClampHeaderAttribute>(inherit: true).Should().NotBeNull();
}
