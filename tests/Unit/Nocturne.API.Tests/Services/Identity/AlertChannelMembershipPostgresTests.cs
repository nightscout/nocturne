using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.API.Services.Profiles;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Alerts;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Chat;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Chat;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Nocturne.API.Tests.Services.Auth;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Alert channels against the membership of the member they go to, or of the member who added
/// them, on PostgreSQL under the runtime role and Row Level Security with a fixed clock: a direct
/// message reaches only a live member's linked account, a typed-in channel stops at the end of its
/// adder's access, and the end date and removal move that stop in the same save. A channel that
/// does not send never reaches the chat provider.
/// </summary>
[Trait("Category", "Integration")]
public class AlertChannelMembershipPostgresTests(AlertChannelMembershipPostgresTests.Database database)
    : IClassFixture<AlertChannelMembershipPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);

    public sealed class Database() : MigratedDatabase("alert_channel_membership");

    /// <summary>Records every dispatch the chat provider makes to the bot service.</summary>
    private sealed class BotService : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant);

    private sealed class Site(Guid tenant, string slug, Guid guest, SuppliedContextFactory contexts, FakeTimeProvider clock, BotService bot)
    {
        public Guid Tenant => tenant;
        public string Slug => slug;
        public Guid Guest => guest;
        public SuppliedContextFactory Contexts => contexts;
        public FakeTimeProvider Clock => clock;
        public BotService Bot => bot;
        public TenantMembershipRepository Members => new(contexts, AccountLinkRoutes.Off);
        public DateTime UtcNow => clock.GetUtcNow().UtcDateTime;
    }

    /// <summary>A tenant with a guest, a caretaker unless <paramref name="role"/> says otherwise, whose membership ends at <paramref name="accessEndsAt"/>.</summary>
    private async Task<Site> SeedAsync(string slug, DateTime? accessEndsAt, string role = RoleSeeds.Caretaker)
    {
        var tenant = Guid.NewGuid();
        var fullSlug = $"{slug}-{tenant:N}";
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, fullSlug, "alert-channel-test");
        }

        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        await members.SeedRolesAsync(tenant, CancellationToken.None);
        var roleId = (await members.FindRoleIdBySlugAsync(tenant, role, CancellationToken.None))!.Value;
        var guest = await new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"{slug}-guest"), CancellationToken.None);
        (await members.AddMemberAsync(new NewTenantMember(tenant, guest, [roleId], AccessEndsAt: accessEndsAt) { How = MembershipJoinHow.Direct, By = null }, CancellationToken.None))
            .Should().BeTrue();
        return new Site(tenant, fullSlug, guest, contexts, new FakeTimeProvider(Now), new BotService());
    }

    private static string Snowflake() => Random.Shared.NextInt64(100_000_000_000_000_000, 999_999_999_999_999_999).ToString();

    private async Task<string> LinkDiscordAsync(Site site, string? platformUser = null)
    {
        platformUser ??= Snowflake();
        var platform = new SuppliedContextFactory(() => Context(Guid.Empty));
        await new ChatIdentityDirectoryService(
                platform, new TenantMembershipRepository(platform, AccountLinkRoutes.Off), site.Clock,
                Mock.Of<ILogger<ChatIdentityDirectoryService>>())
            .CreateLinkAsync("discord", platformUser, site.Tenant, site.Guest, "home", "Home", CancellationToken.None);
        return platformUser;
    }

    private static string PhoneNumber() => $"+614{Random.Shared.Next(10_000_000, 99_999_999)}";

    /// <summary>
    /// Links <paramref name="number"/> to the guest as WhatsApp sends it, without its <c>+</c>, on the site or on
    /// <paramref name="tenant"/>.
    /// </summary>
    private async Task LinkWhatsAppAsync(Site site, string number, Guid? tenant = null)
    {
        var platform = new SuppliedContextFactory(() => Context(Guid.Empty));
        await new ChatIdentityDirectoryService(
                platform, new TenantMembershipRepository(platform, AccountLinkRoutes.Off), site.Clock,
                Mock.Of<ILogger<ChatIdentityDirectoryService>>())
            .CreateLinkAsync("whatsapp", number.TrimStart('+'), tenant ?? site.Tenant, site.Guest, "home", "Home", CancellationToken.None);
    }

    /// <summary>A rule with one channel, as the rule editor saves it for <paramref name="saver"/>.</summary>
    private async Task<Guid> SaveRuleAsync(
        Site site, ChannelType type, string destination, Guid? saver = null, DateTime? saverAccessEndsAt = null,
        string? label = null)
    {
        List<AlertRuleChannelWrite> channels;
        await using (var db = Context(site.Tenant))
        {
            channels = await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ToWritesAsync(
                [new CreateAlertRuleChannelRequest { ChannelType = type, Destination = destination, DestinationLabel = label }],
                saver, saverAccessEndsAt, db, CancellationToken.None);
        }

        return await new AlertRuleRepository(site.Contexts, site.Clock).CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(
                    "Urgent low", null, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":55}""",
                    RuleScopeClass.Low, AlertRuleSeverity.Critical, IsEnabled: true, SortOrder: 0,
                    AllowThroughDnd: true, AutoResolveEnabled: false, AutoResolveParams: null, ClientConfiguration: "{}"),
                channels),
            CancellationToken.None);
    }

    private async Task<AlertRuleChannelSnapshot> ChannelAsync(Site site, Guid ruleId) =>
        (await new AlertRuleRepository(site.Contexts, site.Clock).GetChannelsAsync([ruleId], CancellationToken.None))[ruleId]
        .Single();

    /// <summary>Fires the rule once through its channel and returns the delivery row the fire left.</summary>
    private async Task<AlertDeliveryEntity> FireAsync(
        Site site, Guid ruleId, MissingTherapySetting? missingSetting = null, IServiceCollection? services = null)
    {
        var instanceId = Guid.CreateVersion7();
        await using (var db = Context(site.Tenant))
        {
            var excursion = new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = site.Tenant,
                AlertRuleId = ruleId,
                StartedAt = site.UtcNow,
            };
            db.AlertExcursions.Add(excursion);
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = instanceId,
                TenantId = site.Tenant,
                AlertExcursionId = excursion.Id,
                TriggeredAt = site.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await Delivery(site, services).DispatchAsync(instanceId, [await ChannelAsync(site, ruleId)], new AlertPayload
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Urgent low",
            Severity = AlertRuleSeverity.Critical,
            TenantId = site.Tenant,
            GlucoseValue = 52,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = site.UtcNow,
            SubjectName = "Synthetic",
            ExcursionId = Guid.NewGuid(),
            InstanceId = instanceId,
            ActiveExcursionCount = 1,
            Kind = missingSetting is null ? AlertPayloadKind.Excursion : AlertPayloadKind.ForecastOff,
            MissingSetting = missingSetting,
        }, CancellationToken.None);

        await using var read = Context(site.Tenant);
        return await read.AlertDeliveries.AsNoTracking().SingleAsync(d => d.AlertInstanceId == instanceId);
    }

    private static AlertDeliveryService Delivery(Site site, IServiceCollection? more = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WEB_URL"] = "http://nocturne-web.test",
                ["INSTANCE_KEY"] = "test-instance-key",
            })
            .Build();
        var tenantAccessor = SettableTenantAccessor.Resolved(site.Tenant, site.Slug, "Site");
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient("ChatBot")).Returns(() => new HttpClient(site.Bot, disposeHandler: false));

        var services = (more ?? new ServiceCollection())
            .AddSingleton(new ChatBotProvider(http.Object, configuration, tenantAccessor, NullLogger<ChatBotProvider>.Instance))
            .BuildServiceProvider();

        return DeliveryServices.Build(
            site.Contexts,
            tenantAccessor,
            providers: services,
            members: site.Members,
            clock: site.Clock);
    }

    private async Task<Guid> MemberIdAsync(Site site) =>
        (await site.Members.FindMemberAsync(site.Tenant, site.Guest, CancellationToken.None))!.Id;

    private async Task SetAccessEndAsync(Site site, DateTime? accessEndsAt)
    {
        var memberId = await MemberIdAsync(site);
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(site.Contexts, site.Tenant);
        var members = new TenantMembershipRepository(unit, AccountLinkRoutes.Off);
        var (outcome, _) = await unit.CommitAsync(async ct =>
        {
            var change = await members.SetAccessEndUnlessOwnerAsync(site.Tenant, memberId, accessEndsAt, site.UtcNow, ct);
            if (change.Outcome == OwnerGuardedChange.Changed && change.AccessEndLoweredTo is { } end)
                await MemberCreations.CapAsync(unit, site.Guest, end, site.UtcNow, ct);
            await unit.Context.SaveChangesAsync(ct);
            return (change.Outcome, 0);
        });
        outcome.Should().Be(OwnerGuardedChange.Changed);
    }

    private async Task RemoveGuestAsync(Site site)
    {
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(site.Contexts, site.Tenant);
        var outcome = await unit.CommitAsync(ct => MembershipRemovals.StageAsync(
            unit, new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            site.Tenant, site.Guest, site.UtcNow, ct));
        outcome.Should().Be(OwnerGuardedChange.Changed);
    }

    [Fact]
    public async Task A_direct_message_to_a_member_who_is_removed_is_not_sent_and_still_names_them()
    {
        var site = await SeedAsync("dm-removed", accessEndsAt: null);
        var account = await LinkDiscordAsync(site);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordDm, account);
        (await FireAsync(site, rule)).Status.Should().Be("pending", "the bot service has the dispatch");
        site.Bot.Bodies.Should().ContainSingle();

        await RemoveGuestAsync(site);
        var delivery = await FireAsync(site, rule);

        site.Bot.Bodies.Should().ContainSingle("the provider is not called for a channel with no recipient");
        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().StartWith("No recipient");
        (await ChannelAsync(site, rule)).RecipientSubjectId.Should().Be(site.Guest, "removal deleted the link, not the channel");
    }

    [Fact]
    public async Task A_direct_message_to_a_member_whose_access_has_ended_is_not_sent_until_the_end_moves_later()
    {
        var site = await SeedAsync("dm-ended", Now.UtcDateTime.AddMinutes(1));
        var rule = await SaveRuleAsync(site, ChannelType.DiscordDm, await LinkDiscordAsync(site));
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle();

        site.Clock.Advance(TimeSpan.FromMinutes(1));
        var ended = await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle("the member's access ended");
        ended.LastError.Should().StartWith("No recipient");

        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(7));
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().HaveCount(2, "the channel sends again with no edit once the access is live");
    }

    [Theory]
    [InlineData(RoleSeeds.Owner, true, true, true)]
    [InlineData(RoleSeeds.Admin, true, true, false)]
    [InlineData(RoleSeeds.Caretaker, false, true, false)]
    [InlineData(RoleSeeds.Clinician, false, false, false)]
    public async Task A_direct_message_tells_the_bot_what_its_recipient_may_change_and_a_channel_tells_it_nothing(
        string role, bool canSetTherapy, bool canChangeRule, bool hasFullAccess)
    {
        var site = await SeedAsync($"recipient-{role}", accessEndsAt: null, role);
        await FireAsync(site, await SaveRuleAsync(site, ChannelType.DiscordDm, await LinkDiscordAsync(site)));
        await FireAsync(site, await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest));

        site.Bot.Bodies.Select(RecipientIn).Should().Equal(
            (canSetTherapy, canChangeRule, hasFullAccess),
            (false, false, false));
    }

    [Theory]
    [InlineData(RoleSeeds.Owner, MissingTherapySetting.CarbRatio, "Synced", "Loop")]
    [InlineData(RoleSeeds.Owner, MissingTherapySetting.AbsorptionRate, null, null)]
    [InlineData(RoleSeeds.Clinician, MissingTherapySetting.CarbRatio, null, null)]
    public async Task A_forecast_notice_tells_who_manages_the_profile_only_to_someone_who_can_set_therapy(
        string role, MissingTherapySetting missing, string? source, string? app)
    {
        var site = await SeedAsync($"origin-{role}-{missing}".ToLowerInvariant(), accessEndsAt: null, role);
        var profiles = new Mock<IActiveProfileResolver>();
        profiles.Setup(p => p.GetProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync("Default");
        var origins = new Mock<IProfileOrigins>();
        origins.Setup(o => o.OfAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(new ProfileOrigin
        {
            ProfileName = "Default", Source = TherapySource.Synced, SourceName = "Loop",
        });

        await FireAsync(
            site, await SaveRuleAsync(site, ChannelType.DiscordDm, await LinkDiscordAsync(site)), missing,
            new ServiceCollection().AddSingleton(profiles.Object).AddSingleton(origins.Object));

        using var document = JsonDocument.Parse(site.Bot.Bodies.Single());
        var recipient = document.RootElement.GetProperty("recipient");
        recipient.GetProperty("profileSource").GetString().Should().Be(source);
        recipient.GetProperty("profileApp").GetString().Should().Be(app);
    }

    [Theory]
    [InlineData(ChannelType.DiscordDm, "Mmol", "24")]
    [InlineData(ChannelType.DiscordChannel, "MgDl", "12")]
    public async Task A_message_is_in_the_members_units_and_clock_and_a_groups_in_the_sites_with_the_sites_zone(
        ChannelType type, string units, string timeFormat)
    {
        var site = await SeedAsync($"display-{type}".ToLowerInvariant(), accessEndsAt: null);
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetAsync(site.Guest, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ChatDisplaysTests.Member(site.Guest, GlucoseUnitDefaults.Mmol, "24"));
        var destination = type == ChannelType.DiscordDm ? await LinkDiscordAsync(site) : Snowflake();

        await FireAsync(
            site, await SaveRuleAsync(site, type, destination),
            services: new ServiceCollection().AddSingleton(
                ChatDisplaysTests.Over(
                    subjects, site: GlucoseUnitDefaults.MgDl, zone: "America/New_York", ownerTimeFormat: "12")));

        using var document = JsonDocument.Parse(site.Bot.Bodies.Single());
        var display = document.RootElement.GetProperty("recipient").GetProperty("display");
        display.GetProperty("glucoseUnits").GetString().Should().Be(units);
        display.GetProperty("timeZone").GetString().Should().Be("America/New_York");
        display.GetProperty("timeFormat").GetString().Should().Be(timeFormat);
    }

    private static (bool CanSetTherapy, bool CanChangeRule, bool HasFullAccess) RecipientIn(string body)
    {
        using var document = JsonDocument.Parse(body);
        var recipient = document.RootElement.GetProperty("recipient");
        return (
            recipient.GetProperty("canSetTherapy").GetBoolean(),
            recipient.GetProperty("canChangeRule").GetBoolean(),
            recipient.GetProperty("hasFullAccess").GetBoolean());
    }

    [Fact]
    public async Task A_direct_message_to_an_account_no_member_has_linked_is_not_sent()
    {
        var site = await SeedAsync("dm-unlinked", accessEndsAt: null);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordDm, Snowflake());

        var delivery = await FireAsync(site, rule);

        site.Bot.Bodies.Should().BeEmpty();
        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().StartWith("No recipient");
    }

    [Fact]
    public async Task A_typed_in_channel_added_by_a_member_with_an_end_date_is_sent_until_that_date()
    {
        var ends = Now.UtcDateTime.AddMinutes(1);
        var site = await SeedAsync("typed-ends", ends);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest, ends);
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(ends);
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle();

        site.Clock.Advance(TimeSpan.FromMinutes(1));
        var stopped = await FireAsync(site, rule);

        site.Bot.Bodies.Should().ContainSingle("the channel stopped when its adder's access ended");
        stopped.Status.Should().Be("failed");
        stopped.LastError.Should().StartWith("Stopped at");
    }

    [Fact]
    public async Task Shortening_the_end_date_lowers_the_stop_and_extending_or_clearing_it_does_not_raise_it()
    {
        var site = await SeedAsync("typed-shorten", Now.UtcDateTime.AddDays(7));
        var rule = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest, Now.UtcDateTime.AddDays(7));

        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(1));
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime.AddDays(1));

        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(30));
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime.AddDays(1));

        await SetAccessEndAsync(site, null);
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime.AddDays(1));
    }

    [Fact]
    public async Task A_relay_fallback_a_member_added_stops_with_their_access_and_one_already_set_keeps_its_stamps()
    {
        var site = await SeedAsync("fallback", accessEndsAt: null);
        var siteOwners = new Mock<ITenantOwnerResolver>();
        siteOwners.Setup(o => o.GetOwnerSubjectIdsAsync(site.Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var fallback = Fallback(site, siteOwners.Object);
        var guests = new RelayFallbackChannel(ChannelType.ResendEmail, "guest@example.org");
        var owners = new RelayFallbackChannel(ChannelType.ResendEmail, "owner@example.org");
        var owner = Guid.NewGuid();

        await fallback.SaveAsync([guests], new CredentialMaker(site.Guest, Now.UtcDateTime.AddDays(30), true), CancellationToken.None);
        await fallback.SaveAsync([guests, owners], new CredentialMaker(owner, null, false), CancellationToken.None);
        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(2));

        (await fallback.ReadAsync(CancellationToken.None)).Should().Equal(
            guests with { AddedBySubjectId = site.Guest, StopsAt = Now.UtcDateTime.AddDays(2) },
            owners with { AddedBySubjectId = owner });

        site.Clock.Advance(TimeSpan.FromDays(2));
        (await fallback.ReadAsync(CancellationToken.None)).Select(c => c.Destination).Should().Equal(owners.Destination);
        (await fallback.ChannelsAsync(site.Tenant, CancellationToken.None)).Should().ContainSingle();

        await fallback.SaveAsync([guests], new CredentialMaker(owner, null, false), CancellationToken.None);
        (await fallback.ReadAsync(CancellationToken.None)).Should().Equal(guests with { AddedBySubjectId = owner });
    }

    private static RelayFallbackChannels Fallback(Site site, ITenantOwnerResolver? owners = null) =>
        new(new TenantAlertSettingsRepository(site.Contexts, site.Clock), owners ?? Mock.Of<ITenantOwnerResolver>(), WebhookTestHarness.Encryption(), site.Clock);

    [Fact]
    public async Task A_relay_fallbacks_signing_secret_leaves_its_stop_and_goes_with_it()
    {
        var site = await SeedAsync("fallback-secret", accessEndsAt: Now.UtcDateTime.AddDays(2));
        var fallback = Fallback(site);
        var hook = new RelayFallbackChannel(ChannelType.Webhook, "https://hook.example.org/a");
        var owner = new CredentialMaker(Guid.NewGuid(), null, false);
        await fallback.SaveAsync([hook], new CredentialMaker(site.Guest, Now.UtcDateTime.AddDays(2), true), CancellationToken.None);

        await fallback.SaveAsync([hook with { Secret = "shared" }], owner, CancellationToken.None);
        await fallback.SaveAsync([hook], owner, CancellationToken.None);
        var stored = (await fallback.ReadAsync(CancellationToken.None)).Single();
        stored.Secret.Should().NotBeNull();
        (stored.AddedBySubjectId, stored.StopsAt).Should().Be((site.Guest, Now.UtcDateTime.AddDays(2)));

        site.Clock.Advance(TimeSpan.FromDays(2));
        await fallback.SaveAsync([hook], owner, CancellationToken.None);

        (await fallback.ReadAsync(CancellationToken.None)).Should().Equal(hook with { AddedBySubjectId = owner.SubjectId });
    }

    [Fact]
    public async Task A_relay_fallback_is_judged_by_the_access_its_adder_has_when_it_is_stored()
    {
        var site = await SeedAsync("fallback-changed", accessEndsAt: null);
        var fallback = Fallback(site);
        var typed = new RelayFallbackChannel(ChannelType.ResendEmail, "guest@example.org");
        var asRead = new CredentialMaker(site.Guest, null, ReadAsMember: true);

        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(2));
        await fallback.SaveAsync([typed], asRead, CancellationToken.None);
        (await fallback.ReadAsync(CancellationToken.None)).Should().Equal(
            typed with { AddedBySubjectId = site.Guest, StopsAt = Now.UtcDateTime.AddDays(2) });

        await RemoveGuestAsync(site);
        await FluentActions.Awaiting(() => fallback.SaveAsync(
                [new RelayFallbackChannel(ChannelType.ResendEmail, "other@example.org")], asRead, CancellationToken.None))
            .Should().ThrowAsync<MemberAccessChangedException>();
        (await fallback.ReadAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_relay_fallback_saved_while_its_adders_access_changes_keeps_the_stop_that_change_gave_it()
    {
        var site = await SeedAsync("fallback-together", accessEndsAt: null);
        var fallback = Fallback(site);
        var guests = new RelayFallbackChannel(ChannelType.ResendEmail, "guest@example.org");
        var owners = new RelayFallbackChannel(ChannelType.ResendEmail, "owner@example.org");
        var owner = Guid.NewGuid();
        var end = Now.UtcDateTime.AddDays(2);
        await fallback.SaveAsync([guests], new CredentialMaker(site.Guest, null, true), CancellationToken.None);

        var save = Task.CompletedTask;
        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(site.Contexts, site.Tenant))
        {
            await unit.CommitAsync(async ct =>
            {
                await unit.LockSubjectRowsSharedAsync([site.Guest], ct);
                await unit.LockMembershipAsync(site.Tenant, site.Guest, ct);
                await MemberCreations.CapAsync(unit, site.Guest, end, Now.UtcDateTime, ct);
                save = fallback.SaveAsync([guests, owners], new CredentialMaker(owner, null, false), CancellationToken.None);
                await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(1), ct));
                await unit.Context.SaveChangesAsync(ct);
            });
        }

        await save;
        (await fallback.ReadAsync(CancellationToken.None)).Should().Equal(
            guests with { AddedBySubjectId = site.Guest, StopsAt = end }, owners with { AddedBySubjectId = owner });
    }

    [Fact]
    public async Task Giving_a_member_an_end_date_stops_the_channels_they_added_at_that_date()
    {
        var site = await SeedAsync("typed-set", accessEndsAt: null);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest);
        (await ChannelAsync(site, rule)).StopsAt.Should().BeNull();

        await SetAccessEndAsync(site, Now.UtcDateTime.AddDays(2));

        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime.AddDays(2));
    }

    [Fact]
    public async Task Removing_a_member_with_an_end_date_stops_their_channels_at_once()
    {
        var site = await SeedAsync("typed-remove-ends", Now.UtcDateTime.AddDays(7));
        var rule = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest, Now.UtcDateTime.AddDays(7));

        await RemoveGuestAsync(site);

        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime);
        (await FireAsync(site, rule)).LastError.Should().StartWith("Stopped at");
        site.Bot.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_a_member_with_no_end_date_leaves_their_channels()
    {
        var site = await SeedAsync("typed-remove-lasting", accessEndsAt: null);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest);

        await RemoveGuestAsync(site);

        (await ChannelAsync(site, rule)).StopsAt.Should().BeNull();
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task Removing_a_member_stops_a_number_typed_in_before_they_linked_it()
    {
        var site = await SeedAsync("typed-linked-remove", accessEndsAt: null);
        var number = PhoneNumber();
        var rule = await SaveRuleAsync(site, ChannelType.WhatsAppDm, number);
        await LinkWhatsAppAsync(site, number);
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle("the number goes to the guest who linked it");

        await RemoveGuestAsync(site);
        var delivery = await FireAsync(site, rule);

        site.Bot.Bodies.Should().ContainSingle("the removed guest's number gets no more of the site's alerts");
        delivery.Status.Should().Be("failed");
        delivery.LastError.Should().StartWith("Stopped at");
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime);
    }

    [Fact]
    public async Task Removing_a_member_leaves_a_number_they_never_linked_a_stop_that_is_sooner_and_a_direct_message()
    {
        var site = await SeedAsync("typed-linked-others", accessEndsAt: null);
        var stranger = await SaveRuleAsync(site, ChannelType.WhatsAppDm, PhoneNumber());
        var otherSite = await SeedAsync("typed-linked-other-site", accessEndsAt: null);
        var otherCaretaker = (await otherSite.Members.FindRoleIdBySlugAsync(otherSite.Tenant, RoleSeeds.Caretaker, CancellationToken.None))!.Value;
        (await otherSite.Members.AddMemberAsync(
                new NewTenantMember(otherSite.Tenant, site.Guest, [otherCaretaker]) { How = MembershipJoinHow.Direct, By = null },
                CancellationToken.None))
            .Should().BeTrue();
        var linkedElsewhereNumber = PhoneNumber();
        var linkedElsewhere = await SaveRuleAsync(site, ChannelType.WhatsAppDm, linkedElsewhereNumber);
        await LinkWhatsAppAsync(site, linkedElsewhereNumber, otherSite.Tenant);
        var number = PhoneNumber();
        var sooner = Now.UtcDateTime.AddHours(-1);
        var stopped = await SaveRuleAsync(site, ChannelType.WhatsAppDm, number, site.Guest, sooner);
        await LinkWhatsAppAsync(site, number);
        var toMember = await SaveRuleAsync(site, ChannelType.WhatsAppDm, number);
        (await ChannelAsync(site, toMember)).RecipientSubjectId.Should().Be(site.Guest);

        await RemoveGuestAsync(site);

        (await ChannelAsync(site, stranger)).StopsAt.Should().BeNull();
        (await ChannelAsync(site, linkedElsewhere)).StopsAt.Should().BeNull("the guest linked that number on another site, and that link stays");
        (await ChannelAsync(site, stopped)).StopsAt.Should().Be(sooner);
        (await ChannelAsync(site, toMember)).StopsAt.Should().BeNull("a channel to a member is judged by that member, not by a stop");
    }

    [Fact]
    public async Task Deleting_an_account_stops_a_number_typed_in_before_it_was_linked()
    {
        var site = await SeedAsync("typed-linked-deleted", accessEndsAt: null);
        var number = PhoneNumber();
        var rule = await SaveRuleAsync(site, ChannelType.WhatsAppDm, number);
        await LinkWhatsAppAsync(site, number);

        await DeleteGuestAsync(site);
        var delivery = await FireAsync(site, rule);

        site.Bot.Bodies.Should().BeEmpty();
        delivery.LastError.Should().StartWith("Stopped at");
        (await ChannelAsync(site, rule)).StopsAt.Should().Be(Now.UtcDateTime);
    }

    /// <summary>
    /// The notices one reconcile of <paramref name="ruleIds"/> raises for an owner who holds none, by
    /// channel id, with the metadata each carries.
    /// </summary>
    private async Task<Dictionary<string, Dictionary<string, object>?>> RaisedNoticesAsync(Site site, params Guid[] ruleIds)
    {
        var owner = Guid.CreateVersion7().ToString();
        var raised = new Dictionary<string, Dictionary<string, object>?>();
        var notifications = new Mock<Nocturne.Core.Contracts.Notifications.IInAppNotificationService>();
        notifications.Setup(n => n.GetActiveNotificationsAsync(owner, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        notifications.Setup(n => n.CreateNotificationUnlessActiveAsync(
                owner, InAppNotificationType.AlertChannelNotSending, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Nocturne.Core.Models.NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, InAppNotificationType _, string _, string sourceId, Nocturne.Core.Models.NotificationCategory? _, string? _,
                string? _, Dictionary<string, object>? metadata, DateTime? _, CancellationToken _) => raised[sourceId] = metadata)
            .ReturnsAsync(true);
        var owners = new Mock<Nocturne.Core.Contracts.Identity.ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(site.Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([owner]);
        var tenantAccessor = SettableTenantAccessor.Resolved(site.Tenant);
        AlertRuleSnapshot[] enabled =
        [
            .. ruleIds.Select(rule => new AlertRuleSnapshot(
                rule, site.Tenant, "Urgent low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0, false, null)),
        ];
        await new AlertChannelNotice(
                new SubjectRepository(site.Contexts, AccountLinkRoutes.Off, time: TimeProvider.System), owners.Object,
                notifications.Object, tenantAccessor, new AlertChannelNoticeLog(site.Clock),
                NullLogger<AlertChannelNotice>.Instance)
            .CheckAsync(
                enabled,
                await RuleChannelStates.LoadAsync(
                    [.. ruleIds], new AlertRuleRepository(site.Contexts, site.Clock), site.Tenant, site.UtcNow,
                    site.Members, site.Contexts, TestRelayGate.Off, CancellationToken.None),
                CancellationToken.None);
        return raised;
    }

    private async Task DeleteGuestAsync(Site site)
    {
        var contexts = new SuppliedContextFactory(() => Context(Guid.Empty));
        var deletion = new SubjectDeletion(
            contexts,
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            AccountLinkRoutes.Off,
            new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            new NoProviderGrants(),
            site.Clock,
            InertTeamStaff.Announcer(),
            InertTeamStaff.Sites(),
            NullLogger<SubjectDeletion>.Instance);
        (await deletion.DeleteAsync(site.Guest, evenLastOwner: false, CancellationToken.None)).Change
            .Should().BeOfType<SubjectChange.Changed>();
    }

    [Fact]
    public async Task After_a_deletion_the_owner_is_told_of_the_persons_channels_without_their_name()
    {
        var site = await SeedAsync("notice-deleted", accessEndsAt: null);
        var toGuest = await SaveRuleAsync(site, ChannelType.InApp, site.Guest.ToString(), label: "Guest's app");
        var added = await SaveRuleAsync(site, ChannelType.DiscordChannel, Snowflake(), site.Guest, label: "Guest's server");
        (await RaisedNoticesAsync(site, toGuest, added)).Should().BeEmpty("both channels send while the guest is a member");

        await DeleteGuestAsync(site);
        var raised = await RaisedNoticesAsync(site, toGuest, added);

        raised.Keys.Should().BeEquivalentTo(
            [(await ChannelAsync(site, toGuest)).Id.ToString(), (await ChannelAsync(site, added)).Id.ToString()],
            "the deletion leaves a channel to the guest with no recipient and stops the channel the guest added");
        foreach (var metadata in raised.Values)
        {
            metadata.Should().NotContainKeys(
                NotificationSubjectNaming.MemberSubjectIdKey, NotificationSubjectNaming.AddedBySubjectIdKey, "destinationLabel");
            metadata!.Values.Select(v => v.ToString()).Should().NotContain(site.Guest.ToString());
        }
    }

    [Fact]
    public async Task After_a_deletion_a_direct_message_saved_before_its_recipient_was_recorded_is_told_without_its_label()
    {
        var site = await SeedAsync("notice-deleted-dm", accessEndsAt: null);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordDm, await LinkDiscordAsync(site), label: "Guest's Discord");
        var channel = (await ChannelAsync(site, rule)).Id;
        await using (var db = Context(site.Tenant))
        {
            await db.AlertRuleChannels.Where(c => c.Id == channel)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RecipientSubjectId, (Guid?)null));
        }

        await DeleteGuestAsync(site);
        var raised = await RaisedNoticesAsync(site, rule);

        raised.Keys.Should().Equal([channel.ToString()], "the deletion took the link the direct message went through");
        raised[channel.ToString()].Should().NotContainKeys(
            NotificationSubjectNaming.MemberSubjectIdKey, NotificationSubjectNaming.AddedBySubjectIdKey, "destinationLabel");
    }

    [Fact]
    public async Task After_a_removal_the_owner_is_told_of_the_channel_to_the_member_by_their_name()
    {
        var site = await SeedAsync("notice-removed", accessEndsAt: null);
        var toGuest = await SaveRuleAsync(site, ChannelType.InApp, site.Guest.ToString(), label: "Guest's app");

        await RemoveGuestAsync(site);
        var raised = await RaisedNoticesAsync(site, toGuest);

        raised[(await ChannelAsync(site, toGuest)).Id.ToString()].Should()
            .Contain(NotificationSubjectNaming.MemberSubjectIdKey, site.Guest.ToString())
            .And.Contain("destinationLabel", "Guest's app");
    }

    /// <summary>Replaces the guest's ended membership with a new one, as an accepted invite does.</summary>
    private async Task RejoinAsync(Site site)
    {
        var caretaker = (await site.Members.FindRoleIdBySlugAsync(site.Tenant, RoleSeeds.Caretaker, CancellationToken.None))!.Value;
        (await TestTenantService.Build(site.Contexts, time: site.Clock).AddMemberAsync(site.Tenant, site.Guest, [caretaker], caller: null)).Should().BeTrue();
    }

    [Fact]
    public async Task A_member_who_joins_again_gets_no_direct_message_until_they_link_their_account_again()
    {
        var site = await SeedAsync("dm-rejoin", Now.UtcDateTime.AddMinutes(1));
        var account = await LinkDiscordAsync(site);
        var rule = await SaveRuleAsync(site, ChannelType.DiscordDm, account);
        site.Clock.Advance(TimeSpan.FromMinutes(1));

        await RejoinAsync(site);
        var rejoined = await FireAsync(site, rule);

        site.Bot.Bodies.Should().BeEmpty("joining again went through removal, which deleted the chat link");
        rejoined.LastError.Should().StartWith("No recipient");

        var raised = await RaisedNoticesAsync(site, rule);
        raised.Keys.Should().Equal([(await ChannelAsync(site, rule)).Id.ToString()], "the owner is told the direct message reaches no one");

        await LinkDiscordAsync(site, account);
        await FireAsync(site, rule);
        site.Bot.Bodies.Should().ContainSingle("the channel sends again once the member links the same account");
    }
}
