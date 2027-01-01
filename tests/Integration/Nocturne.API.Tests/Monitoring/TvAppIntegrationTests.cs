using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Sites;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Monitoring;

/// <summary>
/// The TV app's own client against the running API. The app has its own copy of what goes over the wire, so
/// a renamed field or a refused scope shows here before a TV stays silent.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class TvAppIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private readonly Links _links = new();
    private readonly HttpClient _http = new();
    private Guid _tenantId;
    private string _session = null!;

    private Uri Site => new($"http://{Fixture.TenantHost}");

    private sealed class Links : ISiteLinkStore
    {
        public SiteLink? Saved { get; private set; }
        public void Save(SiteLink link) => Saved = link;
        public void Remove(Guid person) => Saved = null;
        public IReadOnlyCollection<Guid> HiddenOf(Guid person) => [];
        public void KeepHidden(Guid person, IReadOnlyCollection<Guid> alerts) { }
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        using var client = CreateAuthenticatedClient();
        (await client.GetAsync("/api/v1/status")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var conn = await OpenPostgresAsync();
        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "TV Owner");
        _session = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject);
    }

    public override async Task DisposeAsync()
    {
        _http.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_TV_that_may_acknowledge_shows_an_alert_and_ends_it_for_everyone()
    {
        var client = await ConnectAsync(mayAcknowledge: true);
        await using var signal = new SiteSignal(client);
        // Once for each of the two hubs, as it connects.
        await signal.WaitAsync(Soon, CancellationToken.None);
        await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var excursion = await RaiseAsync();

        var alert = (await client.ActiveAsync(CancellationToken.None)).Should().ContainSingle().Subject;
        alert.Key.Alert.Should().Be(excursion);
        alert.Severity.Should().Be(Tv.Core.Alerts.AlertSeverity.Critical);
        alert.RuleName.Should().Be("Urgent low");
        alert.CanAcknowledge.Should().BeTrue();

        await client.ReportShownAsync(excursion, soundPlayed: true, CancellationToken.None);
        await client.ReportSeenAsync(excursion, CancellationToken.None);
        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            var showing = await db.AlertShowings.AsNoTracking().SingleAsync(s => s.AlertExcursionId == excursion);
            showing.SoundPlayed.Should().BeTrue();
            showing.SeenAt.Should().NotBeNull();
        }

        var told = signal.WaitAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);
        await client.AcknowledgeAsync(excursion, CancellationToken.None);
        await told.WaitAsync(Soon);
        (await client.ActiveAsync(CancellationToken.None)).Should().OnlyContain(a => a.Answered);
    }

    [Fact]
    public async Task A_TV_that_may_only_read_offers_no_acknowledgement_and_is_refused_one()
    {
        var client = await ConnectAsync(mayAcknowledge: false);
        var excursion = await RaiseAsync();

        (await client.ActiveAsync(CancellationToken.None)).Should().ContainSingle()
            .Which.CanAcknowledge.Should().BeFalse();
        await client.Invoking(c => c.AcknowledgeAsync(excursion, CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        (await client.ActiveAsync(CancellationToken.None)).Should().ContainSingle().Which.Answered.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disconnected_TV_has_no_way_back_in_and_leaves_the_device_list(bool justStarted)
    {
        var client = await ConnectAsync(mayAcknowledge: false);
        await client.ActiveAsync(CancellationToken.None);
        var link = _links.Saved!;
        if (justStarted)
            client = new SiteClient(_http, link, _links, () => DateTimeOffset.UtcNow);

        await client.ForgetAsync();

        _links.Saved.Should().BeNull();
        await using var db = Fixture.CreateDbContext(_tenantId);
        (await db.ClientDevices.AsNoTracking().AnyAsync(d => d.InstallId == link.InstallId)).Should().BeFalse();
        // The credential the TV had last: the site takes an older one as stolen.
        var again = new SiteClient(_http, client.Link, new Links(), () => DateTimeOffset.UtcNow);
        await again.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Fact]
    public async Task A_TV_revoked_in_the_device_list_has_no_way_back_in()
    {
        var client = await ConnectAsync(mayAcknowledge: false);
        await client.ActiveAsync(CancellationToken.None);
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, _session);
        var devices = await owner.GetFromJsonAsync<List<ClientDeviceDto>>("/api/v4/client-devices");

        var revoked = await owner.DeleteAsync($"/api/v4/client-devices/{devices!.Single(d => d.Kind == DeviceKinds.Tv).Id}");

        revoked.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await client.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Fact]
    public async Task A_TV_whose_member_may_no_longer_see_alerts_ends_its_link_and_does_not_stay_quiet()
    {
        await using var conn = await OpenPostgresAsync();
        var (member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "TV Carer", [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify]);
        var (_, link) = await PairAsync(await AuthTestHelpers.IssueSessionTokenAsync(Fixture, member), mayAcknowledge: false);
        var client = new SiteClient(_http, link!, _links, () => DateTimeOffset.UtcNow);
        await RaiseAsync();
        (await client.ActiveAsync(CancellationToken.None)).Should().ContainSingle();

        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, _session);
        var members = await owner.GetFromJsonAsync<JsonElement>("/api/v4/member-invites/members");
        var id = members.EnumerateArray().Single(m => m.GetProperty("subjectId").GetGuid() == member).GetProperty("id").GetGuid();
        var changed = await owner.PutAsJsonAsync(
            $"/api/v4/member-invites/members/{id}/permissions", new { directPermissions = new[] { Scope.GlucoseRead } });
        changed.StatusCode.Should().Be(HttpStatusCode.NoContent, await changed.Content.ReadAsStringAsync());

        var restarted = new SiteClient(_http, _links.Saved ?? link!, _links, () => DateTimeOffset.UtcNow);
        foreach (var tv in new[] { client, restarted })
            await tv.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Fact]
    public async Task A_TV_whose_member_had_access_until_a_date_ends_its_link_after_it()
    {
        await using var conn = await OpenPostgresAsync();
        var (member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "TV Sitter", [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify]);
        var (_, link) = await PairAsync(await AuthTestHelpers.IssueSessionTokenAsync(Fixture, member), mayAcknowledge: false);
        var client = new SiteClient(_http, link!, _links, () => DateTimeOffset.UtcNow);
        await client.ActiveAsync(CancellationToken.None);

        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            (await db.TenantMembers.IgnoreQueryFilters().Where(m => m.TenantId == _tenantId && m.SubjectId == member)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.AccessEndsAt, DateTime.UtcNow.AddMinutes(-1)))).Should().Be(1);
        }

        for (var i = 1; i < SiteClient.RefusalsThatEndIt; i++)
            await client.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
        await client.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Fact]
    public async Task A_TV_asked_to_acknowledge_connects_without_it_when_its_member_may_only_see_alerts()
    {
        await using var conn = await OpenPostgresAsync();
        var (member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "TV Clinician", [Scope.GlucoseRead, Scope.AlertsRead, Scope.DeviceNotify]);

        var (outcome, link) = await PairAsync(await AuthTestHelpers.IssueSessionTokenAsync(Fixture, member), mayAcknowledge: true);

        outcome.Should().Be(PairingOutcome.Connected);
        (link!.MayAcknowledge, link.MayChart).Should().Be((false, false));
        await RaiseAsync();
        (await new SiteClient(_http, link, _links, () => DateTimeOffset.UtcNow).ActiveAsync(CancellationToken.None))
            .Should().ContainSingle().Which.CanAcknowledge.Should().BeFalse();
    }

    [Fact]
    public async Task A_TV_approved_by_a_member_who_may_not_see_alerts_is_not_connected()
    {
        await using var conn = await OpenPostgresAsync();
        var (viewer, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, _tenantId, "TV Viewer", [Scope.GlucoseRead, Scope.DeviceNotify]);

        var (outcome, link) = await PairAsync(await AuthTestHelpers.IssueSessionTokenAsync(Fixture, viewer), mayAcknowledge: false);

        (outcome, link).Should().Be((PairingOutcome.NotAllowed, null));
        await using var db = Fixture.CreateDbContext(_tenantId);
        (await db.OAuthRefreshTokens.AsNoTracking().Where(t => t.Grant!.SubjectId == viewer).ToListAsync())
            .Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_TV_shows_the_glucose_and_the_chart_as_the_member_who_approved_it_sees_them()
    {
        var client = await ConnectAsync(mayAcknowledge: false);
        (await client.GlucoseAsync(false, CancellationToken.None)).Should().BeNull();
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, _session);
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        var before = at.AddHours(-5);
        (await owner.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new { type = "sgv", sgv = 65, direction = "Flat", date = before.ToUnixTimeMilliseconds(), dateString = before.UtcDateTime.ToString("o") },
            new { type = "sgv", sgv = 121, direction = "FortyFiveUp", date = at.ToUnixTimeMilliseconds(), dateString = at.UtcDateTime.ToString("o") },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        async Task<GlucosePanel> Shown() =>
            GlucosePanel.Of(null, await client.GlucoseAsync(false, CancellationToken.None), inContact: true, DateTimeOffset.UtcNow);
        var shown = await Shown();
        (shown.Value, shown.Unit, shown.Trend, shown.State, shown.Age)
            .Should().Be(("121", "mg/dL", new TrendArrow(45, 1), "In range", "3 min ago"));
        shown.Detail.Should().StartWith("Rising slowly");
        var history = shown.History!;
        history.Points.Select(p => p.Mgdl).Should().Equal(65, 121);
        history.Limits!.VeryLow.Should().BePositive();
        new[] { history.Limits.VeryLow, history.Limits.Low, history.Limits.High, history.Limits.VeryHigh }.Should().BeInAscendingOrder();
        await HasChartAsync(owner, client);
        await SetUnitsOfSiteAsync("mmol");
        try
        {
            (await Shown()).Value.Should().Be("6.7", "the owner has not chosen a unit");
        }
        finally
        {
            await SetUnitsOfSiteAsync(null);
        }

        (await owner.PatchAsJsonAsync("/api/v4/user/preferences", new { preferences = new { glucoseUnits = "mmol", colorTheme = "trio", glucoseRangePalette = "clarity" } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await Shown()).Unit.Should().Be("mmol/L");
        (await client.GlucoseAsync(false, CancellationToken.None))!.Theme.Should().Be(Theme.Of("trio", "clarity"));
    }

    /// <summary>It has no test of its own, because the site lets one address connect only so many TVs in a minute.</summary>
    private static async Task HasChartAsync(HttpClient owner, SiteClient client)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        (await owner.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { eventType = "Meal Bolus", insulin = 2.5, carbs = 30, created_at = at.UtcDateTime.ToString("o"), enteredBy = "test" },
            new { eventType = "Temp Basal", absolute = 1.2, duration = 20, created_at = at.UtcDateTime.ToString("o"), enteredBy = "test" },
            new { eventType = "Sensor Change", created_at = at.UtcDateTime.ToString("o"), enteredBy = "test" },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var glucose = (await client.GlucoseAsync(true, CancellationToken.None))!;

        glucose.MayChart.Should().BeTrue();
        var chart = glucose.Chart!;
        chart.Boluses.Should().ContainSingle(b => b.Amount == 2.5 && !b.Automatic).Which.At.Should().BeCloseTo(at, TimeSpan.FromSeconds(30));
        chart.Carbs.Should().ContainSingle(c => c.Amount == 30);
        chart.Basal.Should().Contain(b => b.Rate == 1.2 && b.Kind == BasalKind.Temporary);
        chart.Changes.Should().ContainSingle().Which.Label.Should().Be("Sensor");
        chart.Iob.Should().Contain(v => v.Value == 0, "nothing was given in the first hours");
        glucose.Forecast.Should().BeNull("no algorithm sent one");
        await HasForecastAsync(owner, client);
    }

    private static async Task HasForecastAsync(HttpClient owner, SiteClient client)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var suggested = new
        {
            bg = 121, eventualBG = 140, IOB = 1.0, COB = 10, timestamp = at.UtcDateTime.ToString("o"), deliverAt = at.UtcDateTime.ToString("o"),
            predBGs = new { IOB = new[] { 121, 118, 115 }, COB = new[] { 121, 130, 145 } },
        };
        (await owner.PostAsJsonAsync("/api/v1/devicestatus", new[]
        {
            new { device = "openaps://test", created_at = at.UtcDateTime.ToString("o"), openaps = new { suggested, enacted = suggested, iob = new { iob = 1.0 } } },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var forecast = (await client.GlucoseAsync(true, CancellationToken.None))!.Forecast!;

        forecast.Cone[0].At.Should().BeCloseTo(at, TimeSpan.FromMinutes(3));
        (forecast.Cone[2].Lowest, forecast.Cone[2].Highest).Should().Be((115, 145));
        (await owner.PatchAsJsonAsync("/api/v4/user/preferences", new { preferences = new { prediction = new { minutes = 60, displayMode = "iob" } } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var chosen = (await client.GlucoseAsync(true, CancellationToken.None))!.Forecast!;
        chosen.Ahead.Should().Be(TimeSpan.FromHours(1));
        chosen.Lines.Should().ContainSingle().Which.Points.Select(p => p.Mgdl).Should().Equal(121, 118, 115);
    }

    private async Task SetUnitsOfSiteAsync(string? units)
    {
        await using var conn = await OpenPostgresAsync();
        await using var cmd = new NpgsqlCommand("UPDATE tenants SET default_glucose_units = $1 WHERE id = $2", conn);
        cmd.Parameters.AddWithValue((object?)units ?? DBNull.Value);
        cmd.Parameters.AddWithValue(_tenantId);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Connects a TV with the code flow, approved by the owner.</summary>
    private async Task<SiteClient> ConnectAsync(bool mayAcknowledge)
    {
        var (outcome, link) = await PairAsync(_session, mayAcknowledge);
        outcome.Should().Be(PairingOutcome.Connected);
        link!.MayAcknowledge.Should().Be(mayAcknowledge);
        return new SiteClient(_http, link, _links, () => DateTimeOffset.UtcNow);
    }

    /// <summary>Goes through the code flow, approved by the member whose session it is.</summary>
    private async Task<(PairingOutcome, SiteLink?)> PairAsync(string session, bool mayAcknowledge)
    {
        using var member = AuthTestHelpers.CreateBearerClient(Fixture, session);
        var pairing = await SitePairing.StartAsync(
            _http, Site, mayAcknowledge, DateTimeOffset.UtcNow, CancellationToken.None, (_, _) => Task.CompletedTask);
        using var approval = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = pairing.Code.Code, ["approved"] = "true" });
        var approved = await member.PostAsync("/api/oauth/device-approve", approval);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());

        return await pairing.WaitAsync(() => DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private async Task<Guid> RaiseAsync()
    {
        var rule = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, _tenantId, "Urgent low");
        await using (var db = Fixture.CreateDbContext(_tenantId))
        {
            await db.AlertRules.Where(r => r.Id == rule)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Severity, AlertRuleSeverity.Critical));
        }

        return (await AuthTestHelpers.SeedAlertExcursionAsync(Fixture, _tenantId, rule)).ExcursionId;
    }
}
