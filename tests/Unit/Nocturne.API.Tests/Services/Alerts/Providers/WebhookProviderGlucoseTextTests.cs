using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

/// <summary>
/// A webhook gets the glucose as text in the units of the member who added it, beside a number that stays
/// in mg/dL.
/// </summary>
[Trait("Category", "Unit")]
public class WebhookProviderGlucoseTextTests
{
    private static readonly Guid Adder = Guid.Parse("0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");

    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<ITenantGlucoseUnits> _site = new();
    private readonly WebhookTestHarness.CapturingWebhookHandler _handler = new();
    private readonly FakeTimeProvider _clock = new();

    private WebhookProvider Provider() => new(
        WebhookTestHarness.Sender(_handler), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance,
        new SubjectGlucoseUnits(_subjects.Object, _site.Object), _clock);

    private async Task<JsonElement> SentAsync(Guid? addedBy, decimal? mgdl = 61m, SensorRangeSide? side = null)
    {
        await Provider().SendAsync(WebhookTestHarness.Url, null, Payload(mgdl, side), addedBy, CancellationToken.None);
        return JsonDocument.Parse(_handler.CapturedBody!).RootElement;
    }

    private void Reads(string site, string? adder)
    {
        _site.Setup(s => s.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(site);
        _subjects.Setup(s => s.GetAsync(Adder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectRecord(
                Adder, "test", "test", null, null, null, true, false, false, SubjectKind.Local, false, "approved", null, null,
                new UserDisplayPreferences { GlucoseUnits = adder }.Serialize(), null, DateTime.UnixEpoch, DateTime.UnixEpoch, null, []));
    }

    [Theory]
    [InlineData(GlucoseUnitDefaults.MgDl, GlucoseUnitDefaults.Mmol, true, "3.4 mmol/L")]
    [InlineData(GlucoseUnitDefaults.Mmol, GlucoseUnitDefaults.MgDl, true, "61 mg/dL")]
    [InlineData(GlucoseUnitDefaults.Mmol, null, true, "3.4 mmol/L")]
    [InlineData(GlucoseUnitDefaults.Mmol, GlucoseUnitDefaults.MgDl, false, "3.4 mmol/L")]
    [InlineData(GlucoseUnitDefaults.MgDl, GlucoseUnitDefaults.Mmol, false, "61 mg/dL")]
    public async Task The_text_is_in_the_units_of_who_added_the_webhook_else_of_the_site(
        string site, string? adder, bool stored, string expected)
    {
        Reads(site, adder);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var sent = await SentAsync(stored ? Adder : null);

            sent.GetProperty("GlucoseText").GetString().Should().Be(expected);
            sent.GetProperty("GlucoseValue").GetDecimal().Should().Be(61m);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(SensorRangeSide.Below, "LOW")]
    [InlineData(SensorRangeSide.Above, "HIGH")]
    public async Task Past_the_sensors_range_the_text_is_no_number(SensorRangeSide side, string expected)
    {
        Reads(GlucoseUnitDefaults.Mmol, null);

        (await SentAsync(Adder, 39m, side)).GetProperty("GlucoseText").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task Without_a_value_there_is_no_text()
    {
        Reads(GlucoseUnitDefaults.Mmol, null);

        (await SentAsync(Adder, mgdl: null)).TryGetProperty("GlucoseText", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Units_that_cannot_be_read_do_not_stop_the_alert()
    {
        Reads(GlucoseUnitDefaults.Mmol, GlucoseUnitDefaults.Mmol);
        _subjects.Setup(s => s.GetAsync(Adder, It.IsAny<CancellationToken>())).ThrowsAsync(new NpgsqlException("down"));

        (await SentAsync(Adder)).GetProperty("GlucoseText").GetString().Should().Be("61 mg/dL");
    }

    [Fact]
    public async Task Units_that_take_too_long_to_read_do_not_hold_the_alert()
    {
        _subjects.Setup(s => s.GetAsync(Adder, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            });

        var sent = SentAsync(Adder);
        sent.IsCompleted.Should().BeFalse();
        _clock.Advance(WebhookProvider.UnitsLimit);

        (await sent.WaitAsync(TimeSpan.FromSeconds(30))).GetProperty("GlucoseText").GetString().Should().Be("61 mg/dL");
    }

    /// <summary>Its users take it as optional, so without the registration no webhook hears of an end.</summary>
    [Fact]
    public void The_API_registers_the_follow_ups()
    {
        var services = new ServiceCollection();
        services.AddAlertingAndMonitoring(new ConfigurationBuilder().Build());

        services.Should().Contain(s => s.ServiceType == typeof(IWebhookFollowUps) && s.Lifetime == ServiceLifetime.Scoped);
    }

    private static AlertPayload Payload(decimal? mgdl, SensorRangeSide? side) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Low",
        Severity = AlertRuleSeverity.Warning,
        TenantId = Guid.Empty,
        GlucoseValue = mgdl,
        OutsideSensorRange = side,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UnixEpoch,
        SubjectName = "Subject",
        ExcursionId = Guid.Empty,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 1,
    };
}
