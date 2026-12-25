using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="AlertRuleRepository"/> over an InMemory store: what a write stores, how a channel
/// replacement carries a secret over, and that a repository over a unit stages its writes for the
/// unit's owner to save.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRuleRepositoryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherTenant = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 9, 0, 0, TimeSpan.Zero);

    private readonly DbContextOptions<NocturneDbContext> _options = new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"alert_rule_repo_{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;

    private readonly FakeTimeProvider _clock = new(Now);

    private NocturneDbContext Db() => new(_options) { TenantId = Tenant };

    private AlertRuleRepository Repository(NocturneDbContext seed) =>
        new(new TestNocturneDbContextFactory(seed), _clock);

    private static AlertRuleWrite Low(string body = """{"schema_version":2,"operator":"<","value":70}""") => new(
        "Low", "desc", AlertConditionType.Threshold, body, RuleScopeClass.Low, AlertRuleSeverity.Warning,
        IsEnabled: true, SortOrder: 3, AllowThroughDnd: false, AutoResolveEnabled: false,
        AutoResolveParams: null, ClientConfiguration: "{}");

    [Fact]
    public async Task CreateStoresTheRuleItsTagsAndItsChannelsInOrder()
    {
        await using var db = Db();
        var repo = Repository(db);

        var id = await repo.CreateAsync(
            new NewAlertRule(
                Low(),
                [
                    new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, "A", "{\"k\":1}", "cipher-a"),
                    new AlertRuleChannelWrite(ChannelType.InApp, "member", null, null, null),
                ],
                ManagedBy: "tracker:1",
                StarterKind: StarterAlertKind.Low),
            CancellationToken.None);

        await using var check = Db();
        var stored = await check.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == id);
        stored.TenantId.Should().Be(Tenant);
        stored.Name.Should().Be("Low");
        stored.ScopeClass.Should().Be(RuleScopeClass.Low);
        stored.SortOrder.Should().Be(3);
        stored.ManagedBy.Should().Be("tracker:1");
        stored.StarterKind.Should().Be(StarterAlertKind.Low);
        stored.CreatedAt.Should().Be(Now.UtcDateTime);
        stored.UpdatedAt.Should().Be(Now.UtcDateTime);
        stored.Channels.OrderBy(c => c.SortOrder).Select(c => (c.ChannelType, c.Destination, c.Secret, c.TenantId, c.CreatedAt))
            .Should().Equal(
                (ChannelType.Webhook, "https://a.example", "cipher-a", Tenant, Now.UtcDateTime),
                (ChannelType.InApp, "member", null, Tenant, Now.UtcDateTime));
    }

    [Fact]
    public async Task ARulesPresetIsLinkedToTheRulesItSupersedesCreatedBeforeIt()
    {
        await using var db = Db();
        var repo = Repository(db);

        var low = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "low"), CancellationToken.None);
        var soon = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low_soon"), CancellationToken.None);
        var urgent = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low"), CancellationToken.None);

        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == urgent)).Supersedes.Should().BeEquivalentTo([low, soon]);
        (await check.AlertRules.SingleAsync(r => r.Id == low)).Supersedes.Should().BeNullOrEmpty();
        (await check.AlertRules.SingleAsync(r => r.Id == low)).Preset.Should().Be("low");
    }

    [Fact]
    public async Task ARulesPresetIsLinkedToTheRuleThatSupersedesItCreatedBeforeIt()
    {
        await using var db = Db();
        var repo = Repository(db);

        var urgent = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low"), CancellationToken.None);
        var low = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "low"), CancellationToken.None);
        var high = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "high"), CancellationToken.None);

        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == urgent)).Supersedes.Should().Equal(low);
        (await check.AlertRules.SingleAsync(r => r.Id == high)).Supersedes.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task ARuleWithoutAPresetIsNotLinked()
    {
        await using var db = Db();
        var repo = Repository(db);

        var urgent = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low"), CancellationToken.None);
        await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);

        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == urgent)).Supersedes.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task APresetLinkThatWouldCloseACycleIsLeftOut()
    {
        await using var db = Db();
        var repo = Repository(db);

        var urgent = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low"), CancellationToken.None);
        var low = await repo.CreateAsync(
            new NewAlertRule(Low() with { Supersedes = [urgent] }, [], Preset: "low"), CancellationToken.None);

        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == urgent)).Supersedes.Should().BeNullOrEmpty();
        (await check.AlertRules.SingleAsync(r => r.Id == low)).Supersedes.Should().Equal(urgent);
    }

    [Theory]
    [InlineData("low", "urgent_low_soon")]
    [InlineData("urgent_low_soon", "low")]
    public async Task APresetLinkOverAMoreSevereRuleIsLeftOutAndTheOtherIsMade(string first, string second)
    {
        await using var db = Db();
        var repo = Repository(db);

        foreach (var preset in new[] { first, second })
            await repo.CreateAsync(
                new NewAlertRule(
                    Low() with { Severity = preset == "low" ? AlertRuleSeverity.Warning : AlertRuleSeverity.Critical }, [], Preset: preset),
                CancellationToken.None);
        var urgent = await repo.CreateAsync(new NewAlertRule(Low(), [], Preset: "urgent_low"), CancellationToken.None);

        await using var check = Db();
        var low = await check.AlertRules.SingleAsync(r => r.Preset == "low");
        (await check.AlertRules.SingleAsync(r => r.Id == urgent)).Supersedes.Should().Equal(low.Id);
    }

    [Fact]
    public async Task UpdateSetsTheWriteAndStampsUpdatedLeavingTagsAndChannels()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "member", null, null, null)], ManagedBy: "tracker:1"),
            CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));

        var updated = await repo.UpdateAsync(id, Low() with { Name = "Lower", IsEnabled = false, ReviewReason = "repaired" }, CancellationToken.None);

        updated.Should().BeTrue();
        await using var check = Db();
        var stored = await check.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == id);
        stored.Name.Should().Be("Lower");
        stored.IsEnabled.Should().BeFalse();
        stored.ReviewReason.Should().Be("repaired");
        stored.ManagedBy.Should().Be("tracker:1");
        stored.UpdatedAt.Should().Be(Now.UtcDateTime.AddHours(1));
        stored.CreatedAt.Should().Be(Now.UtcDateTime);
        stored.Channels.Should().ContainSingle();
    }

    [Fact]
    public async Task SetManagedFieldsWritesOnlyTheManagedFieldsAndStampsUpdated()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(
                Low() with { AllowThroughDnd = true, Renotify = new AlertRenotify(15), ClientConfiguration = "{\"a\":1}" },
                [new AlertRuleChannelWrite(ChannelType.InApp, "member", null, null, null)]),
            CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        var fields = new AlertRuleManagedFields(
            "Renamed", new ManagedText("other"), AlertConditionType.TrackerAge, "{\"minutes\":5}", RuleScopeClass.Undirected,
            AlertRuleSeverity.Critical, new ManagedText("repaired"));

        (await repo.SetManagedFieldsAsync(id, fields, CancellationToken.None)).Should().BeTrue();

        await using var check = Db();
        var stored = await check.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == id);
        (stored.Name, stored.Description, stored.ConditionType, stored.ConditionParams, stored.ScopeClass, stored.Severity, stored.ReviewReason)
            .Should().Be(("Renamed", "other", AlertConditionType.TrackerAge, "{\"minutes\":5}", RuleScopeClass.Undirected, AlertRuleSeverity.Critical, "repaired"));
        stored.UpdatedAt.Should().Be(Now.UtcDateTime.AddHours(1));
        stored.AllowThroughDnd.Should().BeTrue();
        stored.SortOrder.Should().Be(3);
        stored.ClientConfiguration.Should().Be("{\"a\":1}");
        AlertRenotify.FromStored(stored.Renotify)!.IntervalMinutes.Should().Be(15);
        stored.IsEnabled.Should().BeTrue();
        stored.Channels.Should().ContainSingle();
    }

    [Fact]
    public async Task SetManagedFieldsKeepsTheStoredDescriptionWhenGivenNoneAndClearsItWhenGivenNull()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);
        var keep = new AlertRuleManagedFields("n", null, AlertConditionType.Threshold, "{}", RuleScopeClass.Low, AlertRuleSeverity.Info, new ManagedText(null));

        await repo.SetManagedFieldsAsync(id, keep, CancellationToken.None);
        await using (var check = Db())
            (await check.AlertRules.SingleAsync(r => r.Id == id)).Description.Should().Be("desc");

        await repo.SetManagedFieldsAsync(id, keep with { Description = new ManagedText(null) }, CancellationToken.None);
        await using (var check = Db())
            (await check.AlertRules.SingleAsync(r => r.Id == id)).Description.Should().BeNull();
    }

    [Fact]
    public async Task TurningTheRuleOffThroughSetManagedFieldsSetsTheReasonWritingNothingElse()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low() with { AllowThroughDnd = true, Renotify = new AlertRenotify(15) }, []),
            CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));

        (await repo.SetManagedFieldsAsync(id, new AlertRuleManagedFields(IsEnabled: false, ReviewReason: new ManagedText("repaired")), CancellationToken.None)).Should().BeTrue();

        await using var check = Db();
        var stored = await check.AlertRules.SingleAsync(r => r.Id == id);
        (stored.IsEnabled, stored.ReviewReason).Should().Be((false, "repaired"));
        stored.UpdatedAt.Should().Be(Now.UtcDateTime.AddHours(1));
        (stored.Name, stored.Severity, stored.AllowThroughDnd).Should().Be(("Low", AlertRuleSeverity.Warning, true));
        AlertRenotify.FromStored(stored.Renotify)!.IntervalMinutes.Should().Be(15);
    }

    [Fact]
    public async Task ANarrowWriteToARuleThatIsGoneChangesNothing()
    {
        await using var db = Db();
        var repo = Repository(db);
        var fields = new AlertRuleManagedFields("n", null, AlertConditionType.TrackerAge, "{}", RuleScopeClass.Undirected, AlertRuleSeverity.Info, null);

        (await repo.SetManagedFieldsAsync(Guid.NewGuid(), fields, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task AWriteToARuleTheTenantDoesNotHaveChangesNothing()
    {
        await using var db = Db();
        var repo = Repository(db);

        (await repo.UpdateAsync(Guid.NewGuid(), Low(), CancellationToken.None)).Should().BeFalse();
        (await repo.SetEnabledAsync(Guid.NewGuid(), true, CancellationToken.None)).Should().BeNull();
        (await repo.DeleteAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
        (await repo.ReplaceChannelsAsync(Guid.NewGuid(), [], null, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ReplacingChannelsCarriesASecretOverByTypeAndDestinationAndKeepsWhatIsAskedFor()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(),
            [
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, Secret: "cipher-a"),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://b.example", null, null, null, Secret: "cipher-b"),
                new AlertRuleChannelWrite(ChannelType.InApp, "other-member", null, null, null),
            ]),
            CancellationToken.None);

        await repo.ReplaceChannelsAsync(
            id,
            [
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, KeepsStoredSecret: true),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://b.example", null, null, null, Secret: null),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://c.example", null, null, null, KeepsStoredSecret: true),
            ],
            kept: c => c.ChannelType == ChannelType.InApp,
            CancellationToken.None);

        await using var check = Db();
        var channels = await check.AlertRuleChannels.Where(c => c.AlertRuleId == id).OrderBy(c => c.SortOrder).ToListAsync();
        channels.Select(c => (c.Destination, c.Secret, c.SortOrder)).Should().Equal(
            ("https://a.example", "cipher-a", 0),
            ("https://b.example", null, 1),
            ("https://c.example", null, 2),
            ("other-member", null, 3));
    }

    private static AlertRuleChannelWrite Webhook(string destination, string? metadata = null, bool keepsSecret = false) =>
        new(ChannelType.Webhook, destination, null, null, null, Metadata: metadata, KeepsStoredSecret: keepsSecret);

    private async Task<List<AlertRuleChannelEntity>> ChannelsAsync(Guid rule)
    {
        await using var check = Db();
        return await check.AlertRuleChannels.AsNoTracking().Where(c => c.AlertRuleId == rule).OrderBy(c => c.SortOrder).ToListAsync();
    }

    [Fact]
    public async Task ReplacingChannelsWritesOverTheRowOfEachTypeAndDestinationAndDeletesOrInsertsOnlyTheRest()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [Webhook("https://a.example"), Webhook("https://b.example"), Webhook("https://c.example")]), CancellationToken.None);
        var before = (await ChannelsAsync(id)).ToDictionary(c => c.Destination);
        _clock.Advance(TimeSpan.FromHours(1));

        await repo.ReplaceChannelsAsync(
            id,
            [
                Webhook("https://c.example") with { DestinationLabel = "C", Metadata = "{\"k\":1}", Secret = "cipher-c", FromLevel = 2 },
                Webhook("https://d.example"),
                Webhook("https://a.example"),
            ],
            kept: null,
            CancellationToken.None);

        var after = await ChannelsAsync(id);
        after.Select(c => (c.Destination, c.SortOrder)).Should().Equal(
            ("https://c.example", 0), ("https://d.example", 1), ("https://a.example", 2));
        (after[0].Id, after[0].CreatedAt).Should().Be((before["https://c.example"].Id, before["https://c.example"].CreatedAt));
        (after[0].DestinationLabel, after[0].Metadata, after[0].Secret, after[0].FromLevel).Should().Be(("C", "{\"k\":1}", "cipher-c", 2));
        before.Values.Select(c => c.Id).Should().NotContain(after[1].Id);
        after[1].CreatedAt.Should().Be(Now.UtcDateTime.AddHours(1));
        after[2].Id.Should().Be(before["https://a.example"].Id);
    }

    [Fact]
    public async Task ChannelsOfOneTypeAndDestinationKeepTheRowThatHoldsTheirMetadata()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [Webhook("https://a.example", "{\"n\":1}"), Webhook("https://a.example", "{\"n\":2}")]), CancellationToken.None);
        var before = (await ChannelsAsync(id)).ToDictionary(c => c.Metadata!);

        await repo.ReplaceChannelsAsync(
            id,
            [Webhook("https://a.example", "{\"n\":3}"), Webhook("https://a.example", "{ \"n\": 1 }"), Webhook("https://a.example", "{\"n\":4}")],
            kept: null,
            CancellationToken.None);

        var after = await ChannelsAsync(id);
        after.Should().HaveCount(3);
        after[1].Id.Should().Be(before["{\"n\":1}"].Id);
        after[0].Id.Should().Be(before["{\"n\":2}"].Id);
        before.Values.Select(c => c.Id).Should().NotContain(after[2].Id);
    }

    [Fact]
    public async Task AKeptChannelIsNotWrittenOverByAChannelOfItsTypeAndDestinationNorLendsItItsStamps()
    {
        await using var db = Db();
        var repo = Repository(db);
        var (member, owner) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var stopsAt = Now.UtcDateTime.AddDays(1);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [Webhook("https://a.example", "{\"n\":1}") with { AddedBySubjectId = member, StopsAt = stopsAt }]),
            CancellationToken.None);
        var stored = (await ChannelsAsync(id)).Single();

        await repo.ReplaceChannelsAsync(
            id, [Webhook("https://a.example", "{\"n\":2}") with { AddedBySubjectId = owner }], kept: _ => true, CancellationToken.None);

        var after = await ChannelsAsync(id);
        after.Select(c => (c.Metadata, c.AddedBySubjectId, c.StopsAt)).Should().Equal(
            ("{\"n\":2}", owner, null), ("{\"n\":1}", member, stopsAt));
        after[1].Id.Should().Be(stored.Id);
    }

    [Theory]
    [InlineData("cipher-2", null)]
    [InlineData("cipher-1", "cipher-1")]
    public async Task ASecretOfTwoChannelsOfOnePairIsRetainedOnlyWhenTheyHoldTheSame(string second, string? retained)
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(),
            [
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, Secret: "cipher-1"),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, Secret: second),
            ]),
            CancellationToken.None);

        await repo.ReplaceChannelsAsync(
            id, [new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, KeepsStoredSecret: true)], null, CancellationToken.None);

        await using var check = Db();
        (await check.AlertRuleChannels.SingleAsync(c => c.AlertRuleId == id)).Secret.Should().Be(retained);
    }

    /// <summary>The save cannot name the member once their chat link is gone, so the stored one is what stops the channel.</summary>
    [Theory]
    [InlineData(ChannelType.WhatsAppDm, "+15550001111")]
    [InlineData(ChannelType.DiscordDm, "123456789012345678")]
    public async Task ARuleSavedAgainKeepsTheMemberADirectMessageGoesTo(ChannelType type, string account)
    {
        await using var db = Db();
        var repo = Repository(db);
        var member = Guid.CreateVersion7();
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(type, account, null, null, RecipientSubjectId: member)]),
            CancellationToken.None);

        await repo.ReplaceChannelsAsync(
            id, [new AlertRuleChannelWrite(type, account, null, null, RecipientSubjectId: null)], null, CancellationToken.None);

        await using var check = Db();
        (await check.AlertRuleChannels.SingleAsync()).RecipientSubjectId.Should().Be(member);
    }

    [Fact]
    public async Task ASecretIsRetainedThoughAnotherChannelOfItsPairHasNone()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(),
            [
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, Secret: "cipher-1"),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null),
            ]),
            CancellationToken.None);

        await repo.ReplaceChannelsAsync(
            id, [new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, KeepsStoredSecret: true)], null, CancellationToken.None);

        await using var check = Db();
        (await check.AlertRuleChannels.SingleAsync(c => c.AlertRuleId == id)).Secret.Should().Be("cipher-1");
    }

    [Fact]
    public async Task SettingEnablementReportsWhatItWas()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);

        (await repo.SetEnabledAsync(id, false, CancellationToken.None)).Should().BeTrue();
        (await repo.SetEnabledAsync(id, true, CancellationToken.None)).Should().BeFalse();

        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == id)).IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettingTheEnablementARuleHasStampsNothing(bool enabled)
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low() with { IsEnabled = enabled }, []), CancellationToken.None);

        _clock.Advance(TimeSpan.FromHours(1));
        (await repo.SetEnabledAsync(id, enabled, CancellationToken.None)).Should().Be(enabled);

        await using var check = Db();
        var stored = await check.AlertRules.SingleAsync(r => r.Id == id);
        stored.IsEnabled.Should().Be(enabled);
        stored.UpdatedAt.Should().Be(Now.UtcDateTime);
    }

    private async Task<DateTime?> EnabledAtAsync(Guid id)
    {
        await using var check = Db();
        return (await check.AlertRules.SingleAsync(r => r.Id == id)).EnabledAt;
    }

    [Fact]
    public async Task ARuleCreatedOnIsStampedEnabledAndOneCreatedOffIsNot()
    {
        await using var db = Db();
        var repo = Repository(db);

        var on = await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);
        var off = await repo.CreateAsync(new NewAlertRule(Low() with { IsEnabled = false }, []), CancellationToken.None);
        var seeded = await repo.SeedStarterRulesAsync(
            [new StarterRuleSeed(new NewAlertRule(Low() with { Name = "Seeded" }, [], StarterKind: StarterAlertKind.Low), [])],
            CancellationToken.None);

        (await EnabledAtAsync(on)).Should().Be(Now.UtcDateTime);
        (await EnabledAtAsync(off)).Should().BeNull();
        (await EnabledAtAsync(seeded.RuleIdsByKind[StarterAlertKind.Low])).Should().Be(Now.UtcDateTime);
    }

    [Fact]
    public async Task TurningOnStampsTheInstantAndTurningOffKeepsIt()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low() with { IsEnabled = false }, []), CancellationToken.None);

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.SetEnabledAsync(id, true, CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(1));

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.SetEnabledAsync(id, false, CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(1));

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.SetEnabledAsync(id, true, CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(3));
    }

    [Fact]
    public async Task AnUpdateThatTurnsTheRuleOnStampsItAndOneThatLeavesItOnDoesNot()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low() with { IsEnabled = false }, []), CancellationToken.None);

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.UpdateAsync(id, Low(), CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(1));

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.UpdateAsync(id, Low() with { Name = "Lower" }, CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(1));

        _clock.Advance(TimeSpan.FromHours(1));
        await repo.UpdateAsync(id, Low() with { IsEnabled = false }, CancellationToken.None);
        (await EnabledAtAsync(id)).Should().Be(Now.UtcDateTime.AddHours(1));
    }

    [Fact]
    public async Task ChannelsAreAddedAfterTheStoredOnesAndRemovedByIdWithinTheRule()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "first", null, null, null)]), CancellationToken.None);
        var other = await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);

        await repo.AddChannelAsync(id, new AlertRuleChannelWrite(ChannelType.InApp, "second", null, null, null), CancellationToken.None);

        await using (var check = Db())
        {
            var channels = await check.AlertRuleChannels.Where(c => c.AlertRuleId == id).OrderBy(c => c.SortOrder).ToListAsync();
            channels.Select(c => (c.Destination, c.SortOrder)).Should().Equal(("first", 0), ("second", 1));

            (await repo.RemoveChannelAsync(other, channels[0].Id, CancellationToken.None)).Should().BeFalse();
            (await repo.RemoveChannelAsync(id, channels[1].Id, CancellationToken.None)).Should().BeTrue();
        }

        await using var after = Db();
        (await after.AlertRuleChannels.Where(c => c.AlertRuleId == id).Select(c => c.Destination).ToListAsync())
            .Should().Equal("first");
    }

    [Fact]
    public async Task ManagedAndStarterReadsFindRulesByTheirTagsWithChannels()
    {
        await using var db = Db();
        var repo = Repository(db);
        var managed = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "m", null, null, null)], ManagedBy: "tracker:1"), CancellationToken.None);
        await repo.CreateAsync(new NewAlertRule(Low(), [], ManagedBy: "tracker:2"), CancellationToken.None);
        var starter = await repo.CreateAsync(new NewAlertRule(Low(), [], StarterKind: StarterAlertKind.High), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await repo.CreateAsync(new NewAlertRule(Low(), [], StarterKind: StarterAlertKind.High), CancellationToken.None);

        var managedRules = await repo.GetManagedRulesAsync("tracker:1", CancellationToken.None);
        var starters = await repo.GetStarterRulesAsync(CancellationToken.None);

        managedRules.Keys.Should().Equal(managed);
        managedRules[managed].ManagedBy.Should().Be("tracker:1");
        managedRules[managed].Channels.Should().ContainSingle().Which.Destination.Should().Be("m");
        starters.Keys.Should().Equal(StarterAlertKind.High);
        starters[StarterAlertKind.High].Rule.Id.Should().Be(starter, "the earliest-created rule of a kind is the kind's");
    }

    [Fact]
    public async Task ChannelAndDestinationReadsCoverTheRulesAsked()
    {
        await using var db = Db();
        var repo = Repository(db);
        var a = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "x", null, null, null), new AlertRuleChannelWrite(ChannelType.Webhook, "https://w", null, null, null)]),
            CancellationToken.None);
        var b = await repo.CreateAsync(new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "x", null, null, null)]), CancellationToken.None);
        var none = await repo.CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);

        var channels = await repo.GetChannelsAsync([a, none], CancellationToken.None);
        var destinations = await repo.GetInAppDestinationsAsync(CancellationToken.None);

        channels.Keys.Should().Equal(a);
        channels[a].Select(c => c.Destination).Should().Equal("x", "https://w");
        destinations.Should().BeEquivalentTo(["x"]);
        _ = b;
    }

    [Fact]
    public async Task AChannelExistsOnlyForTheTenantThatOwnsIt()
    {
        await using var db = Db();
        var repo = Repository(db);
        var ruleId = await repo.CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "member", null, null, null)]), CancellationToken.None);
        await using var seed = Db();
        var channelId = (await seed.AlertRuleChannels.SingleAsync(c => c.AlertRuleId == ruleId)).Id;

        await using var other = new NocturneDbContext(_options) { TenantId = OtherTenant };
        var otherRepo = Repository(other);

        (await repo.ChannelExistsAsync(channelId, CancellationToken.None)).Should().BeTrue();
        (await otherRepo.ChannelExistsAsync(channelId, CancellationToken.None)).Should().BeFalse();
        (await repo.ChannelExistsAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ChannelSecretsListsOnlyChannelsWithASecretUnderTheirRuleNameInChannelOrder()
    {
        await using var db = Db();
        var repo = Repository(db);
        var zed = await repo.CreateAsync(
            new NewAlertRule(Low() with { Name = "Zed" },
            [
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://z2.example", null, null, null, Secret: "cipher-z2"),
                new AlertRuleChannelWrite(ChannelType.InApp, "member", null, null, null),
                new AlertRuleChannelWrite(ChannelType.Webhook, "https://z1.example", null, null, null, "Zed hook", Secret: "cipher-z1"),
            ]),
            CancellationToken.None);
        var alpha = await repo.CreateAsync(
            new NewAlertRule(Low() with { Name = "Alpha" },
                [new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, Secret: "cipher-a")]),
            CancellationToken.None);
        await repo.CreateAsync(
            new NewAlertRule(Low() with { Name = "Plain" }, [new AlertRuleChannelWrite(ChannelType.Webhook, "https://p.example", null, null, null)]),
            CancellationToken.None);
        await using var other = new NocturneDbContext(_options) { TenantId = OtherTenant };
        await Repository(other).CreateAsync(
            new NewAlertRule(Low() with { Name = "Elsewhere" },
                [new AlertRuleChannelWrite(ChannelType.Webhook, "https://e.example", null, null, null, Secret: "cipher-e")]),
            CancellationToken.None);

        var secrets = await repo.GetChannelSecretsAsync(CancellationToken.None);

        secrets.Should().Equal(
            new AlertChannelSecret(alpha, "Alpha", "https://a.example", null, "cipher-a"),
            new AlertChannelSecret(zed, "Zed", "https://z2.example", null, "cipher-z2"),
            new AlertChannelSecret(zed, "Zed", "https://z1.example", "Zed hook", "cipher-z1"));
    }

    private static StarterRuleSeed Seed(
        StarterAlertKind kind, string name, string preset, string[] legacyNames, params AlertRuleChannelWrite[] channels) =>
        new(new NewAlertRule(
            Low() with { Name = name, ScopeClass = RuleScopeClass.Low, Severity = AlertRuleSeverity.Critical, AllowThroughDnd = true, AutoResolveEnabled = true, AutoResolveParams = "{}" },
            channels, StarterKind: kind, Preset: preset), legacyNames);

    [Fact]
    public async Task SeedingStarterRulesMakesOnlyTheRulesTheTenantLacksAndLeavesOneCarryingItsKindAlone()
    {
        await using var db = Db();
        var repo = Repository(db);
        var existing = await repo.CreateAsync(
            new NewAlertRule(Low() with { Name = "Edited by the owner" }, [], StarterKind: StarterAlertKind.UrgentLow), CancellationToken.None);

        var seeded = await repo.SeedStarterRulesAsync(
            [
                Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", ["Urgent Low"]),
                Seed(StarterAlertKind.High, "High", "high", [], new AlertRuleChannelWrite(ChannelType.InApp, "owner", null, null, null)),
            ],
            CancellationToken.None);

        seeded.Created.Should().Be(1);
        seeded.RuleIdsByKind[StarterAlertKind.UrgentLow].Should().Be(existing);
        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == existing)).Name.Should().Be("Edited by the owner");
        (await check.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == seeded.RuleIdsByKind[StarterAlertKind.High]))
            .Channels.Should().ContainSingle().Which.Destination.Should().Be("owner");
    }

    [Fact]
    public async Task SeedingStarterRulesAdoptsTheRulesOlderSeedsMadeByNameAndRewritesThem()
    {
        await using var db = Db();
        var repo = Repository(db);
        var channel = new AlertRuleChannelWrite(ChannelType.InApp, "owner", null, null, null);
        var oldRules = new Dictionary<string, Guid>();
        foreach (var name in new[] { "Urgent Low", "Low", "High", "Signal Loss" })
            oldRules[name] = await repo.CreateAsync(
                new NewAlertRule(Low() with { Name = name, Severity = AlertRuleSeverity.Info }, [channel]), CancellationToken.None);
        var unrelated = await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Mine" }, []), CancellationToken.None);

        var seeded = await repo.SeedStarterRulesAsync(
            [
                Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", ["Urgent Low"]),
                Seed(StarterAlertKind.Low, "Low", "low", ["Low"]),
                Seed(StarterAlertKind.High, "High", "high", ["High"]),
                Seed(StarterAlertKind.NoReadings, "No readings for 20 minutes", "no_readings", ["Signal Loss"]),
            ],
            CancellationToken.None);

        seeded.Created.Should().Be(0);
        seeded.RuleIdsByKind.Should().Equal(new Dictionary<StarterAlertKind, Guid>
        {
            [StarterAlertKind.UrgentLow] = oldRules["Urgent Low"],
            [StarterAlertKind.Low] = oldRules["Low"],
            [StarterAlertKind.High] = oldRules["High"],
            [StarterAlertKind.NoReadings] = oldRules["Signal Loss"],
        });
        await using var check = Db();
        var rules = await check.AlertRules.Include(r => r.Channels).ToListAsync();
        rules.Should().HaveCount(5);
        var urgent = rules.Single(r => r.Id == oldRules["Urgent Low"]);
        urgent.Name.Should().Be("Urgent low");
        urgent.StarterKind.Should().Be(StarterAlertKind.UrgentLow);
        urgent.Preset.Should().Be("urgent_low");
        urgent.Severity.Should().Be(AlertRuleSeverity.Critical);
        urgent.AllowThroughDnd.Should().BeTrue();
        urgent.AutoResolveEnabled.Should().BeTrue();
        urgent.Channels.Should().ContainSingle().Which.Destination.Should().Be("owner");
        rules.Single(r => r.Id == oldRules["Signal Loss"]).Name.Should().Be("No readings for 20 minutes");
        rules.Single(r => r.Id == unrelated).StarterKind.Should().BeNull();

        var again = await repo.SeedStarterRulesAsync(
            [Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", ["Urgent Low"])], CancellationToken.None);

        again.Created.Should().Be(0);
        again.RuleIdsByKind[StarterAlertKind.UrgentLow].Should().Be(oldRules["Urgent Low"]);
        await using var last = Db();
        (await last.AlertRules.CountAsync()).Should().Be(5);
    }

    [Fact]
    public async Task SeedingStarterRulesLinksUrgentLowToSupersedeLowWhetherMadeOrAdopted()
    {
        await using var db = Db();
        var repo = Repository(db);
        var oldLow = await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Low" }, []), CancellationToken.None);

        var seeded = await repo.SeedStarterRulesAsync(
            [
                Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", ["Urgent Low"]),
                Seed(StarterAlertKind.Low, "Low", "low", ["Low"]),
            ],
            CancellationToken.None);

        seeded.RuleIdsByKind[StarterAlertKind.Low].Should().Be(oldLow);
        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == seeded.RuleIdsByKind[StarterAlertKind.UrgentLow]))
            .Supersedes.Should().Equal(oldLow);
    }

    [Fact]
    public async Task SeedingStarterRulesAdoptsTheOldestOfSeveralStampsItWhenTurnedOnAndNamesTheRestAsLeftOver()
    {
        await using var db = Db();
        var repo = Repository(db);
        await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Urgent Low" }, [], ManagedBy: "tracker:1"), CancellationToken.None);
        await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Night low" }, []), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        var oldest = await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Urgent Low", IsEnabled = false }, []), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        var leftOver = await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Urgent Low" }, []), CancellationToken.None);
        var keyedOldest = await repo.CreateAsync(
            new NewAlertRule(Low() with { Name = "Mine" }, [], StarterKind: StarterAlertKind.High), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Newer" }, [], StarterKind: StarterAlertKind.High), CancellationToken.None);

        var seeded = await repo.SeedStarterRulesAsync(
            [
                Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", ["Urgent Low"]),
                Seed(StarterAlertKind.High, "High", "high", []),
            ],
            CancellationToken.None);

        seeded.RuleIdsByKind[StarterAlertKind.UrgentLow].Should().Be(oldest);
        seeded.RuleIdsByKind[StarterAlertKind.High].Should().Be(keyedOldest);
        seeded.StrandedRuleIds.Should().Equal(leftOver);
        await using var check = Db();
        var adopted = await check.AlertRules.SingleAsync(r => r.Id == oldest);
        adopted.EnabledAt.Should().Be(Now.UtcDateTime.AddHours(3));
        adopted.UpdatedAt.Should().Be(Now.UtcDateTime.AddHours(3));
    }

    [Fact]
    public async Task SeedingStarterRulesLinksTheRulesItCreatesToTheOnesTheySupersede()
    {
        await using var db = Db();
        var repo = Repository(db);

        var seeded = await repo.SeedStarterRulesAsync(
            [
                Seed(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", []),
                Seed(StarterAlertKind.Low, "Low", "low", []),
            ],
            CancellationToken.None);

        seeded.Created.Should().Be(2);
        await using var check = Db();
        (await check.AlertRules.SingleAsync(r => r.Id == seeded.RuleIdsByKind[StarterAlertKind.UrgentLow]))
            .Supersedes.Should().Equal(seeded.RuleIdsByKind[StarterAlertKind.Low]);
    }

    [Fact]
    public async Task ASeedWithNoStarterKindIsRefused()
    {
        await using var db = Db();
        var repo = Repository(db);

        var act = () => repo.SeedStarterRulesAsync(
            [new StarterRuleSeed(new NewAlertRule(Low(), []), [])], CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("A starter rule seed names its starter kind.*");
    }

    [Fact]
    public async Task OverAUnitAWriteIsStagedUntilTheOwnerSaves()
    {
        await using var seed = Db();
        var id = await Repository(seed).CreateAsync(new NewAlertRule(Low(), []), CancellationToken.None);

        await using var unit = await DbUnitOfWork.OpenAsync(new TestNocturneDbContextFactory(seed));
        var repo = new AlertRuleRepository(unit, _clock);
        var created = await repo.CreateAsync(new NewAlertRule(Low() with { Name = "Staged" }, []), CancellationToken.None);
        (await repo.UpdateAsync(id, Low() with { Name = "Renamed" }, CancellationToken.None)).Should().BeTrue();
        await repo.ReplaceChannelsAsync(created, [new AlertRuleChannelWrite(ChannelType.InApp, "on-staged", null, null, null)], null, CancellationToken.None);

        await using (var before = Db())
        {
            (await before.AlertRules.AnyAsync(r => r.Id == created)).Should().BeFalse();
            (await before.AlertRules.SingleAsync(r => r.Id == id)).Name.Should().Be("Low");
        }

        await unit.Context.SaveChangesAsync();

        await using var after = Db();
        (await after.AlertRules.SingleAsync(r => r.Id == id)).Name.Should().Be("Renamed");
        (await after.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == created))
            .Channels.Should().ContainSingle().Which.Destination.Should().Be("on-staged");
    }

    [Fact]
    public async Task OverAUnitAReadTracksItsRowsSoAWriteEditsThemInPlace()
    {
        await using var seed = Db();
        var id = await Repository(seed).CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "m", null, null, null)], ManagedBy: "tracker:1"), CancellationToken.None);

        await using var unit = await DbUnitOfWork.OpenAsync(new TestNocturneDbContextFactory(seed));
        var repo = new AlertRuleRepository(unit, _clock);
        var managed = await repo.GetManagedRulesAsync("tracker:1", CancellationToken.None);
        await repo.UpdateAsync(id, AlertRuleWrite.Of(managed[id]) with { Name = "Renamed" }, CancellationToken.None);

        var entry = unit.Context.ChangeTracker.Entries<AlertRuleEntity>().Should().ContainSingle().Subject;
        entry.State.Should().Be(EntityState.Modified);
        entry.Property(r => r.Name).IsModified.Should().BeTrue();
        entry.Property(r => r.Description).IsModified.Should().BeFalse("a value the write did not change is not written over a concurrent edit");
        entry.Property(r => r.ConditionParams).IsModified.Should().BeFalse();
    }

    [Fact]
    public async Task SetScopeClassNeedsAFactoryToPinTheTenant()
    {
        await using var seed = Db();
        await using var unit = await DbUnitOfWork.OpenAsync(new TestNocturneDbContextFactory(seed));

        var act = () => new AlertRuleRepository(unit, _clock).SetScopeClassAsync(
            Tenant, RuleScopeClass.Low, [new ClassifiedRule(Guid.NewGuid(), AlertConditionType.Threshold, "{}")], CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task OverAUnitAWriteToARuleDeletedSinceTheReadFindsNothingAndTheUnitForgetsOnlyThatRule()
    {
        await using var seed = Db();
        var gone = await Repository(seed).CreateAsync(
            new NewAlertRule(Low(), [new AlertRuleChannelWrite(ChannelType.InApp, "g", null, null, null)], ManagedBy: "tracker:1"), CancellationToken.None);
        var kept = await Repository(seed).CreateAsync(
            new NewAlertRule(Low() with { Name = "Kept" }, [new AlertRuleChannelWrite(ChannelType.InApp, "k", null, null, null)], ManagedBy: "tracker:1"), CancellationToken.None);
        await using var unit = await DbUnitOfWork.OpenAsync(new TestNocturneDbContextFactory(seed));
        var repo = new AlertRuleRepository(unit, _clock);
        await repo.GetManagedRulesAsync("tracker:1", CancellationToken.None);
        await using (var other = Db())
        {
            other.AlertRules.Remove(await other.AlertRules.SingleAsync(r => r.Id == gone));
            await other.SaveChangesAsync();
        }

        (await repo.SetManagedFieldsAsync(gone, new AlertRuleManagedFields(IsEnabled: false), CancellationToken.None)).Should().BeFalse();
        (await repo.ReplaceChannelsAsync(gone, [], null, CancellationToken.None)).Should().BeFalse();

        unit.Context.ChangeTracker.Entries<AlertRuleEntity>().Should().ContainSingle().Which.Entity.Id.Should().Be(kept);
        unit.Context.ChangeTracker.Entries<AlertRuleChannelEntity>().Should().ContainSingle().Which.Entity.AlertRuleId.Should().Be(kept);
        (await repo.SetManagedFieldsAsync(kept, new AlertRuleManagedFields(Name: "Renamed"), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task SetManagedFieldsStampsTheEnabledTimeWhenItTurnsTheRuleOnAndNotWhenItLeavesItOn()
    {
        await using var db = Db();
        var repo = Repository(db);
        var id = await repo.CreateAsync(new NewAlertRule(Low() with { IsEnabled = false }, []), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));

        await repo.SetManagedFieldsAsync(id, new AlertRuleManagedFields(IsEnabled: true), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));
        await repo.SetManagedFieldsAsync(id, new AlertRuleManagedFields(IsEnabled: true), CancellationToken.None);

        await using var check = Db();
        var stored = await check.AlertRules.SingleAsync(r => r.Id == id);
        (stored.IsEnabled, stored.EnabledAt).Should().Be((true, Now.UtcDateTime.AddHours(1)));
    }
}
