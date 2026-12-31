using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Notifications.External;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Notifications.External;

public sealed class ExternalNotificationServiceTests : IDisposable
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly Guid Viewer = Guid.NewGuid();

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "site");
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<ITenantMembershipRepository> _memberships = new();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly List<TenantMemberRecord> _people = [];
    private readonly Dictionary<Guid, InAppNotificationDto> _stored = [];
    private readonly List<(Guid Id, NotificationArchiveReason Reason, string UserId)> _archived = [];
    private readonly ServiceProvider _provider;

    /// <summary>Runs with the member's id as their notification is about to be stored, and once it is.</summary>
    private Action<string>? _beforeStore;
    private Action<string>? _afterStore;

    private static readonly TenantContext Context = new(Tenant, "site", "Site", true, false);

    private static readonly ExternalNotificationSender Operator =
        ExternalNotificationSender.Operator("Nocturne.run", ["nocturne.run"]);

    private static readonly ExternalNotificationSender App =
        ExternalNotificationSender.App("client-1", "Sugarmate", Guid.NewGuid(), ["app.sugarmate.io"]);

    public ExternalNotificationServiceTests()
    {
        using (var db = _database.CreateContext())
        {
            db.Subjects.AddRange(new[] { Owner, Admin, Viewer }.Select(id => new SubjectEntity { Id = id, Name = "Member" }));
            db.SaveChanges();
        }

        _people.Add(Member(Owner, RoleSeeds.Owner));
        _people.Add(Member(Admin, RoleSeeds.Admin));
        _people.Add(Member(Viewer, RoleSeeds.Viewer));

        _memberships
            .Setup(m => m.ListLivePeopleAsync(Tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _people.ToList());

        _notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Returns((string userId, InAppNotificationType type, string title, NotificationCategory? category, NotificationUrgency? urgency,
                string? icon, string? source, string? subtitle, string? sourceId, List<NotificationActionDto>? actions,
                ResolutionConditions? conditions, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                _beforeStore?.Invoke(userId);
                var dto = new InAppNotificationDto
                {
                    Id = Guid.NewGuid(),
                    Type = type.ToWireString(),
                    Title = title,
                    Subtitle = subtitle,
                    Category = category!.Value,
                    Urgency = urgency!.Value,
                    Source = source,
                    SourceId = sourceId,
                    Actions = actions ?? [],
                    Metadata = metadata,
                };
                _stored[dto.Id] = dto;
                Conditions[dto.Id] = conditions;
                Recipients[dto.Id] = userId;
                _afterStore?.Invoke(userId);
                return Task.FromResult(dto);
            });
        _notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, NotificationArchiveReason reason, string userId, CancellationToken _) =>
            {
                _archived.Add((id, reason, userId));
                return Task.FromResult(true);
            });

        var repository = new Mock<IInAppNotificationRepository>();
        repository
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) =>
                _stored.ContainsKey(id) ? new InAppNotification { Id = id } : null);
        repository
            .Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string userId, string source, CancellationToken _) =>
                (IReadOnlyList<InAppNotification>)[.. _stored.Values
                    .Where(n => n.Source == source && Recipients[n.Id] == userId && _archived.All(a => a.Id != n.Id))
                    .Select(n => new InAppNotification { Id = n.Id, Source = n.Source, SourceId = n.SourceId })]);

        var services = new ServiceCollection();
        _database.AddToServices(services);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => _notifications.Object);
        services.AddScoped(_ => repository.Object);
        services.AddScoped<IExternalNoticeMuteRepository, ExternalNoticeMuteRepository>();
        _provider = services.BuildServiceProvider();
    }

    private Dictionary<Guid, ResolutionConditions?> Conditions { get; } = [];

    private Dictionary<Guid, string> Recipients { get; } = [];

    [Fact]
    public async Task AnOwnersNoticeReachesEveryOwnerAndNobodyElse()
    {
        var result = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));

        result.RecipientCount.Should().Be(1);
        result.Recipients.Should().ContainSingle()
            .Which.Should().Be(new ExternalNotificationRecipient(Owner, ExternalNotificationDelivery.Created, _stored.Keys.Single()));
    }

    [Fact]
    public async Task AMembersNoticeReachesEveryMember()
    {
        var result = await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Members));

        result.Recipients.Select(r => r.SubjectId).Should().BeEquivalentTo([Owner, Admin, Viewer]);
        Recipients.Values.Should().BeEquivalentTo([Owner.ToString(), Admin.ToString(), Viewer.ToString()]);
    }

    [Fact]
    public async Task EachMemberGetsEveryTextInTheirOwnLanguageElseEnglish()
    {
        Speaks((Owner, "de"), (Admin, "fr"), (Viewer, null));

        await SendAsync(Operator, new TestRequest
        {
            Key = "renewal",
            Audience = ExternalNotificationAudience.Members,
            Title = ByLanguage(("fr", "Titre"), ("en", "Title"), ("DE", "Titel")),
            Body = ByLanguage(("de", "Text"), ("en", "Body")),
            Link = new ExternalNotificationLink
            {
                Label = ByLanguage(("en", "Open"), ("de", "Öffnen")),
                Url = "https://billing.nocturne.run/plan",
            },
        });

        Received(Owner).Should().Be(("Titel", "Text", "Öffnen", "Öffnen"));
        Received(Admin).Should().Be(("Titre", "Body", "Open", "Open"));
        Received(Viewer).Should().Be(("Title", "Body", "Open", "Open"));
    }

    [Fact]
    public async Task WithNeitherTheMembersLanguageNorEnglishTheFirstTextIsSent()
    {
        Speaks((Owner, "nl"));

        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners) with
        {
            Title = ByLanguage(("ja", "J"), ("de", "D")),
        });

        _stored.Values.Single().Title.Should().Be("J");
    }

    [Fact]
    public async Task ANoticeInOneLanguageAsksForNobodysLanguage()
    {
        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Members, link: true));

        _subjects.VerifyNoOtherCalls();
    }

    private static LocalizedText ByLanguage(params (string Language, string Text)[] texts) =>
        LocalizedText.Of(texts.Select(t => KeyValuePair.Create(t.Language, t.Text)));

    private void Speaks(params (Guid Subject, string? Language)[] members) =>
        _subjects
            .Setup(s => s.GetManyAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) =>
                [.. members.Where(m => ids.Contains(m.Subject)).Select(m => Subject(m.Subject, m.Language))]);

    private static SubjectRecord Subject(Guid id, string? language) => new(
        id, "Member", Username: null, Email: null, EmailConfirmedAt: null, Notes: null, IsActive: true, IsSystemSubject: false,
        IsDemoSubject: false, Kind: SubjectKind.Local, IsPlatformAdmin: false, ApprovalStatus: "Approved", AccessRequestMessage: null,
        PreferredLanguage: language, Preferences: null, AvatarUrl: null, CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow,
        LastLoginAt: null, Roles: []);

    private (string Title, string? Body, string Action, string? LinkLabel) Received(Guid member)
    {
        var notice = _stored[Recipients.Single(r => r.Value == member.ToString()).Key];
        return (notice.Title, notice.Subtitle, notice.Actions[0].Label, notice.Metadata!["linkLabel"].ToString());
    }

    [Fact]
    public async Task ATenantWithNoOwnerGetsAnOwnersNoticeNowhere()
    {
        _people.RemoveAll(p => p.SubjectId == Owner);

        var result = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));

        result.RecipientCount.Should().Be(0);
        result.Recipients.Should().BeEmpty();
        _stored.Should().BeEmpty("an owners notice never falls back to the members");
    }

    [Fact]
    public async Task TheOperatorMustNameTheAudience()
    {
        var refusal = await RefusedAsync(Operator, Request("renewal", audience: null));

        refusal.Should().Be(ExternalNotificationRefusal.BadRequest("audience_required", refusal.Detail));
    }

    [Fact]
    public async Task ANoticeWithNoUrgencyIsInformationThatNoDeviceMirrors()
    {
        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners, link: true));

        var created = _stored.Values.Single();
        created.Urgency.Should().Be(NotificationUrgency.Info);
        created.Category.Should().Be(NotificationCategory.Informational);
        DeviceNotificationMirror.Qualifies(created, typeMirrored: true).Should().BeFalse("it stays in the tray, with no banner and no push");
        created.Type.Should().Be(InAppNotificationType.ExternalOperator.ToWireString());
        created.Source.Should().Be(ExternalNotificationSender.OperatorId);
        created.Actions.Select(a => a.ActionId).Should().Equal("navigate", "dismiss");
        created.Metadata.Should().Contain(new Dictionary<string, object>
        {
            [ExternalNotificationSender.SenderKindKey] = "operator",
            [ExternalNotificationSender.SenderNameKey] = "Nocturne.run",
            [ExternalNotificationSender.LinkUrlKey] = "https://billing.nocturne.run/plan",
            [ExternalNotificationSender.LinkLabelKey] = "See your plan",
        });
    }

    [Fact]
    public async Task AnInfoNoticeIsTheNoticeWithNoUrgency()
    {
        await SendAsync(Operator, Request("plain", ExternalNotificationAudience.Owners, link: true));
        await SendAsync(Operator, Request("info", ExternalNotificationAudience.Owners, link: true) with
        {
            Urgency = ExternalNotificationUrgency.Info,
        });

        var plain = _stored.Values.Single(n => n.SourceId == "plain");
        var info = _stored.Values.Single(n => n.SourceId == "info");
        info.Should().BeEquivalentTo(plain, o => o.Excluding(n => n.Id).Excluding(n => n.SourceId));
        MirroredToDevices(info).Should().BeFalse();
    }

    [Fact]
    public async Task TheOperatorsWarnIsAReminderTheDevicesMirror()
    {
        await SendAsync(Operator, Request("build-expiry", ExternalNotificationAudience.Owners, link: true) with
        {
            Urgency = ExternalNotificationUrgency.Warn,
        });

        var created = _stored.Values.Single();
        created.Urgency.Should().Be(NotificationUrgency.Warn);
        created.Category.Should().Be(NotificationCategory.Reminder);
        MirroredToDevices(created).Should().BeTrue("the template of an operator notice does not hold a reminder back");
        created.Type.Should().Be(InAppNotificationType.ExternalOperator.ToWireString());
        created.Source.Should().Be(ExternalNotificationSender.OperatorId);
        created.Actions.Select(a => a.ActionId).Should().Equal("navigate", "dismiss");
        created.Metadata.Should().Contain(new Dictionary<string, object>
        {
            [ExternalNotificationSender.SenderKindKey] = "operator",
            [ExternalNotificationSender.SenderNameKey] = "Nocturne.run",
        });
        Conditions[created.Id]!.ExpiresAt.Should().Be(_clock.GetUtcNow().UtcDateTime.AddDays(30));
    }

    [Fact]
    public async Task ARepeatOfAWarnSendsNothingMore()
    {
        var warn = Request("build-expiry", ExternalNotificationAudience.Owners) with { Urgency = ExternalNotificationUrgency.Warn };

        var first = await SendAsync(Operator, warn);
        var second = await SendAsync(Operator, warn);
        var asInfo = await SendAsync(Operator, warn with { Urgency = ExternalNotificationUrgency.Info });

        second.Should().BeEquivalentTo(first);
        asInfo.Should().BeEquivalentTo(first, "the key is used, whatever urgency a repeat names");
        _stored.Should().ContainSingle().Which.Value.Urgency.Should().Be(NotificationUrgency.Warn);
    }

    [Fact]
    public async Task AnAppCannotSendAWarn()
    {
        var warn = Request("a", audience: null) with { Urgency = ExternalNotificationUrgency.Warn };

        var refusal = await RefusedAsync(App, warn, grantingSubjectId: Owner);

        refusal.StatusCode.Should().Be(400);
        refusal.Error.Should().Be("urgency_not_allowed");
        _stored.Should().BeEmpty();

        var asInfo = await SendAsync(App, warn with { Urgency = ExternalNotificationUrgency.Info }, grantingSubjectId: Owner);
        asInfo.Recipients.Should().ContainSingle("a refused send uses no key")
            .Which.Status.Should().Be(ExternalNotificationDelivery.Created);
        _stored.Values.Single().Urgency.Should().Be(NotificationUrgency.Info);
        _stored.Values.Single().Category.Should().Be(NotificationCategory.Informational);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task AnUrgencyThatNamesNoLevelIsRefusedForEverySender(int value)
    {
        var request = Request("a", ExternalNotificationAudience.Owners) with { Urgency = (ExternalNotificationUrgency)value };

        (await RefusedAsync(Operator, request)).Should().Be(
            ExternalNotificationRefusal.BadRequest("invalid_urgency", "The urgency must be info or warn."));
        (await RefusedAsync(App, request, grantingSubjectId: Owner)).Error.Should().Be("invalid_urgency");
        _stored.Should().BeEmpty();
    }

    [Fact]
    public async Task ANoticeWithNoLinkOffersOnlyDismiss()
    {
        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));

        _stored.Values.Single().Actions.Select(a => a.ActionId).Should().Equal("dismiss");
        _stored.Values.Single().Actions.Select(a => a.Label).Should().Equal(NotificationLabel.Dismiss.ToWireString());
    }

    [Fact]
    public async Task ANoticeExpiresAfterThirtyDaysUnlessTheSenderSaysOtherwise()
    {
        await SendAsync(Operator, Request("a", ExternalNotificationAudience.Owners));
        var requested = _clock.GetUtcNow().AddDays(60);
        await SendAsync(Operator, Request("b", ExternalNotificationAudience.Owners) with { ExpiresAt = requested });

        Conditions.Values.Select(c => c!.ExpiresAt).Should().BeEquivalentTo(new DateTime?[]
        {
            _clock.GetUtcNow().UtcDateTime.AddDays(30),
            requested.UtcDateTime,
        });
    }

    [Fact]
    public async Task ARepeatSendReturnsTheNoticeItMadeAndSendsNothing()
    {
        var first = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));
        var second = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));

        second.Should().BeEquivalentTo(first);
        _stored.Should().ContainSingle();
    }

    [Fact]
    public async Task ARepeatSendAfterTheNoticeWasCleanedUpReportsItAlreadySent()
    {
        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));
        _stored.Clear();

        var again = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));

        again.Recipients.Should().ContainSingle()
            .Which.Should().Be(new ExternalNotificationRecipient(Owner, ExternalNotificationDelivery.AlreadySent, null));
        _stored.Should().BeEmpty();
    }

    [Fact]
    public async Task OneSendersKeyDoesNotUseUpAnothers()
    {
        await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));
        await SendAsync(App with { }, Request("renewal", audience: null), grantingSubjectId: Owner);

        _stored.Should().HaveCount(2);
    }

    [Fact]
    public async Task WithdrawingArchivesTheKeyForEveryMemberItReached()
    {
        await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Members));
        await SendAsync(Operator, Request("other", ExternalNotificationAudience.Members));
        var maintenance = _stored.Values.Where(n => n.SourceId == "maintenance").Select(n => n.Id).ToList();

        var withdrawn = await Service().WithdrawAsync(Operator, Context, "maintenance", null, CancellationToken.None);

        withdrawn.Result!.WithdrawnCount.Should().Be(3);
        _archived.Select(a => a.Id).Should().BeEquivalentTo(maintenance);
        _archived.Should().OnlyContain(a => a.Reason == NotificationArchiveReason.Withdrawn
            && Recipients[a.Id] == a.UserId);

        var again = await Service().WithdrawAsync(Operator, Context, "maintenance", null, CancellationToken.None);
        again.Result!.WithdrawnCount.Should().Be(0);

        var resent = await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Members));
        resent.Recipients.Should().OnlyContain(r => r.Status == ExternalNotificationDelivery.Created);
        _stored.Should().HaveCount(6, "a withdrawn key stays used");
    }

    [Theory]
    [InlineData("owner", 3)]
    [InlineData("admin", 3)]
    [InlineData("viewer", 1)]
    [InlineData("gone", 0)]
    public async Task AnAppWithdrawsWhatItsGranterMayReach(string granter, int withdrawn)
    {
        var subject = granter switch { "owner" => Owner, "admin" => Admin, "viewer" => Viewer, _ => Guid.NewGuid() };
        await SendAsync(App, Request("a", ExternalNotificationAudience.Members), grantingSubjectId: Owner);

        var outcome = await Service().WithdrawAsync(App, Context, "a", subject, CancellationToken.None);

        _archived.Should().HaveCount(withdrawn);
        if (withdrawn == 0)
            outcome.Refusal!.Error.Should().Be("unknown_key");
        else
            outcome.Result!.WithdrawnCount.Should().Be(withdrawn);
        if (granter == "viewer")
            _archived.Should().OnlyContain(a => a.UserId == Viewer.ToString());
    }

    [Fact]
    public async Task WithdrawingAKeyNeverSentIsNotFound()
    {
        var outcome = await Service().WithdrawAsync(Operator, Context, "never", null, CancellationToken.None);

        outcome.Refusal!.StatusCode.Should().Be(404);
        outcome.Refusal.Error.Should().Be("unknown_key");
    }

    [Fact]
    public async Task AnAppNotifiesOnlyTheMemberWhoGrantedItByDefault()
    {
        var result = await SendAsync(App, Request("a", audience: null), grantingSubjectId: Viewer);

        result.Recipients.Select(r => r.SubjectId).Should().Equal(Viewer);
        _stored.Values.Single().Type.Should().Be(InAppNotificationType.ExternalApp.ToWireString());
        _stored.Values.Single().Source.Should().Be("app:client-1");
        _stored.Values.Single().Metadata![ExternalNotificationSender.SenderKindKey].Should().Be("app");
    }

    [Theory]
    [InlineData(ExternalNotificationAudience.Owners)]
    [InlineData(ExternalNotificationAudience.Members)]
    public async Task AnAppAPlainMemberGrantedCannotNameAnAudience(ExternalNotificationAudience audience)
    {
        var refusal = await RefusedAsync(App, Request("a", audience), grantingSubjectId: Viewer);

        refusal.StatusCode.Should().Be(403);
        refusal.Error.Should().Be("audience_not_allowed");
        _stored.Should().BeEmpty();
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    public async Task AnAppAnOwnerOrAdministratorGrantedMayNotifyTheMembers(string granter)
    {
        var result = await SendAsync(
            App, Request("a", ExternalNotificationAudience.Members), grantingSubjectId: granter == "owner" ? Owner : Admin);

        result.Recipients.Select(r => r.SubjectId).Should().BeEquivalentTo([Owner, Admin, Viewer]);
    }

    [Fact]
    public async Task AnAppSendsFiveNewKeysToASiteInADay()
    {
        for (var i = 0; i < ExternalNotificationSender.AppDailyLimit; i++)
        {
            await SendAsync(App, Request($"k{i}", audience: null), grantingSubjectId: Viewer);
            _clock.Advance(TimeSpan.FromHours(1));
        }

        var refusal = await RefusedAsync(App, Request("k5", audience: null), grantingSubjectId: Viewer);
        refusal.StatusCode.Should().Be(429);
        refusal.Error.Should().Be("rate_limited");
        refusal.RetryAfter.Should().Be(TimeSpan.FromHours(19), "the first send of the day leaves the window then");

        var repeat = await SendAsync(App, Request("k0", audience: null), grantingSubjectId: Viewer);
        repeat.Recipients.Should().ContainSingle("a repeat of a key already sent does not count");

        _clock.Advance(TimeSpan.FromHours(19) + TimeSpan.FromSeconds(1));
        (await SendAsync(App, Request("k5", audience: null), grantingSubjectId: Viewer)).RecipientCount.Should().Be(1);
    }

    [Fact]
    public async Task TheOperatorIsNotRateLimited()
    {
        for (var i = 0; i < 20; i++)
            await SendAsync(Operator, Request($"k{i}", ExternalNotificationAudience.Owners));

        _stored.Should().HaveCount(20);
    }

    [Fact]
    public async Task AnInactiveTenantIsAConflict()
    {
        var outcome = await Service().SendAsync(
            Operator, Context with { IsActive = false }, Request("a", ExternalNotificationAudience.Owners), null,
            CancellationToken.None);

        outcome.Refusal.Should().Be(ExternalNotificationRefusal.TenantInactive);
    }

    [Fact]
    public async Task AFailedCreateReleasesTheClaimSoTheNextSendMakesIt()
    {
        _notifications
            .SetupSequence(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"))
            .ReturnsAsync(new InAppNotificationDto { Id = Guid.NewGuid() });

        var failing = () => SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));
        await failing.Should().ThrowAsync<InvalidOperationException>();

        var retried = await SendAsync(Operator, Request("renewal", ExternalNotificationAudience.Owners));
        retried.Recipients.Should().ContainSingle().Which.Status.Should().Be(ExternalNotificationDelivery.Created);
    }

    private static readonly ExternalNotificationRequest Maintenance = Request("maintenance", ExternalNotificationAudience.Members);

    private void EveryMemberHasOneNotice()
    {
        var active = Recipients.Where(r => _archived.All(a => a.Id != r.Key)).Select(r => r.Value);
        active.Should().BeEquivalentTo([Owner.ToString(), Admin.ToString(), Viewer.ToString()]);
    }

    /// <summary>A send that ends at the second member as a stopped process does: nothing is released.</summary>
    private async Task ASendStopsAtTheSecondMemberAsync()
    {
        _beforeStore = userId =>
        {
            if (userId == Admin.ToString())
                throw new InvalidOperationException("stopped");
        };
        var ledger = new StoppedLedger(Ledger());
        var send = () => Service(ledger).SendAsync(Operator, Context, Maintenance, null, CancellationToken.None);
        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("stopped");
        _beforeStore = null;
    }

    [Fact]
    public async Task ASendThatFailsForOneMemberLeavesTheRestToARepeat()
    {
        _beforeStore = userId =>
        {
            if (userId == Admin.ToString())
                throw new InvalidOperationException("down");
        };
        var failing = () => SendAsync(Operator, Maintenance);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        Recipients.Values.Should().Equal(Owner.ToString());
        _beforeStore = null;

        var repeated = await SendAsync(Operator, Maintenance);

        repeated.Recipients.Should().OnlyContain(r => r.NotificationId != null);
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task ANoticeThatWasStoredBeforeItsSendFailedIsNotMadeAgain()
    {
        _afterStore = userId =>
        {
            if (userId == Admin.ToString())
                throw new InvalidOperationException("could not announce it");
        };
        var failing = () => SendAsync(Operator, Maintenance);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        _afterStore = null;

        var repeated = await SendAsync(Operator, Maintenance);

        _stored.Should().HaveCount(3);
        repeated.Recipients.Select(r => r.NotificationId).Should().BeEquivalentTo(_stored.Keys.Select(id => (Guid?)id));
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task ARepeatServesTheClaimsOfASendThatStoppedOnceTheirBoundHasPassed()
    {
        await ASendStopsAtTheSecondMemberAsync();

        _clock.Advance(ExternalNotificationLedger.ClaimBound - TimeSpan.FromSeconds(1));
        var early = await SendAsync(Operator, Maintenance);
        early.Recipients.Where(r => r.NotificationId is null).Select(r => r.SubjectId).Should().Equal(Admin, Viewer);
        _stored.Should().HaveCount(1, "the first send can still be at work");

        _clock.Advance(TimeSpan.FromSeconds(1));
        var late = await SendAsync(Operator, Maintenance);

        late.Recipients.Should().OnlyContain(r => r.NotificationId != null);
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task AFailedReleaseDoesNotReplaceTheFailure()
    {
        _beforeStore = _ => throw new InvalidOperationException("down");
        var ledger = new StoppedLedger(Ledger()) { ReleaseFails = true };

        var send = () => Service(ledger).SendAsync(Operator, Context, Maintenance, null, CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("down");
    }

    [Fact]
    public async Task ServingAStoppedClaimIsNoNewKey()
    {
        _beforeStore = _ => throw new InvalidOperationException("stopped");
        var send = () => Service(new StoppedLedger(Ledger())).SendAsync(
            App, Context, Request("k0", audience: null), Viewer, CancellationToken.None);
        await send.Should().ThrowAsync<InvalidOperationException>();
        _beforeStore = null;
        for (var i = 1; i < ExternalNotificationSender.AppDailyLimit; i++)
            await SendAsync(App, Request($"k{i}", audience: null), grantingSubjectId: Viewer);
        _clock.Advance(TimeSpan.FromHours(1));
        await using (var db = await _provider.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync(default))
        {
            db.ExternalNotifications.Add(new ExternalNotificationEntity
            {
                Id = Guid.NewGuid(),
                SenderKind = App.KindName,
                SenderId = App.Id,
                SenderName = App.Name,
                TenantId = Tenant,
                SubjectId = Viewer,
                Key = "k5",
                NotificationId = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var repeat = await SendAsync(App, Request("k0", audience: null), grantingSubjectId: Viewer);

        repeat.Recipients.Should().ContainSingle().Which.NotificationId.Should().NotBeNull();
    }

    [Fact]
    public async Task TwoSendsOfOneKeyAtOnceMakeOneNoticeForEachMember()
    {
        ExternalNotificationSendResult? other = null;
        _beforeStore = userId =>
        {
            if (userId != Admin.ToString() || other is not null)
                return;
            _clock.Advance(ExternalNotificationLedger.ClaimBound - TimeSpan.FromSeconds(1));
            other = SendAsync(Operator, Maintenance).GetAwaiter().GetResult();
        };

        var first = await SendAsync(Operator, Maintenance);

        other!.Recipients.Where(r => r.NotificationId is null).Select(r => r.SubjectId).Should().Equal(Admin, Viewer);
        first.Recipients.Should().OnlyContain(r => r.NotificationId != null);
        _stored.Should().HaveCount(3);
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task ASendThatIsOvertakenMakesNoSecondNotice()
    {
        ExternalNotificationSendResult? other = null;
        _beforeStore = userId =>
        {
            if (userId != Admin.ToString() || other is not null)
                return;
            _clock.Advance(ExternalNotificationLedger.ClaimBound);
            other = new ExternalNotificationSendResult(0, []);
            other = SendAsync(Operator, Maintenance).GetAwaiter().GetResult();
        };

        await SendAsync(Operator, Maintenance);

        other!.Recipients.Should().OnlyContain(r => r.NotificationId != null);
        _archived.Should().ContainSingle("the late notice of the first send is taken back")
            .Which.UserId.Should().Be(Admin.ToString());
        Recipients.Values.Count(id => id == Viewer.ToString()).Should().Be(1, "the first send no longer holds that claim");
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task ASlowSendKeepsTheClaimsItHasNotReached()
    {
        ExternalNotificationSendResult? other = null;
        _beforeStore = userId =>
        {
            if (userId == Owner.ToString() || other is not null)
                return;
            _clock.Advance(ExternalNotificationLedger.ClaimBound - TimeSpan.FromMinutes(1));
            if (userId == Viewer.ToString())
                other = SendAsync(Operator, Maintenance).GetAwaiter().GetResult();
        };

        await SendAsync(Operator, Maintenance);

        other!.Recipients.Single(r => r.SubjectId == Viewer).NotificationId.Should().BeNull("the first send is making it");
        _archived.Should().BeEmpty();
        EveryMemberHasOneNotice();
    }

    [Fact]
    public async Task ANoticeWithdrawnAfterItsSendFailedReachesNoOneByARepeat()
    {
        _beforeStore = userId =>
        {
            if (userId == Admin.ToString())
                throw new InvalidOperationException("down");
        };
        var failing = () => SendAsync(Operator, Maintenance);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        _beforeStore = null;
        await Service().WithdrawAsync(Operator, Context, "maintenance", grantingSubjectId: null, CancellationToken.None);

        var repeated = await SendAsync(Operator, Maintenance);

        repeated.Recipients.Select(r => r.SubjectId).Should().Equal(Owner);
        _stored.Should().HaveCount(1);
    }

    [Fact]
    public async Task ANoticeWithdrawnDuringItsSendReachesNoFurtherMember()
    {
        _beforeStore = userId =>
        {
            if (userId == Admin.ToString())
                Service().WithdrawAsync(Operator, Context, "maintenance", grantingSubjectId: null, CancellationToken.None).GetAwaiter().GetResult();
        };

        await SendAsync(Operator, Maintenance);

        Recipients.Values.Should().BeEquivalentTo([Owner.ToString(), Admin.ToString()]);
        _archived.Select(a => a.UserId).Should().BeEquivalentTo([Owner.ToString(), Admin.ToString()]);
    }

    [Fact]
    public async Task ANoticeWithdrawnWhileItsSendFailsIsNotSentByARepeat()
    {
        _beforeStore = userId =>
        {
            if (userId != Admin.ToString())
                return;
            Service().WithdrawAsync(Operator, Context, "maintenance", grantingSubjectId: null, CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("down");
        };
        var failing = () => SendAsync(Operator, Maintenance);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        _beforeStore = null;
        _clock.Advance(ExternalNotificationLedger.ClaimBound);

        await SendAsync(Operator, Maintenance);

        _stored.Should().HaveCount(1, "a withdrawn key stays used");
    }

    private async Task<ExternalNotificationSendResult> SendAsync(
        ExternalNotificationSender sender, ExternalNotificationRequest request, Guid? grantingSubjectId = null)
    {
        var outcome = await Service().SendAsync(sender, Context, request, grantingSubjectId, CancellationToken.None);
        outcome.Refusal.Should().BeNull();
        return outcome.Result!;
    }

    private async Task<ExternalNotificationRefusal> RefusedAsync(
        ExternalNotificationSender sender, ExternalNotificationRequest request, Guid? grantingSubjectId = null)
    {
        var outcome = await Service().SendAsync(sender, Context, request, grantingSubjectId, CancellationToken.None);
        outcome.Result.Should().BeNull();
        return outcome.Refusal!;
    }

    /// <summary>Whether the notification service mirrors the notice, by the template the API registers for its type.</summary>
    private static bool MirroredToDevices(InAppNotificationDto notice) =>
        DeviceNotificationMirror.Qualifies(
            notice,
            new NotificationTemplateRegistry().AddBuiltInTemplates().GetStoredTemplate(notice.Type)!.MirroredToDevices);

    private async Task MuteAsync(Guid member, ExternalNotificationSender sender, bool muted = true)
    {
        await using var scope = TenantJobScope.Open(_provider.GetRequiredService<IServiceScopeFactory>(), Context, "test");
        await scope.ServiceProvider.GetRequiredService<IExternalNoticeMuteRepository>()
            .SetMutedAsync(member, sender.KindName, sender.MuteId, muted);
    }

    [Fact]
    public async Task AMemberWhoMutedTheSenderGetsNoNoticeAndIsReportedAsMuted()
    {
        await MuteAsync(Viewer, Operator);

        var result = await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Members));

        result.RecipientCount.Should().Be(2);
        result.Recipients.Should().ContainSingle(r => r.Status == ExternalNotificationDelivery.Muted)
            .Which.Should().Be(new ExternalNotificationRecipient(Viewer, ExternalNotificationDelivery.Muted, null));
        Recipients.Values.Should().BeEquivalentTo([Owner.ToString(), Admin.ToString()]);
    }

    private static TestRequest Reminder(string key, ExternalNotificationAudience? audience = ExternalNotificationAudience.Members) =>
        Request(key, audience) with { Urgency = ExternalNotificationUrgency.Warn };

    [Fact]
    public async Task AReminderOfTheOperatorReachesTheOwnersWhoMutedItAndNobodyElseWhoDid()
    {
        var secondOwner = Guid.NewGuid();
        using (var db = _database.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = secondOwner, Name = "Member" });
            db.SaveChanges();
        }

        _people.Add(Member(secondOwner, RoleSeeds.Owner));
        foreach (var member in new[] { Owner, secondOwner, Admin, Viewer })
            await MuteAsync(member, Operator);

        var result = await SendAsync(Operator, Reminder("renewal"));

        result.RecipientCount.Should().Be(2);
        result.Recipients.Select(r => (r.SubjectId, r.Status, HasNotice: r.NotificationId is not null)).Should().BeEquivalentTo([
            (Owner, ExternalNotificationDelivery.Created, true),
            (secondOwner, ExternalNotificationDelivery.Created, true),
            (Admin, ExternalNotificationDelivery.Muted, false),
            (Viewer, ExternalNotificationDelivery.Muted, false),
        ]);
        Recipients.Values.Should().BeEquivalentTo([Owner.ToString(), secondOwner.ToString()]);
        (await Service().WithdrawAsync(Operator, Context, "renewal", null, CancellationToken.None)).Result!.WithdrawnCount.Should().Be(2);
    }

    [Fact]
    public async Task AnInformationOfTheOperatorReachesNobodyWhoMutedItAndAReminderDoesNotBringItBack()
    {
        await MuteAsync(Owner, Operator);

        var result = await SendAsync(Operator, Request("news", ExternalNotificationAudience.Owners));
        var repeat = await SendAsync(Operator, Reminder("news", ExternalNotificationAudience.Owners));

        result.RecipientCount.Should().Be(0);
        repeat.Recipients.Should().Equal(new ExternalNotificationRecipient(Owner, ExternalNotificationDelivery.Muted, null));
        _stored.Should().BeEmpty();
    }

    [Fact]
    public async Task WhoOwnsTheSiteIsReadWhenTheReminderIsSent()
    {
        await MuteAsync(Owner, Operator);
        await MuteAsync(Viewer, Operator);
        _people.Clear();
        _people.Add(Member(Owner, RoleSeeds.Viewer));
        _people.Add(Member(Viewer, RoleSeeds.Owner));

        await SendAsync(Operator, Reminder("renewal"));

        Recipients.Values.Should().Equal(Viewer.ToString());
    }

    [Fact]
    public void NoAppRemindsAnOwnerWhoMutedIt()
    {
        ExternalNotificationService.RemindsInSpiteOfAMute(ExternalSenderKind.App, Member(Owner, RoleSeeds.Owner)).Should().BeFalse();
        ExternalNotificationService.RemindsInSpiteOfAMute(ExternalSenderKind.Operator, Member(Owner, RoleSeeds.Owner)).Should().BeTrue();
    }

    [Fact]
    public async Task AMuteIsForOneSenderOnly()
    {
        await MuteAsync(Owner, App);

        (await SendAsync(Operator, Request("k", ExternalNotificationAudience.Owners))).RecipientCount.Should().Be(1);
        (await SendAsync(App, Request("k", audience: null), grantingSubjectId: Owner)).RecipientCount.Should().Be(0);
        var otherApp = App with { Id = "client-2", MuteId = "client-2" };
        (await SendAsync(otherApp, Request("k", audience: null), grantingSubjectId: Owner)).RecipientCount.Should().Be(1);
        var reinstalled = App with { Id = "client-3" };
        (await SendAsync(reinstalled, Request("k", audience: null), grantingSubjectId: Owner)).RecipientCount.Should().Be(0);
    }

    [Fact]
    public async Task EndingAMuteBringsNewNoticesAndNoneSentWhileMuted()
    {
        await MuteAsync(Owner, Operator);
        await SendAsync(Operator, Request("while-muted", ExternalNotificationAudience.Owners));
        await MuteAsync(Owner, Operator, muted: false);

        var repeat = await SendAsync(Operator, Request("while-muted", ExternalNotificationAudience.Owners));
        repeat.Recipients.Single().Status.Should().Be(ExternalNotificationDelivery.Muted);
        _stored.Should().BeEmpty();

        await SendAsync(Operator, Request("after", ExternalNotificationAudience.Owners));
        _stored.Values.Single().SourceId.Should().Be("after");
    }

    /// <summary>A send that stops before the notices are made must not leave the muted member looking served.</summary>
    [Fact]
    public async Task TheClaimItselfRecordsTheMute()
    {
        var ledger = new ExternalNotificationLedger(_provider.GetRequiredService<INocturneDbContextFactory>());
        await ledger.ClaimAsync(
            Operator, Tenant, "k", [Owner, Viewer], new HashSet<Guid> { Viewer }, null, _clock.GetUtcNow().UtcDateTime, CancellationToken.None);

        (await ledger.ListAsync(Operator, Tenant, "k", CancellationToken.None))
            .Where(e => e.IsMuted).Select(e => e.SubjectId).Should().Equal(Viewer);
    }

    [Fact]
    public async Task WithdrawingCountsOnlyTheMembersWhoGotTheNotice()
    {
        await MuteAsync(Viewer, Operator);
        await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Members));

        var outcome = await Service().WithdrawAsync(Operator, Context, "maintenance", null, CancellationToken.None);

        outcome.Result!.WithdrawnCount.Should().Be(2);
        _archived.Select(a => a.UserId).Should().BeEquivalentTo([Owner.ToString(), Admin.ToString()]);
    }

    [Fact]
    public async Task ANoticeHeldBackByAMuteIsNoStoppedClaim()
    {
        await MuteAsync(Owner, Operator);
        await SendAsync(Operator, Request("while-muted", ExternalNotificationAudience.Owners));
        await MuteAsync(Owner, Operator, muted: false);
        _clock.Advance(ExternalNotificationLedger.ClaimBound);

        var repeat = await SendAsync(Operator, Request("while-muted", ExternalNotificationAudience.Owners));

        repeat.Recipients.Single().Status.Should().Be(ExternalNotificationDelivery.Muted);
        _stored.Should().BeEmpty();
    }

    [Fact]
    public async Task ASendThatFailsKeepsTheMuteOnRecord()
    {
        await MuteAsync(Viewer, Operator);
        _beforeStore = _ => throw new InvalidOperationException("down");
        var failing = () => SendAsync(Operator, Maintenance);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        _beforeStore = null;
        await MuteAsync(Viewer, Operator, muted: false);

        await SendAsync(Operator, Maintenance);

        Recipients.Values.Should().BeEquivalentTo([Owner.ToString(), Admin.ToString()]);
    }

    [Fact]
    public async Task AWithdrawnKeyThatEveryoneHadMutedReachesNoOneElse()
    {
        await MuteAsync(Owner, Operator);
        await SendAsync(Operator, Request("maintenance", ExternalNotificationAudience.Owners));

        var outcome = await Service().WithdrawAsync(Operator, Context, "maintenance", null, CancellationToken.None);
        await SendAsync(Operator, Maintenance);

        outcome.Result!.WithdrawnCount.Should().Be(0);
        _stored.Should().BeEmpty();
    }

    private static TestRequest Request(string key, ExternalNotificationAudience? audience, bool link = false) =>
        new()
        {
            Key = key,
            Audience = audience,
            Title = "Your plan renews soon",
            Body = "It renews on 1 December.",
            Link = link ? new ExternalNotificationLink { Label = "See your plan", Url = "https://billing.nocturne.run/plan" } : null,
        };

    private ExternalNotificationLedger Ledger() => new(_provider.GetRequiredService<INocturneDbContextFactory>());

    private ExternalNotificationService Service(IExternalNotificationLedger? ledger = null) => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        ledger ?? Ledger(),
        _memberships.Object,
        _subjects.Object,
        _clock,
        NullLogger<ExternalNotificationService>.Instance);

    private static TenantMemberRecord Member(Guid subjectId, string role) => new(
        Guid.NewGuid(), Tenant, subjectId, role, role, SubjectIsActive: true, IsSystemSubject: false,
        IsDemoSubject: false, SubjectKind: Nocturne.Core.Models.Authorization.SubjectKind.Local, HomeServer: null, IsPlatformAdmin: false, HasConfirmedEmail: false,
        Roles: [new TenantMemberRoleRecord(Guid.NewGuid(), role, role, RoleSeeds.Permissions[role])],
        DirectPermissions: null, Label: null, Username: null, LimitTo24Hours: false, AccessEndsAt: null,
        LastUsedAt: null, CreatedFromInviteId: null, SysCreatedAt: DateTime.UtcNow, Reasons: []);

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }

    /// <summary>A ledger whose sender stops before it releases a claim, or cannot reach the store to do so.</summary>
    private sealed class StoppedLedger(IExternalNotificationLedger inner) : IExternalNotificationLedger
    {
        public bool ReleaseFails { get; init; }

        public Task<ExternalNotificationClaim> ClaimAsync(
            ExternalNotificationSender sender, Guid tenantId, string key, IReadOnlyList<Guid> recipients,
            IReadOnlySet<Guid> mutedBy, int? dailyLimit, DateTime now, CancellationToken ct) =>
            inner.ClaimAsync(sender, tenantId, key, recipients, mutedBy, dailyLimit, now, ct);

        public Task<bool> RenewAsync(Guid entryId, DateTime now, CancellationToken ct) => inner.RenewAsync(entryId, now, ct);

        public Task<bool> RecordNotificationAsync(Guid entryId, Guid notificationId, CancellationToken ct) =>
            inner.RecordNotificationAsync(entryId, notificationId, ct);

        public Task ReleaseAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
            ReleaseFails ? throw new TimeoutException("the store is gone") : Task.CompletedTask;

        public Task<IReadOnlyList<ExternalNotificationEntry>> ListAsync(
            ExternalNotificationSender sender, Guid tenantId, string key, CancellationToken ct) =>
            inner.ListAsync(sender, tenantId, key, ct);

        public Task<bool> MarkWithdrawnAsync(Guid entryId, DateTime now, CancellationToken ct) =>
            inner.MarkWithdrawnAsync(entryId, now, ct);
    }

    /// <summary>The request with <c>with</c> expressions, for a test that varies one field.</summary>
    private sealed record TestRequest
    {
        public string Key { get; init; } = "";
        public ExternalNotificationAudience? Audience { get; init; }
        public LocalizedText Title { get; init; } = "";
        public LocalizedText Body { get; init; } = "";
        public ExternalNotificationLink? Link { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public ExternalNotificationUrgency? Urgency { get; init; }

        public static implicit operator ExternalNotificationRequest(TestRequest r) => new()
        {
            Key = r.Key,
            Audience = r.Audience,
            Title = r.Title,
            Body = r.Body,
            Link = r.Link,
            ExpiresAt = r.ExpiresAt,
            Urgency = r.Urgency,
        };
    }
}
