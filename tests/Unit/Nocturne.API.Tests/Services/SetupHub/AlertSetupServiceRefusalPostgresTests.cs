using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

/// <summary>
/// Every refusal the alert setup throws on purpose, with the text a person reads, on PostgreSQL under
/// the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class AlertSetupServiceRefusalPostgresTests(AlertSetupServiceRefusalPostgresTests.Database database)
    : IClassFixture<AlertSetupServiceRefusalPostgresTests.Database>
{
    private const string TelegramUserId = "864203571";
    private static readonly Guid Caller = Guid.NewGuid();

    public sealed class Database() : MigratedDatabase("alert_setup_refusals");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private static SaveAlertSetupRequest Request(
        List<CreateAlertRuleChannelRequest>? channels, params StarterAlertRuleRequest[] rules)
    {
        return new SaveAlertSetupRequest
        {
            Rules = rules.Length > 0 ? [.. rules] : AllKinds(),
            Channels = channels,
        };
    }

    private static List<StarterAlertRuleRequest> AllKinds() =>
    [
        new() { Kind = StarterAlertKind.UrgentLow, IsEnabled = true, Threshold = 54 },
        new() { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = 70 },
        new() { Kind = StarterAlertKind.High, IsEnabled = true, Threshold = 250 },
        new() { Kind = StarterAlertKind.NoReadings, IsEnabled = true },
    ];

    private static readonly List<CreateAlertRuleChannelRequest> Telegram =
        [new() { ChannelType = ChannelType.TelegramDm, Destination = TelegramUserId }];

    private async Task<(AlertSetupService Service, Guid Tenant)> CreateAsync(
        Mock<IAlertDeliveryService>? delivery = null, TestRelayGate? relay = null, RuleScopeClass scope = RuleScopeClass.Undirected,
        IExcursionTracker? excursions = null, RuleAlertsOn on = RuleAlertsOn.None)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"refusal-{tenant:N}", "alert-setup-refusals");
        }

        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Returns(scope);
        classifier
            .Setup(c => c.AlertsOn(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Returns(on);
        var service = new AlertSetupService(
            contexts,
            new TenantRepository(contexts),
            Mock.Of<ITenantGlucoseUnits>(u => u.ResolveAsync(It.IsAny<CancellationToken>()) == Task.FromResult("mg/dl")),
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRuleRepository(contexts, TimeProvider.System),
            classifier.Object,
            Mock.Of<ISecretEncryptionService>(),
            (delivery ?? new Mock<IAlertDeliveryService>()).Object,
            Rearms.Unannounced(),
            new AlertRuleRetirement(excursions ?? Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System,
            relay ?? TestRelayGate.Off,
            AlertDeliveryChecks.Over(contexts, relay));
        return (service, tenant);
    }

    private async Task RelationshipAsync(Guid tenant, string relationship)
    {
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync("UPDATE tenants SET patient_relationship = {0} WHERE id = {1}", relationship, tenant);
    }

    private static async Task Refused<T>(Func<Task> action, string text) where T : Exception =>
        (await action.Should().ThrowAsync<T>()).WithMessage(text);

    [Fact]
    public async Task ASaveGivingARuleTwice_IsRefused()
    {
        var (service, _) = await CreateAsync();
        var twice = Request(null, new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = 70 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = 80 });

        await Refused<InputRefusedException>(() => service.SaveAsync(new(Caller, null, ReadAsMember: false), twice, CancellationToken.None), "Each starter rule may be given once.");
    }

    [Theory]
    [InlineData(RuleScopeClass.Low, RuleAlertsOn.None)]
    [InlineData(RuleScopeClass.Undirected, RuleAlertsOn.Low)]
    public async Task ASaveThatLeavesUrgentLowsOnlyOnTheRelay_IsRefused(RuleScopeClass scope, RuleAlertsOn on)
    {
        var (service, _) = await CreateAsync(
            relay: TestRelayGate.Carrying(ChannelType.TelegramDm), scope: scope, on: on);

        await Refused<InputRefusedException>(
            () => service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(Telegram), CancellationToken.None),
            RelayChannelRequirements.NonRelayFirstDetail);
    }

    [Fact]
    public async Task ASaveWithAChannelOffTheRelayBesideOneOnIt_IsSaved()
    {
        var (service, tenant) = await CreateAsync(relay: TestRelayGate.Carrying(ChannelType.TelegramDm), scope: RuleScopeClass.Low);
        Guid patient;
        await using (var db = Context(tenant))
            patient = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Patient");
        var request = Request([.. Telegram, new() { ChannelType = ChannelType.InApp }]);

        var saved = await service.SaveAsync(new(patient, null, ReadAsMember: false), request, CancellationToken.None);

        saved.Saved.Should().BeTrue();
        saved.RelayRequirement.Should().Be(RelayChannelRequirement.NonRelayFirst);
    }

    /// <summary>The alert closes only while the rule is still off, so an owner's "on" that lands first keeps it.</summary>
    [Fact]
    public async Task ASaveThatTurnsAStarterOff_ClosesItsAlertAsThatOfARuleThatIsOff()
    {
        var excursions = new Mock<IExcursionTracker>();
        var (service, tenant) = await CreateAsync(excursions: excursions.Object);
        Guid patient;
        await using (var db = Context(tenant))
            patient = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Patient");
        List<CreateAlertRuleChannelRequest> inApp = [new() { ChannelType = ChannelType.InApp }];
        await service.SaveAsync(new(patient, null, ReadAsMember: false), Request(inApp), CancellationToken.None);
        excursions.VerifyNoOtherCalls();
        await using var read = Context(tenant);
        var enabled = await read.AlertRules.Where(r => r.IsEnabled).Select(r => r.Id).ToListAsync();

        StarterAlertRuleRequest[] highOff =
            [.. AllKinds().Where(r => r.Kind != StarterAlertKind.High), new() { Kind = StarterAlertKind.High, IsEnabled = false, Threshold = 250 }];
        await service.SaveAsync(new(patient, null, ReadAsMember: false), Request(inApp, highOff), CancellationToken.None);

        var turnedOff = (await read.AlertRules.Where(r => !r.IsEnabled).Select(r => r.Id).ToListAsync()).Intersect(enabled)
            .Should().ContainSingle().Subject;
        excursions.Verify(e => e.CloseDisabledAsync(turnedOff, It.IsAny<CancellationToken>()), Times.Once);
        excursions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ASaveWithNoChannels_IsRefused()
    {
        var (service, _) = await CreateAsync();

        await Refused<InputRefusedException>(
            () => service.SaveAsync(new(Caller, null, ReadAsMember: false), Request([]), CancellationToken.None), "Choose where alerts go.");
    }

    [Theory]
    [InlineData(ChannelType.WebPush, "Browser push reaches no browser yet. Choose another destination.")]
    [InlineData(ChannelType.DeviceAction, "A device alert is set up in the rule builder. Choose another destination.")]
    public async Task ASaveToAChannelThatCannotBeSetUpHere_IsRefused(ChannelType type, string text)
    {
        var (service, _) = await CreateAsync();
        var request = Request([new() { ChannelType = type, Destination = "x" }]);

        await Refused<InputRefusedException>(() => service.SaveAsync(new(Caller, null, ReadAsMember: false), request, CancellationToken.None), text);
    }

    [Fact]
    public async Task AnInAppChannelForSomeoneElse_IsRefused()
    {
        var (service, _) = await CreateAsync();
        var request = Request([new() { ChannelType = ChannelType.InApp, Destination = Guid.NewGuid().ToString() }]);

        await Refused<InputRefusedException>(
            () => service.SaveAsync(new(Caller, null, ReadAsMember: false), request, CancellationToken.None), "An in-app alert set up here goes to you.");
    }

    [Fact]
    public async Task AnEnabledThresholdRuleWithNoThreshold_IsRefusedByName()
    {
        var (service, _) = await CreateAsync();
        var request = Request(Telegram, new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true });

        await Refused<InputRefusedException>(
            () => service.SaveAsync(new(Caller, null, ReadAsMember: false), request, CancellationToken.None), "The * alert needs a threshold.");
    }

    [Fact]
    public async Task AThresholdOutOfRange_IsRefusedWithTheRange()
    {
        var (service, _) = await CreateAsync();
        var request = Request(Telegram, new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = 5 });

        await Refused<InputRefusedException>(
            () => service.SaveAsync(new(Caller, null, ReadAsMember: false), request, CancellationToken.None), "The * alert's threshold must be between * and *.");
    }

    [Fact]
    public async Task AHelpersSaveSendAndConfirm_AreLeftToTheRecipient()
    {
        var (service, tenant) = await CreateAsync();
        await RelationshipAsync(tenant, "Helper");
        const string text = "The person this is handed over to chooses where alerts go.";

        await Refused<ConflictRefusedException>(() => service.SaveAsync(new(Caller, null, ReadAsMember: false), Request(Telegram), CancellationToken.None), text);
        await Refused<ConflictRefusedException>(() => service.SendTestAsync(Caller, CancellationToken.None), text);
        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(Caller, Guid.NewGuid(), null, false, CancellationToken.None), text);
    }

    [Fact]
    public async Task ATestWithNoStarterAlertOn_IsRefused()
    {
        var (service, _) = await CreateAsync();

        await Refused<ConflictRefusedException>(
            () => service.SendTestAsync(Caller, CancellationToken.None), "No starter alert is switched on.");
    }

    [Fact]
    public async Task OnlyAPatientAddsSomeoneToUrgentLows()
    {
        var (service, tenant) = await CreateAsync();
        await RelationshipAsync(tenant, "Caregiver");

        await Refused<ConflictRefusedException>(
            () => service.SetUrgentLowRecipientAsync(Caller, Guid.NewGuid(), true, CancellationToken.None),
            "Only a patient setting up their own alerts adds someone to urgent lows.");
    }

    [Fact]
    public async Task AddingSomeoneToUrgentLowsBeforeTheRulesAreSaved_IsRefused()
    {
        var (service, tenant) = await CreateAsync();
        await using var db = Context(tenant);
        var member = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Partner");

        await Refused<ConflictRefusedException>(
            () => service.SetUrgentLowRecipientAsync(Caller, member, true, CancellationToken.None), "The starter rules are not saved yet.");
    }

    /// <summary>The rule editor replaces the channels it checked under this lock, and would remove one added in between.</summary>
    [Fact]
    public async Task AddingSomeoneToUrgentLows_WaitsForASaveOfTheRuleEditor()
    {
        var (service, tenant) = await CreateAsync();
        await using var db = Context(tenant);
        var caller = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Owner");
        var partner = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Partner");
        await service.SaveAsync(new(caller, null, ReadAsMember: false), Request(null), CancellationToken.None);

        Task adding;
        await using (var unit = await DbUnitOfWork.OpenAsync(new SuppliedContextFactory(() => Context(tenant)), CancellationToken.None))
        {
            adding = (await unit.CommitAsync(async token =>
            {
                await new AlertRuleRepository(unit, TimeProvider.System).LockRelationsAsync(token);
                var waiting = service.SetUrgentLowRecipientAsync(caller, partner, true, CancellationToken.None);
                await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(500), token));
                waiting.IsCompleted.Should().BeFalse();
                return new { waiting };
            })).waiting;
        }

        await adding;
        (await db.AlertRuleChannels.CountAsync(c => c.Destination == partner.ToString())).Should().Be(1);
    }

    [Fact]
    public async Task ATestThatReachedNothing_CannotBeConfirmed()
    {
        var (service, tenant) = await CreateAsync();
        await using var members = Context(tenant);
        var caller = await TestDatabaseSeeder.SeedMemberAsync(members, tenant, name: "Owner");
        await service.SaveAsync(new(caller, null, ReadAsMember: false), Request(null), CancellationToken.None);
        var test = await SeedTestAsync(tenant, deliveredTo: null);

        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(caller, test, null, true, CancellationToken.None),
            "This test did not reach a place where alerts now go. Send another.");
    }

    /// <summary>Each starter rule holds its own copy of a channel, and the refusal names it once.</summary>
    [Fact]
    public async Task ATestThatReachedNothing_NamesEachChannelThatDoesNotSend()
    {
        var gate = TestRelayGate.Carrying(ChannelType.SlackChannel);
        gate.Health = TestRelayGate.PlanEnded;
        var (service, tenant) = await CreateAsync(relay: gate);
        const string address = "https://receiver.example.invalid/hook";
        List<CreateAlertRuleChannelRequest> channels =
        [
            .. Telegram,
            new() { ChannelType = ChannelType.Webhook, Destination = address, DestinationLabel = "Family" },
            new() { ChannelType = ChannelType.SlackChannel, Destination = "C0123456789" },
        ];
        await service.SaveAsync(new(Caller, DateTime.UtcNow.AddDays(1), ReadAsMember: false), Request(channels), CancellationToken.None);
        await using (var db = Context(tenant))
            await db.AlertRuleChannels.Where(c => c.ChannelType == ChannelType.Webhook)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.StopsAt, DateTime.UtcNow.AddDays(-1)));
        var test = await SeedTestAsync(tenant, deliveredTo: null);

        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(Caller, test, null, true, CancellationToken.None),
            "This test did not reach a place where alerts now go. Telegram has no recipient: replace it or remove it. "
            + "Webhook (Family) has stopped: keep it or remove it. "
            + "Nocturne Relay does not send to Slack now: wait until it does, or remove the channel. Then send another.");
    }

    [Fact]
    public async Task ATestThatReachedNothing_DoesNotNameAMemberChannelThatNoTestGoesTo()
    {
        var (service, tenant) = await CreateAsync();
        await using var db = Context(tenant);
        var caller = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Owner");
        var partner = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Partner");
        await service.SaveAsync(new(caller, null, ReadAsMember: false), Request(null), CancellationToken.None);
        await service.SetUrgentLowRecipientAsync(caller, partner, true, CancellationToken.None);
        await db.TenantMembers.Where(m => m.SubjectId == partner).ExecuteDeleteAsync();
        var test = await SeedTestAsync(tenant, deliveredTo: null);

        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(caller, test, null, true, CancellationToken.None),
            "This test did not reach a place where alerts now go. Send another.");
    }

    [Fact]
    public async Task ATestToThisDeviceOnly_NeedsAcknowledging_AndNeverDoesForACaregiver()
    {
        var (service, tenant) = await CreateAsync();
        await using var members = Context(tenant);
        var caller = await TestDatabaseSeeder.SeedMemberAsync(members, tenant, name: "Owner");
        await service.SaveAsync(new(caller, null, ReadAsMember: false), Request(null), CancellationToken.None);
        var test = await SeedTestAsync(tenant, deliveredTo: (ChannelType.InApp, caller.ToString()));

        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(caller, test, null, false, CancellationToken.None),
            "Alerts on this device show only while Nocturne is open, which needs acknowledging.");

        await RelationshipAsync(tenant, "Caregiver");
        await Refused<ConflictRefusedException>(
            () => service.ConfirmReceivedAsync(caller, test, null, true, CancellationToken.None),
            "A caregiver's alerts need a destination that works while Nocturne is closed.");
    }

    /// <summary>A test alert of the Low starter rule, sent to <paramref name="deliveredTo"/> when given.</summary>
    private async Task<Guid> SeedTestAsync(Guid tenant, (ChannelType Type, string Destination)? deliveredTo)
    {
        var low = (await new AlertRuleRepository(new SuppliedContextFactory(() => Context(tenant)), TimeProvider.System)
            .GetStarterRulesAsync(CancellationToken.None))[StarterAlertKind.Low];
        var excursion = new AlertExcursionEntity { Id = Guid.CreateVersion7(), TenantId = tenant, AlertRuleId = low.Rule.Id, StartedAt = DateTime.UtcNow };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = DateTime.UtcNow,
            IsTest = true,
        };
        await using var db = Context(tenant);
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        if (deliveredTo is { } sent)
            db.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                AlertInstanceId = instance.Id,
                AlertRuleChannelId = low.Channels.First().Id,
                ChannelType = sent.Type,
                Destination = sent.Destination,
                Status = "delivered",
                IsTest = true,
            });
        await db.SaveChangesAsync();
        return instance.Id;
    }
}
