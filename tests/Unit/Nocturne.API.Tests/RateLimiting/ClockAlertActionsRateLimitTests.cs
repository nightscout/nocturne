using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Extensions;
using Xunit;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>
/// A press on a clock face changes an alarm for everyone, so the acknowledge and snooze actions have
/// a bucket of their own per face, far below the polling budget the face's reads share.
/// </summary>
[Trait("Category", "Unit")]
public class ClockAlertActionsRateLimitTests
{
    [Fact]
    public void EveryPostOnAClockFacesAlerts_ButTheReceipt_CarriesThePressPolicy()
    {
        var posts = typeof(ClockFaceAlertsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpPostAttribute>().Any())
            .ToDictionary(m => m.Name, m => m.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);

        posts.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            [nameof(ClockFaceAlertsController.MarkClockAlertSeen)] = null,
            [nameof(ClockFaceAlertsController.AcknowledgeClockAlert)] = ServiceRegistrationExtensions.ClockAlertActionsRateLimitPolicy,
            [nameof(ClockFaceAlertsController.SnoozeClockAlert)] = ServiceRegistrationExtensions.ClockAlertActionsRateLimitPolicy,
        });
        typeof(ClockFaceAlertsController).GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName
            .Should().Be(ServiceRegistrationExtensions.NoAccountAlertsRateLimitPolicy, "the reads and the receipt keep the polling budget");
    }

    [Fact]
    public void EachClockFaceOfAHost_HasItsOwnWindow_InEverySpelling()
    {
        var id = Guid.NewGuid();

        Key("Kitchen.Example.com", id.ToString()).Should().Be(Key("kitchen.example.com", id.ToString("B").ToUpperInvariant()));
        Key("kitchen.example.com", id.ToString()).Should().NotBe(Key("kitchen.example.com", Guid.NewGuid().ToString()));
        Key("kitchen.example.com", id.ToString()).Should().NotBe(Key("other.example.com", id.ToString()));
    }

    [Fact]
    public void TheCallersCredentialAndAddress_AreNotPartOfTheKey()
    {
        var id = Guid.NewGuid().ToString();
        var plain = Request("t.example.com", id);
        var other = Request("t.example.com", id);
        other.Request.Headers.Authorization = "Bearer one";
        other.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.2");

        ServiceRegistrationExtensions.ClockAlertActionsPartitionKey(other)
            .Should().Be(ServiceRegistrationExtensions.ClockAlertActionsPartitionKey(plain),
                "every screen showing a face shares its presses");
    }

    private static string Key(string host, string id) =>
        ServiceRegistrationExtensions.ClockAlertActionsPartitionKey(Request(host, id));

    private static DefaultHttpContext Request(string host, string id)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Request.Host = new HostString(host);
        context.Request.RouteValues["id"] = id;
        return context;
    }
}
