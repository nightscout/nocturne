using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tv.Core.Sites;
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
        (await client.ActiveAsync(CancellationToken.None)).Should().BeEmpty();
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
        (await client.ActiveAsync(CancellationToken.None)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_disconnected_TV_has_no_way_back_in()
    {
        var client = await ConnectAsync(mayAcknowledge: false);
        await client.ActiveAsync(CancellationToken.None);
        var link = _links.Saved!;

        await client.ForgetAsync();

        _links.Saved.Should().BeNull();
        var again = new SiteClient(_http, link, new Links(), () => DateTimeOffset.UtcNow);
        await again.Invoking(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    /// <summary>Connects a TV with the code flow, approved by the owner in their own session.</summary>
    private async Task<SiteClient> ConnectAsync(bool mayAcknowledge)
    {
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, _session);
        var pairing = await SitePairing.StartAsync(
            _http, Site, mayAcknowledge, DateTimeOffset.UtcNow, CancellationToken.None, (_, _) => Task.CompletedTask);
        using var approval = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = pairing.Code.Code, ["approved"] = "true" });
        var approved = await owner.PostAsync("/api/oauth/device-approve", approval);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());

        var (outcome, link) = await pairing.WaitAsync(() => DateTimeOffset.UtcNow, CancellationToken.None);
        outcome.Should().Be(PairingOutcome.Connected);
        link!.MayAcknowledge.Should().Be(mayAcknowledge);
        return new SiteClient(_http, link, _links, () => DateTimeOffset.UtcNow);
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
