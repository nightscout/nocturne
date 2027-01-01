using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.ClientDevices;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.ClientDevices;

[Trait("Category", "Unit")]
public class ClientDeviceServiceTests
{
    private static readonly IReadOnlySet<string> FullDeviceScopes =
        new HashSet<string> { Scope.DeviceNotify, Scope.DeviceActuate };

    private readonly Mock<IAlertDeliveryService> _deliveries = new();
    private readonly Mock<IOAuthGrantService> _grants = new();

    private ClientDeviceService CreateService(NocturneDbContext ctx, ITenantMembershipRepository? members = null)
        => new(ctx.AsFactory(), new OAuthGrantRepository(ctx.AsFactory()), _grants.Object,
            members ?? Mock.Of<ITenantMembershipRepository>(), TestRelayGate.Off, _deliveries.Object, TimeProvider.System, NullLogger<ClientDeviceService>.Instance);

    private static NocturneDbContext CreateContext()
    {
        var ctx = TestDbContextFactory.CreateInMemoryContext();
        ctx.TenantId = Guid.NewGuid();
        return ctx;
    }

    private static RegisterDeviceRequest Req(string installId, string kind, string? label = null) => new()
    {
        InstallId = installId,
        Kind = kind,
        Label = label,
        Capabilities = [DeviceCapabilities.Notify],
    };

    [Fact]
    public async Task RegisterAsync_inserts_new_device_with_filtered_capabilities()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);

        var dto = await svc.RegisterAsync(Guid.NewGuid(), new RegisterDeviceRequest
        {
            InstallId = "install-1",
            Kind = DeviceKinds.Companion,
            Label = "Desk PC",
            Capabilities =
            [
                DeviceCapabilities.Notify,
                DeviceCapabilities.TrayFlash,
                DeviceCapabilities.Torch, // Prelude-only -> dropped
                "bogus",                  // unknown -> dropped
            ],
        }, FullDeviceScopes, null);

        dto.Kind.Should().Be(DeviceKinds.Companion);
        dto.Label.Should().Be("Desk PC");
        dto.Capabilities.Should().BeEquivalentTo([DeviceCapabilities.Notify, DeviceCapabilities.TrayFlash]);
        ctx.ClientDevices.Should().HaveCount(1);
    }

    [Fact]
    public async Task RegisterAsync_is_idempotent_on_install_id()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);

        var first = await svc.RegisterAsync(subject, Req("install-x", DeviceKinds.Prelude, "Old"), FullDeviceScopes, null);
        var second = await svc.RegisterAsync(subject, Req("install-x", DeviceKinds.Prelude, "New label"), FullDeviceScopes, null);

        ctx.ClientDevices.Should().HaveCount(1);
        second.Id.Should().Be(first.Id);
        second.Label.Should().Be("New label");
    }

    [Fact]
    public async Task RegisterAsync_without_a_label_keeps_the_one_the_device_was_renamed_to()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var subject = Guid.NewGuid();
        var first = await svc.RegisterAsync(subject, Req("install-x", DeviceKinds.Prelude, "Old"), FullDeviceScopes, null);
        await svc.RenameAsync(first.Id, subject, "Living room");

        var second = await svc.RegisterAsync(subject, Req("install-x", DeviceKinds.Prelude, null), FullDeviceScopes, null);

        second.Label.Should().Be("Living room");
    }

    [Fact]
    public async Task RegisterAsync_stores_the_grant_it_registered_under()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var grantId = Guid.NewGuid();
        var svc = CreateService(ctx);

        await svc.RegisterAsync(subject, Req("c1", DeviceKinds.Companion), FullDeviceScopes, grantId);

        ctx.ClientDevices.Should().ContainSingle().Which.GrantId.Should().Be(grantId);
    }

    [Fact]
    public async Task RegisterAsync_moves_the_device_to_the_grant_it_is_re_paired_under()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var firstGrant = Guid.NewGuid();
        var secondGrant = Guid.NewGuid();
        var svc = CreateService(ctx);

        var first = await svc.RegisterAsync(subject, Req("c1", DeviceKinds.Companion), FullDeviceScopes, firstGrant);
        await svc.RegisterAsync(subject, Req("c1", DeviceKinds.Companion), FullDeviceScopes, secondGrant);

        var device = ctx.ClientDevices.Should().ContainSingle().Subject;
        device.GrantId.Should().Be(secondGrant);
        device.Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task RegisterAsync_drops_hardware_capabilities_without_actuate_scope()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var notifyOnly = new HashSet<string> { Scope.DeviceNotify };

        var dto = await svc.RegisterAsync(Guid.NewGuid(), new RegisterDeviceRequest
        {
            InstallId = "p1",
            Kind = DeviceKinds.Prelude,
            Capabilities = [DeviceCapabilities.Notify, DeviceCapabilities.Torch, DeviceCapabilities.Vibrate],
        }, notifyOnly, null);

        dto.Capabilities.Should().Equal(DeviceCapabilities.Notify);
    }

    [Fact]
    public async Task RegisterAsync_rejects_unknown_kind()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);

        var act = () => svc.RegisterAsync(Guid.NewGuid(), Req("i", "smartfridge"), FullDeviceScopes, null);

        await act.Should().ThrowAsync<InputRefusedException>().WithMessage("Unknown device kind 'smartfridge'.*");
    }

    [Fact]
    public async Task RegisterAsync_quotes_a_long_unknown_kind_cut_to_the_bound()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var kind = new string('k', 500);

        var act = () => svc.RegisterAsync(Guid.NewGuid(), Req("i", kind), FullDeviceScopes, null);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage($"Unknown device kind '{new string('k', 61)}...'.*");
    }

    [Fact]
    public async Task RegisterAsync_rejects_missing_install_id()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);

        var act = () => svc.RegisterAsync(Guid.NewGuid(), Req("   ", DeviceKinds.Prelude), FullDeviceScopes, null);

        await act.Should().ThrowAsync<InputRefusedException>();
    }

    [Fact]
    public async Task GetForSubjectAsync_returns_only_callers_devices()
    {
        using var ctx = CreateContext();
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        var svc = CreateService(ctx);

        await svc.RegisterAsync(me, Req("a", DeviceKinds.Prelude), FullDeviceScopes, null);
        await svc.RegisterAsync(other, Req("b", DeviceKinds.Companion), FullDeviceScopes, null);

        var mine = await svc.GetForSubjectAsync(me);

        mine.Should().ContainSingle().Which.InstallId.Should().Be("a");
    }

    [Fact]
    public async Task GetForSubjectAsync_names_the_app_a_granted_device_came_through_and_nulls_an_unlinked_one()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var appGrant = SeedAppGrant(ctx, "Prelude");

        await svc.RegisterAsync(subject, Req("linked", DeviceKinds.Prelude), FullDeviceScopes, appGrant);
        await svc.RegisterAsync(subject, Req("unlinked", DeviceKinds.Companion), FullDeviceScopes, null);

        var mine = await svc.GetForSubjectAsync(subject);

        mine.Single(d => d.InstallId == "linked").AppName.Should().Be("Prelude");
        mine.Single(d => d.InstallId == "linked").LinkedToApp.Should().BeTrue();
        mine.Single(d => d.InstallId == "unlinked").AppName.Should().BeNull();
        mine.Single(d => d.InstallId == "unlinked").LinkedToApp.Should().BeFalse();
    }

    [Fact]
    public async Task GetForSubjectAsync_marks_a_device_linked_when_its_grant_client_has_no_name()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var appGrant = SeedAppGrant(ctx, "Prelude");
        ctx.OAuthClients.Single(c => c.DisplayName == "Prelude").DisplayName = null;
        await ctx.SaveChangesAsync();

        await svc.RegisterAsync(subject, Req("unnamed", DeviceKinds.Prelude), FullDeviceScopes, appGrant);

        var device = (await svc.GetForSubjectAsync(subject)).Single();

        device.AppName.Should().BeNull();
        device.LinkedToApp.Should().BeTrue();
    }

    [Fact]
    public async Task GetDeviceCountsByGrantAsync_counts_only_devices_under_each_grant()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var grantA = Guid.NewGuid();
        var grantB = Guid.NewGuid();

        await svc.RegisterAsync(subject, Req("a1", DeviceKinds.Prelude), FullDeviceScopes, grantA);
        await svc.RegisterAsync(subject, Req("a2", DeviceKinds.Companion), FullDeviceScopes, grantA);
        await svc.RegisterAsync(subject, Req("b1", DeviceKinds.Prelude), FullDeviceScopes, grantB);
        await svc.RegisterAsync(subject, Req("none", DeviceKinds.Prelude), FullDeviceScopes, null);

        var counts = await svc.GetDeviceCountsByGrantAsync([grantA, grantB, Guid.NewGuid()]);

        counts[grantA].Should().Be(2);
        counts[grantB].Should().Be(1);
        counts.Should().HaveCount(2);
    }

    private static Guid SeedAppGrant(NocturneDbContext ctx, string displayName)
    {
        var client = new OAuthClientEntity
        {
            Id = Guid.CreateVersion7(),
            ClientId = $"client-{displayName.ToLowerInvariant()}",
            DisplayName = displayName,
        };
        var grant = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = Guid.NewGuid(),
            GrantType = OAuthGrantTypes.App,
            Scopes = [],
            ClientEntityId = client.Id,
            Client = client,
        };
        ctx.OAuthClients.Add(client);
        ctx.OAuthGrants.Add(grant);
        ctx.SaveChanges();
        return grant.Id;
    }

    [Fact]
    public async Task RegisterAsync_rejects_cross_subject_takeover()
    {
        using var ctx = CreateContext();
        var owner = Guid.NewGuid();
        var attacker = Guid.NewGuid();
        var svc = CreateService(ctx);

        await svc.RegisterAsync(owner, Req("shared-install", DeviceKinds.Prelude, "Owner"), FullDeviceScopes, null);

        var act = () => svc.RegisterAsync(attacker, Req("shared-install", DeviceKinds.Prelude, "Hijack"), FullDeviceScopes, null);

        await act.Should().ThrowAsync<ConflictRefusedException>();
        ctx.ClientDevices.Should().ContainSingle().Which.SubjectId.Should().Be(owner);
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, true)]
    [InlineData(DeviceKinds.Companion, true)]
    [InlineData(DeviceKinds.Companion, false)]
    public async Task RegisterAsync_by_another_credential_leaves_an_alert_screen_as_it_is(string kind, bool hasGrant)
    {
        using var ctx = CreateContext();
        var (subject, grant) = (Guid.NewGuid(), Guid.NewGuid());
        var svc = CreateService(ctx);
        await svc.RegisterAsync(subject, Req("d1", DeviceKinds.Tv), FullDeviceScopes, grant);

        var act = () => svc.RegisterAsync(subject, Req("d1", kind), FullDeviceScopes, hasGrant ? Guid.NewGuid() : null);

        await act.Should().ThrowAsync<ConflictRefusedException>();
        var device = ctx.ClientDevices.AsNoTracking().Should().ContainSingle().Subject;
        (device.Kind, device.GrantId).Should().Be((DeviceKinds.Tv, grant));
        await svc.RegisterAsync(subject, Req("d1", DeviceKinds.Tv), FullDeviceScopes, grant);
    }

    [Fact]
    public async Task RegisterAsync_isolates_install_id_across_tenants()
    {
        using var ctx = TestDbContextFactory.CreateInMemoryContext();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var svc = CreateService(ctx);

        ctx.TenantId = tenantA;
        await svc.RegisterAsync(Guid.NewGuid(), Req("shared", DeviceKinds.Prelude), FullDeviceScopes, null);

        ctx.TenantId = tenantB;
        await svc.RegisterAsync(Guid.NewGuid(), Req("shared", DeviceKinds.Prelude), FullDeviceScopes, null);

        var all = ctx.ClientDevices.IgnoreQueryFilters().ToList();
        all.Should().HaveCount(2);
        all.Select(d => d.TenantId).Should().BeEquivalentTo([tenantA, tenantB]);
    }

    private static void SeedDeviceActionExcursion(
        NocturneDbContext ctx,
        string targetKind,
        string metadataJson,
        bool open = true,
        bool acknowledged = false,
        DateTime? endedAt = null,
        DateTime? snoozedUntil = null,
        string? suppressionReason = null,
        int fromLevel = 0,
        int? sentAgainAtLevel = null,
        DateTime? otherChannelStopsAt = null,
        bool isTest = false)
    {
        var rule = new AlertRuleEntity
        {
            Id = Guid.NewGuid(),
            Name = "Urgent Low",
            Severity = AlertRuleSeverity.Critical,
            IsEnabled = true,
        };
        rule.Channels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.NewGuid(),
            ChannelType = ChannelType.DeviceAction,
            Destination = targetKind,
            Metadata = metadataJson,
            FromLevel = fromLevel,
        });
        rule.Channels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.NewGuid(),
            ChannelType = ChannelType.Webhook,
            Destination = "https://alerts.example.test/hook",
            StopsAt = otherChannelStopsAt,
        });
        ctx.AlertRules.Add(rule);
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            AlertRuleId = rule.Id,
            StartedAt = DateTime.UtcNow,
            EndedAt = endedAt ?? (open ? null : DateTime.UtcNow),
            AcknowledgedAt = acknowledged ? DateTime.UtcNow : null,
        };
        ctx.AlertExcursions.Add(excursion);
        ctx.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            AlertExcursionId = excursion.Id,
            TriggeredAt = DateTime.UtcNow,
            SnoozedUntil = snoozedUntil,
            SnoozeCount = snoozedUntil is null ? 0 : 1,
            SuppressionReason = suppressionReason,
            RenotifiedAt = sentAgainAtLevel is null ? null : DateTime.UtcNow,
            RenotifyLevel = sentAgainAtLevel ?? 0,
            IsTest = isTest,
            ResolvedAt = isTest ? DateTime.UtcNow : null,
        });
    }

    private async Task<(ClientDeviceService svc, Guid deviceId, Guid subject)> CompanionWithExcursionAsync(
        NocturneDbContext ctx, bool acknowledged = false, DateTime? snoozedUntil = null,
        string? suppressionReason = null, int fromLevel = 0, int? sentAgainAtLevel = null,
        DateTime? otherChannelStopsAt = null, DateTime? endedAt = null, bool isTest = false,
        string capability = DeviceCapabilities.Notify)
    {
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [capability],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}",
            acknowledged: acknowledged, snoozedUntil: snoozedUntil, suppressionReason: suppressionReason,
            fromLevel: fromLevel, sentAgainAtLevel: sentAgainAtLevel, otherChannelStopsAt: otherChannelStopsAt,
            endedAt: endedAt, isTest: isTest);
        await ctx.SaveChangesAsync();
        return (svc, device.Id, subject);
    }

    [Fact]
    public async Task GetActiveIntentsAsync_reports_a_snoozed_excursion_as_snoozed_so_devices_withdraw()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx, snoozedUntil: DateTime.UtcNow.AddMinutes(15));

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle();
        intents[0].Intent.Should().Be("snoozed");
        intents[0].Acknowledged.Should().BeFalse("a snooze is not an acknowledgement");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_reopens_the_intent_once_the_snooze_lapses()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx, snoozedUntil: DateTime.UtcNow.AddSeconds(-1));

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle();
        intents[0].Intent.Should().Be("opened");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_reports_an_excursion_do_not_disturb_silenced_as_silenced()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx, suppressionReason: "dnd:all");

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("silenced");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_reports_an_alert_a_superseding_rule_silenced_as_silenced()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx);
        ctx.AlertExcursions.Single().SilencedAt = DateTime.UtcNow;
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("silenced");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_leaves_out_the_open_alert_of_a_rule_that_was_turned_off()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx);
        ctx.AlertRules.Single().IsEnabled = false;
        await ctx.SaveChangesAsync();

        (await svc.GetActiveIntentsAsync(deviceId, subject)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task GetActiveIntentsAsync_leaves_out_an_excursion_not_yet_sent_at_the_channels_level(int? sentAgainAtLevel)
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx, fromLevel: 2, sentAgainAtLevel: sentAgainAtLevel);

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_opens_the_intent_once_the_alert_is_sent_at_the_channels_level()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx, fromLevel: 2, sentAgainAtLevel: 2);

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_opens_a_later_level_channel_when_no_lower_channel_sends()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx, fromLevel: 2, otherChannelStopsAt: DateTime.UtcNow.AddDays(-1));

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened",
            "the opening went to the lowest level with a channel that sends");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveIntentsAsync_keeps_an_alert_its_latest_send_took_to_the_device_after_a_lower_channel_is_added(
        bool sinceTheLatestSend)
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx, fromLevel: 2, sentAgainAtLevel: sinceTheLatestSend ? null : 1);
        ctx.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = Guid.NewGuid(),
            AlertInstanceId = ctx.AlertInstances.Single().Id,
            AlertRuleChannelId = null,
            ChannelType = ChannelType.DeviceAction,
            Destination = DeviceKinds.Companion,
            Status = "delivered",
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
        });
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        if (sinceTheLatestSend)
            intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
        else
            intents.Should().BeEmpty("the latest send went to the lower channel");
    }

    private static async Task<Guid> SeedDeliveryAsync(
        NocturneDbContext ctx, string? error, string kind = DeviceKinds.Companion, int minutesAgo = 0, string status = "failed")
    {
        var id = Guid.NewGuid();
        ctx.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = id,
            AlertInstanceId = ctx.AlertInstances.Single().Id,
            ChannelType = ChannelType.DeviceAction,
            Destination = kind,
            Status = status,
            LastError = error,
            CreatedAt = DateTime.UtcNow.AddMinutes(-minutesAgo),
        });
        await ctx.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task GetActiveIntentsAsync_records_an_alert_with_no_delivery_yet_as_delivered_once_the_device_takes_it()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx);
        var missed = await SeedDeliveryAsync(ctx, DeviceActionProvider.NotConnected);
        var keptBack = await SeedDeliveryAsync(ctx, DeviceActionProvider.RateLimited);
        var notSettled = await SeedDeliveryAsync(ctx, null, status: "pending");
        await SeedDeliveryAsync(ctx, null, status: "delivered");
        await SeedDeliveryAsync(ctx, DeviceActionProvider.NotConnected, DeviceKinds.Prelude);
        await SeedDeliveryAsync(ctx, "The channel was muted");

        await svc.GetActiveIntentsAsync(deviceId, subject);

        _deliveries.Invocations.Should().OnlyContain(i => i.Method.Name == nameof(IAlertDeliveryService.MarkDeliveredAsync));
        _deliveries.Invocations.Select(i => i.Arguments[0]).Should().BeEquivalentTo([missed, keptBack, notSettled]);
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("snoozed")]
    [InlineData("sent again since")]
    [InlineData("the device can do nothing the rule asks for")]
    public async Task GetActiveIntentsAsync_records_nothing_when_the_device_does_not_alert_for_the_send(string because)
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx,
            acknowledged: because == "acknowledged",
            snoozedUntil: because == "snoozed" ? DateTime.UtcNow.AddMinutes(15) : null,
            sentAgainAtLevel: because == "sent again since" ? 0 : null,
            capability: because.StartsWith("the device can do nothing") ? DeviceCapabilities.TrayFlash : DeviceCapabilities.Notify);
        await SeedDeliveryAsync(ctx, DeviceActionProvider.NotConnected, minutesAgo: 5);

        await svc.GetActiveIntentsAsync(deviceId, subject);

        _deliveries.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetActiveIntentsAsync_gives_the_device_its_alert_when_recording_it_fails_or_does_not_end(bool stalls)
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx);
        await SeedDeliveryAsync(ctx, DeviceActionProvider.NotConnected);
        _deliveries
            .Setup(d => d.MarkDeliveredAsync(It.IsAny<Guid>(), null, null, It.IsAny<CancellationToken>()))
            .Returns((Guid _, string? _, string? _, CancellationToken ct) =>
                stalls ? Task.Delay(Timeout.Infinite, ct) : throw new NpgsqlException("The connection was closed"));

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject).WaitAsync(TimeSpan.FromSeconds(20));

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
        _deliveries.Invocations.Should().ContainSingle();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_returns_the_other_alerts_when_the_members_cannot_be_read()
    {
        using var ctx = CreateContext();
        var (_, deviceId, subject) = await CompanionWithExcursionAsync(ctx);
        var reached = ctx.AlertExcursions.Single().Id;
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}", fromLevel: 2);
        await ctx.SaveChangesAsync();
        var later = ctx.AlertExcursions.Single(e => e.Id != reached);
        ctx.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.NewGuid(),
            AlertRuleId = later.AlertRuleId,
            ChannelType = ChannelType.InApp,
            Destination = Guid.NewGuid().ToString(),
        });
        await ctx.SaveChangesAsync();
        var members = new Mock<ITenantMembershipRepository>();
        members
            .Setup(m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("The members cannot be read"));

        var intents = await CreateService(ctx, members.Object).GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.ExcursionId.Should().Be(reached);
        members.Verify(
            m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetActiveIntentsAsync_opens_the_intent_while_one_unresolved_instance_is_not_silenced()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(ctx, suppressionReason: "dnd:all");
        ctx.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            AlertExcursionId = ctx.AlertExcursions.Single().Id,
            TriggeredAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_shows_a_test_fire_to_a_later_level_channel()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx, fromLevel: 2, endedAt: DateTime.UtcNow.AddSeconds(90), isTest: true);

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle().Which.Intent.Should().Be("opened");
    }

    private async Task<IReadOnlyList<DeviceActionIntent>> TvIntentsAsync(
        NocturneDbContext ctx, string ruleTargets, Action<AlertExcursionEntity>? change = null,
        int fromLevel = 0, bool isTest = false, bool readsAlerts = true)
    {
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var tv = await svc.RegisterAsync(subject, Req("tv1", DeviceKinds.Tv, "Living room"), FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, ruleTargets, "{\"capabilities\":[\"notify\"]}", fromLevel: fromLevel,
            endedAt: isTest ? DateTime.UtcNow.AddSeconds(90) : null, isTest: isTest);
        await ctx.SaveChangesAsync();
        change?.Invoke(ctx.AlertExcursions.Single());
        await ctx.SaveChangesAsync();
        return (await svc.GetActiveIntentsAsync(tv.Id, subject, readsAlerts))!;
    }

    [Fact]
    public async Task GetActiveIntentsAsync_does_not_answer_a_tv_that_may_not_read_alerts_as_if_there_were_none()
    {
        using var ctx = CreateContext();

        (await TvIntentsAsync(ctx, DeviceKinds.Tv, readsAlerts: false)).Should().BeNull();
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, 0, true)]
    [InlineData(DeviceKinds.Tv, 2, false)]
    [InlineData(DeviceKinds.Companion, 0, false)]
    public async Task GetActiveIntentsAsync_gives_a_tv_every_open_alert_and_says_whether_its_rule_asked(
        string ruleTargets, int fromLevel, bool requested)
    {
        using var ctx = CreateContext();

        var intents = await TvIntentsAsync(ctx, ruleTargets, fromLevel: fromLevel);

        intents.Should().ContainSingle().Which.Should().Match<DeviceActionIntent>(i =>
            i.Intent == "opened" && i.RequestedByRule == requested && i.TargetKind == DeviceKinds.Tv
            && i.Capabilities.SequenceEqual(new[] { DeviceCapabilities.Notify }));
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, 1)]
    [InlineData(DeviceKinds.Companion, 0)]
    public async Task GetActiveIntentsAsync_gives_a_tv_only_the_test_fires_sent_to_it(string ruleTargets, int count)
    {
        using var ctx = CreateContext();

        (await TvIntentsAsync(ctx, ruleTargets, isTest: true)).Should().HaveCount(count);
    }

    [Theory]
    [InlineData(AlertExcursion.AutoAcknowledgedBy, "opened")]
    [InlineData("Rhys", "acknowledged")]
    public async Task GetActiveIntentsAsync_reads_only_a_persons_acknowledgement_as_an_answer_on_a_tv(string by, string intent)
    {
        using var ctx = CreateContext();

        var intents = await TvIntentsAsync(ctx, DeviceKinds.Tv, e =>
        {
            e.AcknowledgedAt = DateTime.UtcNow;
            e.AcknowledgedBy = by;
        });

        intents.Should().ContainSingle().Which.Intent.Should().Be(intent);
    }

    [Fact]
    public async Task GetActiveIntentsAsync_acknowledgement_wins_over_snooze()
    {
        using var ctx = CreateContext();
        var (svc, deviceId, subject) = await CompanionWithExcursionAsync(
            ctx, acknowledged: true, snoozedUntil: DateTime.UtcNow.AddMinutes(15));

        var intents = await svc.GetActiveIntentsAsync(deviceId, subject);

        intents.Should().ContainSingle();
        intents[0].Intent.Should().Be("acknowledged");
        intents[0].Acknowledged.Should().BeTrue();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_returns_intent_with_capabilities_narrowed_to_device()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify, DeviceCapabilities.TrayFlash],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\",\"tray_flash\",\"torch\"]}");
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().ContainSingle();
        intents[0].RuleName.Should().Be("Urgent Low");
        intents[0].Severity.Should().Be(AlertRuleSeverity.Critical);
        // torch dropped — the device only has notify + tray_flash
        intents[0].Capabilities.Should().BeEquivalentTo(["notify", "tray_flash"]);
    }

    [Fact]
    public async Task GetActiveIntentsAsync_reports_a_muted_excursion_as_acknowledged_only_to_the_muting_members_devices()
    {
        using var ctx = CreateContext();
        var muter = Guid.NewGuid();
        var other = Guid.NewGuid();
        var svc = CreateService(ctx);
        var mutersDevice = await svc.RegisterAsync(muter, Req("m1", DeviceKinds.Companion), FullDeviceScopes, null);
        var othersDevice = await svc.RegisterAsync(other, Req("o1", DeviceKinds.Companion), FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}");
        await ctx.SaveChangesAsync();
        ctx.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
        {
            Id = Guid.NewGuid(),
            SubjectId = muter,
            AlertExcursionId = ctx.AlertExcursions.Single().Id,
        });
        await ctx.SaveChangesAsync();

        var mutersIntent = (await svc.GetActiveIntentsAsync(mutersDevice.Id, muter)).Should().ContainSingle().Subject;
        var othersIntent = (await svc.GetActiveIntentsAsync(othersDevice.Id, other)).Should().ContainSingle().Subject;

        mutersIntent.Acknowledged.Should().BeTrue();
        mutersIntent.Intent.Should().Be("acknowledged");
        othersIntent.Acknowledged.Should().BeFalse("one member's mute never silences another member's devices");
        othersIntent.Intent.Should().Be("opened");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_empty_for_local_engine_device()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "p1",
            Kind = DeviceKinds.Prelude,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Prelude, "{\"capabilities\":[\"notify\"]}");
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_empty_when_device_not_owned_by_caller()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(Guid.NewGuid(), new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}");
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, Guid.NewGuid());

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_excludes_resolved_excursions()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}", open: false);
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_includes_test_fire_excursion_within_window()
    {
        // A device_action test fire ends its excursion in the near future
        // (AlertDeliveryService.DeviceActionTestFireWindow) so it surfaces here until the
        // window passes.
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}",
            endedAt: DateTime.UtcNow.AddSeconds(90));
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().ContainSingle();
        intents[0].Capabilities.Should().Equal("notify");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_excludes_test_fire_excursion_after_window()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}",
            endedAt: DateTime.UtcNow.AddSeconds(-1));
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_marks_acknowledged_excursion()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}", acknowledged: true);
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().ContainSingle();
        intents[0].Acknowledged.Should().BeTrue();
        intents[0].Intent.Should().Be("acknowledged");
    }

    [Fact]
    public async Task GetActiveIntentsAsync_tolerates_malformed_channel_metadata()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "not valid json");
        await ctx.SaveChangesAsync();

        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().ContainSingle();
        intents[0].Capabilities.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIntentsAsync_isolates_excursions_across_tenants()
    {
        using var ctx = TestDbContextFactory.CreateInMemoryContext();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);

        ctx.TenantId = tenantA;
        var device = await svc.RegisterAsync(subject, new RegisterDeviceRequest
        {
            InstallId = "c1",
            Kind = DeviceKinds.Companion,
            Capabilities = [DeviceCapabilities.Notify],
        }, FullDeviceScopes, null);

        // Seed an open excursion under a DIFFERENT tenant.
        ctx.TenantId = tenantB;
        SeedDeviceActionExcursion(ctx, DeviceKinds.Companion, "{\"capabilities\":[\"notify\"]}");
        await ctx.SaveChangesAsync();

        // Query as the device's tenant — tenant B's excursion must be invisible.
        ctx.TenantId = tenantA;
        var intents = await svc.GetActiveIntentsAsync(device.Id, subject);

        intents.Should().BeEmpty();
    }

    [Fact]
    public async Task RenameAsync_updates_label_for_owner()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("c1", DeviceKinds.Companion, "Old"), FullDeviceScopes, null);

        var updated = await svc.RenameAsync(device.Id, subject, "New");

        updated.Should().NotBeNull();
        updated!.Label.Should().Be("New");
    }

    [Fact]
    public async Task RenameAsync_returns_null_for_non_owner()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(Guid.NewGuid(), Req("c1", DeviceKinds.Companion), FullDeviceScopes, null);

        var updated = await svc.RenameAsync(device.Id, Guid.NewGuid(), "Hijack");

        updated.Should().BeNull();
    }

    [Fact]
    public async Task DeleteAsync_removes_owned_device()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("c1", DeviceKinds.Companion), FullDeviceScopes, null);

        var removed = await svc.DeleteAsync(device.Id, subject, callerGrantId: null, isAccountHolder: true);

        removed.Should().Be(DeviceRemoval.Removed);
        ctx.ClientDevices.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, true)]
    [InlineData(DeviceKinds.Companion, false)]
    public async Task DeleteAsync_by_the_person_ends_the_access_of_an_alert_screen_and_of_no_other_device(
        string kind, bool endsAccess)
    {
        using var ctx = CreateContext();
        var (subject, grant) = (Guid.NewGuid(), Guid.NewGuid());
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("d1", kind), FullDeviceScopes, grant);

        (await svc.DeleteAsync(device.Id, Guid.NewGuid(), callerGrantId: null, isAccountHolder: true))
            .Should().Be(DeviceRemoval.NotFound);
        _grants.VerifyNoOtherCalls();
        (await svc.DeleteAsync(device.Id, subject, callerGrantId: null, isAccountHolder: true))
            .Should().Be(DeviceRemoval.Removed);

        _grants.Verify(g => g.RevokeGrantAsync(grant, It.IsAny<CancellationToken>()), endsAccess ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task DeleteAsync_lets_an_alert_screen_end_its_own_access()
    {
        using var ctx = CreateContext();
        var (subject, grant) = (Guid.NewGuid(), Guid.NewGuid());
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("d1", DeviceKinds.Tv), FullDeviceScopes, grant);

        (await svc.DeleteAsync(device.Id, subject, callerGrantId: grant, isAccountHolder: false))
            .Should().Be(DeviceRemoval.Removed);

        _grants.Verify(g => g.RevokeGrantAsync(grant, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteAsync_by_another_credential_leaves_an_alert_screen_its_access(bool hasGrant)
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("d1", DeviceKinds.Tv), FullDeviceScopes, Guid.NewGuid());

        (await svc.DeleteAsync(device.Id, subject, hasGrant ? Guid.NewGuid() : null, isAccountHolder: false))
            .Should().Be(DeviceRemoval.NeedsAccountHolder);

        _grants.VerifyNoOtherCalls();
        ctx.ClientDevices.Should().ContainSingle();
    }

    [Fact]
    public async Task DeleteAsync_by_another_credential_removes_a_device_that_keeps_its_access()
    {
        using var ctx = CreateContext();
        var subject = Guid.NewGuid();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(subject, Req("d1", DeviceKinds.Companion), FullDeviceScopes, Guid.NewGuid());

        (await svc.DeleteAsync(device.Id, subject, callerGrantId: Guid.NewGuid(), isAccountHolder: false))
            .Should().Be(DeviceRemoval.Removed);

        _grants.VerifyNoOtherCalls();
        ctx.ClientDevices.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteAsync_refuses_non_owner()
    {
        using var ctx = CreateContext();
        var svc = CreateService(ctx);
        var device = await svc.RegisterAsync(Guid.NewGuid(), Req("c1", DeviceKinds.Companion), FullDeviceScopes, null);

        var removed = await svc.DeleteAsync(device.Id, Guid.NewGuid(), callerGrantId: null, isAccountHolder: true);

        removed.Should().Be(DeviceRemoval.NotFound);
        ctx.ClientDevices.Should().ContainSingle();
    }
}
