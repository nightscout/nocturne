using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Chat;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Chat;

/// <summary>A chat message is written in its reader's units and clock and the site's time zone, and none can stop it.</summary>
[Trait("Category", "Unit")]
public class ChatDisplaysTests
{
    private static readonly Guid Reader = Guid.Parse("0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");

    private static readonly Guid SiteId = Guid.Parse("0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c");

    private readonly Mock<ISubjectRepository> _subjects = new();

    internal static SubjectRecord Member(Guid id, string? units, string? timeFormat = null) => new(
        id, "test", "test", null, null, null, true, false, false, SubjectKind.Local, false, "approved", null, null,
        new UserDisplayPreferences { GlucoseUnits = units, TimeFormat = timeFormat }.Serialize(), null, DateTime.UnixEpoch, DateTime.UnixEpoch, null, []);

    internal static ChatDisplays Over(
        Mock<ISubjectRepository> subjects, string site, string? zone, string? ownerTimeFormat = null)
    {
        var siteUnits = new Mock<ITenantGlucoseUnits>();
        siteUnits.Setup(s => s.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(site);
        siteUnits.Setup(s => s.UsesMmolAsync(It.IsAny<CancellationToken>())).ReturnsAsync(site == GlucoseUnitDefaults.Mmol);
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(zone);
        return Over(subjects.Object, siteUnits.Object, therapy.Object, OwnerReads(ownerTimeFormat));
    }

    private static ITenantAppearanceReader OwnerReads(string? timeFormat)
    {
        var appearance = new Mock<ITenantAppearanceReader>();
        appearance.Setup(a => a.GetTenantAppearanceAsync(SiteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserDisplayPreferences { TimeFormat = timeFormat });
        return appearance.Object;
    }

    private static ChatDisplays Over(
        ISubjectRepository subjects, ITenantGlucoseUnits site, ITherapySettingsResolver therapy,
        ITenantAppearanceReader appearance, TimeProvider? time = null) =>
        new(
            new SubjectGlucoseUnits(subjects, site), site, therapy,
            new SubjectTimeFormat(subjects, appearance, Mock.Of<ITenantAccessor>(t => t.TenantId == SiteId)),
            time ?? TimeProvider.System, NullLogger<ChatDisplays>.Instance);

    [Theory]
    [InlineData(GlucoseUnitDefaults.Mmol, GlucoseUnitDefaults.MgDl, GlucoseUnit.MgDl)]
    [InlineData(GlucoseUnitDefaults.MgDl, GlucoseUnitDefaults.Mmol, GlucoseUnit.Mmol)]
    [InlineData(GlucoseUnitDefaults.Mmol, null, GlucoseUnit.Mmol)]
    public async Task A_member_reads_their_own_units_and_without_a_choice_the_sites(
        string site, string? own, GlucoseUnit expected)
    {
        _subjects.Setup(s => s.GetAsync(Reader, It.IsAny<CancellationToken>())).ReturnsAsync(Member(Reader, own));

        (await Over(_subjects, site, null).ResolveAsync(Reader, CancellationToken.None))
            .GlucoseUnits.Should().Be(expected);
    }

    [Theory]
    [InlineData(GlucoseUnitDefaults.Mmol, GlucoseUnit.Mmol)]
    [InlineData(GlucoseUnitDefaults.MgDl, GlucoseUnit.MgDl)]
    public async Task A_reader_who_is_not_known_gets_the_sites_units(string site, GlucoseUnit expected) =>
        (await Over(_subjects, site, null).ResolveAsync(null, CancellationToken.None))
            .GlucoseUnits.Should().Be(expected);

    [Theory]
    [InlineData("America/New_York", "America/New_York")]
    [InlineData("AUS Eastern Standard Time", "Australia/Sydney")]
    [InlineData("ETC/GMT-2", "Etc/GMT-2")]
    [InlineData("Not/AZone", null)]
    [InlineData(null, null)]
    public async Task The_zone_is_an_id_the_bot_can_read_or_none(string? stored, string? expected) =>
        (await Over(_subjects, GlucoseUnitDefaults.MgDl, stored).ResolveAsync(null, CancellationToken.None))
            .TimeZone.Should().Be(expected);

    [Theory]
    [InlineData("12", "24", TimeFormatPreference.TwentyFourHour)]
    [InlineData("24", "12", TimeFormatPreference.TwelveHour)]
    [InlineData("24", null, TimeFormatPreference.TwentyFourHour)]
    [InlineData(null, null, null)]
    public async Task A_member_reads_their_own_clock_and_without_a_choice_the_owners(
        string? owner, string? own, TimeFormatPreference? expected)
    {
        _subjects.Setup(s => s.GetAsync(Reader, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Member(Reader, null, own));

        (await Over(_subjects, GlucoseUnitDefaults.MgDl, null, owner).ResolveAsync(Reader, CancellationToken.None))
            .TimeFormat.Should().Be(expected);
    }

    [Theory]
    [InlineData("24", TimeFormatPreference.TwentyFourHour)]
    [InlineData("12", TimeFormatPreference.TwelveHour)]
    [InlineData(null, null)]
    public async Task A_reader_who_is_not_known_gets_the_owners_clock(string? owner, TimeFormatPreference? expected) =>
        (await Over(_subjects, GlucoseUnitDefaults.MgDl, null, owner).ResolveAsync(null, CancellationToken.None))
            .TimeFormat.Should().Be(expected);

    [Fact]
    public async Task A_failed_read_falls_back_and_does_not_stop_the_message()
    {
        var site = new Mock<ITenantGlucoseUnits>();
        site.Setup(s => s.UsesMmolAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new NpgsqlException("down"));
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        var appearance = new Mock<ITenantAppearanceReader>();
        appearance.Setup(a => a.GetTenantAppearanceAsync(SiteId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("down"));

        (await Over(_subjects.Object, site.Object, therapy.Object, appearance.Object).ResolveAsync(null, CancellationToken.None))
            .Should().Be(new ChatDisplay { GlucoseUnits = GlucoseUnit.MgDl, TimeZone = null, TimeFormat = null });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_read_that_does_not_answer_holds_the_message_no_longer_than_the_limit(bool unitsHang, bool zoneHangs)
    {
        static async Task<T> Never<T>(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }

        var clock = new FakeTimeProvider();
        var site = new Mock<ITenantGlucoseUnits>();
        site.Setup(s => s.UsesMmolAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => unitsHang ? Never<bool>(ct) : Task.FromResult(true));
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .Returns((string? _, CancellationToken ct) =>
                zoneHangs ? Never<string?>(ct) : Task.FromResult<string?>("Europe/London"));
        var appearance = new Mock<ITenantAppearanceReader>();
        appearance.Setup(a => a.GetTenantAppearanceAsync(SiteId, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken ct) => Never<UserDisplayPreferences>(ct));

        var display = Over(_subjects.Object, site.Object, therapy.Object, appearance.Object, clock).ResolveAsync(null, CancellationToken.None);
        display.IsCompleted.Should().BeFalse();
        clock.Advance(ChatDisplays.ReadLimit);

        (await display.WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().Be(new ChatDisplay
            {
                GlucoseUnits = unitsHang ? GlucoseUnit.MgDl : GlucoseUnit.Mmol,
                TimeZone = zoneHangs ? null : "Europe/London",
            });
    }

    [Fact]
    public async Task A_cancelled_send_stops()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var site = new Mock<ITenantGlucoseUnits>();
        site.Setup(s => s.UsesMmolAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException(cts.Token));

        var resolve = () => Over(_subjects.Object, site.Object, Mock.Of<ITherapySettingsResolver>(), OwnerReads(null)).ResolveAsync(null, cts.Token);

        await resolve.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Without it every card shows mg/dL, UTC and the bot's clock, and nothing else says so.</summary>
    [Fact]
    public void The_API_registers_the_displays_a_delivery_reads()
    {
        var services = new ServiceCollection().AddAlertingAndMonitoring(new ConfigurationBuilder().Build());

        services.Should().Contain(s => s.ServiceType == typeof(ChatDisplays) && s.Lifetime == ServiceLifetime.Scoped);
    }
}
