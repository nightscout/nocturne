using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>What the owners of a tenant have in their bell over many runs of a connector.</summary>
public sealed class ConnectorSignInNoticesTests : IDisposable
{
    private static readonly ConnectorNoticeName CareLink = new("CareLink", "MiniMed CareLink");
    private static readonly ConnectorNoticeName Glooko = new("Glooko", "Glooko");

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly string _owner = Guid.CreateVersion7().ToString();
    private readonly List<string> _owners = [];

    /// <summary>Ahead of the wall clock, which stamps a configuration row when it is created.</summary>
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow.AddDays(1));
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly ConnectorConfigurationRepository _configurations;
    private readonly HashSet<(string, string, Guid, Guid)> _claims = [];
    private readonly List<InAppNotification> _bell = [];
    private readonly List<(Guid Id, NotificationArchiveReason Reason)> _archived = [];
    private readonly ListLogger<ConnectorSignInNotices> _log = new();
    private readonly ServiceProvider _services;
    private readonly ConnectorSignInNotices _sut;
    private bool _bellFails;

    public ConnectorSignInNoticesTests()
    {
        _owners.Add(_owner);
        var context = _db.CreateContext(_tenant);
        context.Tenants.Add(new TenantEntity { Id = _tenant, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        context.SaveChanges();
        _configurations = new ConnectorConfigurationRepository(context.AsFactory(), _clock);

        var ledger = new Mock<IOwnerNoticeLedger>();
        ledger.Setup(l => l.TryClaimAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string kind, string version, Guid tenant, Guid subject, CancellationToken _) =>
                _claims.Add((kind, version, tenant, subject)));
        ledger.Setup(l => l.ReleaseAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string kind, string version, Guid tenant, Guid subject, CancellationToken _) =>
            {
                _claims.Remove((kind, version, tenant, subject));
                return Task.CompletedTask;
            });

        var stored = new Mock<IInAppNotificationRepository>();
        stored.Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), ConnectorSignInNotices.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string user, string _, CancellationToken _) => _bell.Where(n => n.UserId == user).ToList());

        stored.Setup(r => r.GetEveryonesActiveBySourceAsync(ConnectorSignInNotices.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _bell.ToList());

        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(_tenant, It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. _owners]);

        var services = new ServiceCollection();
        services.AddSingleton<ITenantAccessor>(new SettableTenantAccessor(new TenantContext(_tenant, "tenant", "Tenant", true, false)));
        services.AddSingleton<IConnectorConfigurationRepository>(_configurations);
        services.AddSingleton(owners.Object);
        services.AddSingleton(stored.Object);
        services.AddSingleton(Bell());
        _services = services.BuildServiceProvider();

        _sut = new ConnectorSignInNotices(
            new OwnerNotices(_services, ledger.Object, Mock.Of<ITenantMembershipRepository>(), NullLogger<OwnerNotices>.Instance),
            _clock, _log);
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private IInAppNotificationService Bell()
    {
        var bell = new Mock<IInAppNotificationService>();
        bell.Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string user, InAppNotificationType type, string title, NotificationCategory? _, NotificationUrgency? _,
                string? _, string? _, string? subtitle, string? sourceId, List<NotificationActionDto>? _,
                ResolutionConditions? _, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                if (_bellFails)
                    throw new InvalidOperationException("the bell is down");
                _bell.Add(new InAppNotification
                {
                    Id = Guid.CreateVersion7(),
                    UserId = user,
                    Type = type.ToWireString(),
                    Title = title,
                    Subtitle = subtitle,
                    SourceId = sourceId,
                    Metadata = metadata,
                });
                return new InAppNotificationDto();
            });
        bell.Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, NotificationArchiveReason reason, string _, CancellationToken _) =>
            {
                _archived.Add((id, reason));
                return _bell.RemoveAll(n => n.Id == id) > 0;
            });
        return bell.Object;
    }

    private Task<ConnectorConfigurationRecord> SaveSettingsAsync(ConnectorNoticeName connector) =>
        _configurations.SetActiveAsync(ConnectorNames.Canonical(connector.Name), true, null, default);

    private async Task SendAsync(ConnectorNoticeName connector)
    {
        await _sut.SendAsync(_services, connector, _clock.GetUtcNow(), default);
        _clock.Advance(TimeSpan.FromMinutes(5));
    }

    private Task EndAsync(ConnectorNoticeName connector) => _sut.EndAsync(_services, connector, default);

    [Fact]
    public async Task ManyRunsThatNeedThePerson_GiveEachOwnerOneNoticeThatNamesTheConnector()
    {
        var second = Guid.CreateVersion7().ToString();
        _owners.Add(second);
        await SaveSettingsAsync(CareLink);

        await SendAsync(CareLink);
        await SendAsync(CareLink);

        _bell.Select(n => n.UserId).Should().BeEquivalentTo(_owner, second);
        _bell.Should().AllSatisfy(n =>
        {
            n.Type.Should().Be("connector.sign_in_needed");
            n.Title.Should().Be("connector_sign_in_needed");
            n.Subtitle.Should().Be("connector_sign_in_needed_subtitle");
            n.Metadata.Should().Contain("connectorName", "MiniMed CareLink");
        });
    }

    [Fact]
    public async Task ADismissedNotice_DoesNotComeBackWhileNothingChanged_ButALaterOwnerGetsOne()
    {
        await SaveSettingsAsync(CareLink);
        await SendAsync(CareLink);
        _bell.Clear();

        await SendAsync(CareLink);
        _bell.Should().BeEmpty();

        var later = Guid.CreateVersion7().ToString();
        _owners.Add(later);
        await SendAsync(CareLink);
        _bell.Should().ContainSingle().Which.UserId.Should().Be(later);
    }

    [Fact]
    public async Task ASignInThatWorks_ArchivesTheNoticeOfThatConnectorOnly_AndTheNextNeedIsTold()
    {
        await SaveSettingsAsync(CareLink);
        await SaveSettingsAsync(Glooko);
        await SendAsync(CareLink);
        await SendAsync(Glooko);

        await EndAsync(CareLink);

        _bell.Should().ContainSingle().Which.Metadata.Should().Contain("connectorName", "Glooko");
        _archived.Should().ContainSingle().Which.Reason.Should().Be(NotificationArchiveReason.Completed);

        await SendAsync(CareLink);
        _bell.Should().HaveCount(2);
    }

    [Fact]
    public async Task SettingsThatAPersonSaved_LeaveTheNoticeUntilTheNextRun_AndASecondRefusalReplacesIt()
    {
        await SaveSettingsAsync(Glooko);
        await SendAsync(Glooko);
        var first = _bell.Single().Id;

        await ConnectorSignInNotices.AnsweredAsync(_configurations, await SaveSettingsAsync(Glooko), default);
        _bell.Should().ContainSingle();

        await SendAsync(Glooko);
        await SendAsync(Glooko);

        _bell.Should().ContainSingle().Which.Id.Should().NotBe(first);
        _archived.Should().Equal((first, NotificationArchiveReason.Superseded));
    }

    /// <summary>The run read the old sign-in, so its failure says nothing about the new one.</summary>
    [Fact]
    public async Task SettingsSavedWhileTheRunWasGoing_LeaveTheAnswerToTheNextRun()
    {
        await SaveSettingsAsync(Glooko);
        await SendAsync(Glooko);
        var startedAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await ConnectorSignInNotices.AnsweredAsync(_configurations, await SaveSettingsAsync(Glooko), default);
        var standing = _bell.Single().Id;

        await _sut.SendAsync(_services, Glooko, startedAt, default);

        _bell.Should().ContainSingle().Which.Id.Should().Be(standing);
    }

    /// <summary>A connector that stores a rotated token on every run writes its row on every run.</summary>
    [Fact]
    public async Task ATokenThatTheConnectorStoredDuringTheRun_HoldsNoNoticeBack()
    {
        await SaveSettingsAsync(Glooko);
        var startedAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _configurations.SetActiveAsync("glooko", true, IConnectorConfigurationService.RuntimeModifiedBy, default);

        await _sut.SendAsync(_services, Glooko, startedAt, default);

        _bell.Should().ContainSingle();
    }

    [Fact]
    public async Task APersonWhoIsNoLongerAnOwner_LosesTheNoticeWithTheOthers()
    {
        await SaveSettingsAsync(Glooko);
        await SendAsync(Glooko);
        _owners.Clear();

        await EndAsync(Glooko);

        _bell.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeletedConfiguration_TakesItsNoticeDown_AlsoWhenItWasSetUpAgain(bool setUpAgain)
    {
        await SaveSettingsAsync(Glooko);
        await SendAsync(Glooko);
        await _configurations.DeleteAsync("glooko", default);
        if (setUpAgain)
            await SaveSettingsAsync(Glooko);

        await EndAsync(Glooko);

        _bell.Should().BeEmpty();
    }

    [Fact]
    public async Task ClearedVendorState_StillLetsASignInTakeTheNoticeDown()
    {
        await SaveSettingsAsync(Glooko);
        await SendAsync(Glooko);
        await _configurations.ClearStateAsync("glooko", ConnectorStateSlots.Vendor, default);

        await EndAsync(Glooko);

        _bell.Should().BeEmpty();
    }

    [Fact]
    public async Task ANoticeThatCouldNotBeSent_FailsNoSync_AndIsSentByTheNextRun()
    {
        await SaveSettingsAsync(Glooko);
        _bellFails = true;
        await SendAsync(Glooko);
        _bell.Should().BeEmpty();

        _bellFails = false;
        await SendAsync(Glooko);

        _bell.Should().ContainSingle();
    }

    [Fact]
    public async Task AStoredOccurrenceThatDoesNotRead_StartsANewOne()
    {
        await SaveSettingsAsync(Glooko);
        await _configurations.SetVendorStateAsync("glooko", ConnectorVendorStateKeys.SignInNotice, JsonValue.Create("?"), default);

        await SendAsync(Glooko);

        _bell.Should().ContainSingle();
    }

    [Fact]
    public async Task ASignInThatEndsWithinTwoWeeks_IsToldOnce_AndANewSignInTakesItDown()
    {
        await SaveSettingsAsync(Glooko);
        var end = _clock.GetUtcNow().UtcDateTime.AddDays(14).AddMinutes(1);
        await _sut.EndAsync(_services, Glooko, default, end);
        _bell.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _sut.EndAsync(_services, Glooko, default, end);
        await _sut.EndAsync(_services, Glooko, default, end);
        var told = _bell.Should().ContainSingle().Subject;
        told.Type.Should().Be("connector.sign_in_expiring");
        told.Metadata.Should().Contain("signInExpiresMills", end.ToMills()).And.Contain("connectorName", "Glooko");

        await _sut.EndAsync(_services, Glooko, default, end.AddDays(365));
        _bell.Should().BeEmpty();
    }

    [Fact]
    public async Task ASignInThatEnded_ReplacesTheWarning()
    {
        await SaveSettingsAsync(Glooko);
        await _sut.EndAsync(_services, Glooko, default, _clock.GetUtcNow().UtcDateTime.AddDays(1));

        await SendAsync(Glooko);

        _bell.Should().ContainSingle().Which.Type.Should().Be("connector.sign_in_needed");
    }

    /// <summary>Written out member by member, so a new reason is judged here before it reaches a bell or stays silent.</summary>
    [Fact]
    public void OnlyWhatAPersonCanMend_NeedsThePerson()
    {
        Enum.GetValues<ConnectorSyncReason>().Where(r => ConnectorSignInNotices.NeedsPerson(r)).Should().BeEquivalentTo(
        [
            ConnectorSyncReason.SignInReconnectRequired,
            ConnectorSyncReason.SignInAccountActionRequired,
            ConnectorSyncReason.SignInSavedAccountUnusable,
            ConnectorSyncReason.OwnAddressNeedsOwnSecret,
            ConnectorSyncReason.GoogleHealthReconnectRequired,
            ConnectorSyncReason.GoogleHealthClientChanged,
        ]);
        ConnectorSignInNotices.NeedsPerson(null).Should().BeFalse();
    }
}
