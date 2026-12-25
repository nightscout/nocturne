using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

/// <summary>An alert's in-app notification shows the reading in the units the person who gets it reads.</summary>
[Trait("Category", "Unit")]
public class InAppProviderUnitsTests
{
    private static readonly Guid Recipient = Guid.Parse("0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");

    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<ITenantGlucoseUnits> _site = new();

    private async Task<string?> SubtitleAsync(decimal? mgdl = 54m, decimal? rate = -3.5m)
    {
        string? subtitle = null;
        var notifications = new Mock<IInAppNotificationService>();
        notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(),
                It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(i => subtitle = (string?)i.Arguments[7]));
        var payload = new AlertPayload
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Low glucose",
            GlucoseValue = mgdl,
            Trend = null,
            TrendRate = rate,
            ReadingTimestamp = DateTime.UnixEpoch,
            ExcursionId = Guid.NewGuid(),
            InstanceId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            SubjectName = "Test",
            ActiveExcursionCount = 1,
            Severity = AlertRuleSeverity.Critical,
        };

        var sent = await new InAppProvider(
                notifications.Object, NullLogger<InAppProvider>.Instance, new SubjectGlucoseUnits(_subjects.Object, _site.Object))
            .SendAsync(Recipient.ToString(), payload, CancellationToken.None);

        sent.Should().BeTrue();
        return subtitle;
    }

    private void SiteReads(string units) =>
        _site.Setup(s => s.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(units);

    private void RecipientReads(string? units) =>
        _subjects.Setup(s => s.GetAsync(Recipient, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectRecord(
                Recipient, "test", "test", null, null, null, true, false, false, SubjectKind.Local, false, "approved", null, null,
                new UserDisplayPreferences { GlucoseUnits = units }.Serialize(), null, DateTime.UnixEpoch, DateTime.UnixEpoch, null, []));

    [Theory]
    [InlineData(GlucoseUnitDefaults.Mmol, null, "3.0 mmol/L ↓↓")]
    [InlineData(GlucoseUnitDefaults.MgDl, null, "54 ↓↓")]
    [InlineData(GlucoseUnitDefaults.MgDl, GlucoseUnitDefaults.Mmol, "3.0 mmol/L ↓↓")]
    [InlineData(GlucoseUnitDefaults.Mmol, GlucoseUnitDefaults.MgDl, "54 ↓↓")]
    public async Task The_reading_is_in_the_recipients_units_and_without_a_choice_in_the_sites(
        string site, string? recipient, string expected)
    {
        SiteReads(site);
        RecipientReads(recipient);

        (await SubtitleAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task A_reading_in_mmol_keeps_its_decimal_point_and_needs_no_arrow()
    {
        SiteReads(GlucoseUnitDefaults.Mmol);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            (await SubtitleAsync(rate: null)).Should().Be("3.0 mmol/L");
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task An_alert_whose_recipients_units_cannot_be_read_is_sent_with_the_unit_it_shows()
    {
        SiteReads(GlucoseUnitDefaults.Mmol);
        _subjects.Setup(s => s.GetAsync(Recipient, It.IsAny<CancellationToken>())).ThrowsAsync(new NpgsqlException("down"));

        (await SubtitleAsync()).Should().Be("54 mg/dL ↓↓");
    }

    [Fact]
    public async Task An_alert_without_a_reading_shows_none()
    {
        SiteReads(GlucoseUnitDefaults.Mmol);

        (await SubtitleAsync(mgdl: null)).Should().BeNull();
    }

    /// <summary>Without it every reader gets mg/dL, and nothing else says so.</summary>
    [Fact]
    public void The_API_registers_the_units_the_provider_reads()
    {
        var services = new ServiceCollection();
        services.AddAuthenticationAndIdentity(new ConfigurationBuilder().Build());

        services.Should().Contain(s => s.ServiceType == typeof(SubjectGlucoseUnits) && s.Lifetime == ServiceLifetime.Scoped);
    }
}
