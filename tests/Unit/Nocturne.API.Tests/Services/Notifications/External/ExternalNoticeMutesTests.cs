using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Notifications.External;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Services.Notifications.External;

[Trait("Category", "Unit")]
public class ExternalNoticeMutesTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Viewer = Guid.CreateVersion7();
    private static readonly Guid OtherViewer = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IExternalNoticeMuteRepository> _mutes = new();
    private readonly List<OAuthGrantRecord> _grants = [];
    private readonly OperatorConfiguration _operator = new() { Name = "Example Hosting" };

    private ExternalNoticeMutes Mutes()
    {
        _mutes.Setup(m => m.GetMutedSendersAsync(Viewer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<(string, string)> { ("app", "of-owner") });
        var grants = new Mock<IOAuthGrantRepository>();
        grants.Setup(g => g.ListUnrevokedAppGrantsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_grants);
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListLivePeopleAsync(Tenant, Now, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Member(Owner, RoleSeeds.Owner), Member(Viewer, RoleSeeds.Viewer), Member(OtherViewer, RoleSeeds.Viewer)]);
        var tenant = new Mock<ITenantAccessor>();
        tenant.Setup(t => t.TenantId).Returns(Tenant);
        return new ExternalNoticeMutes(
            _mutes.Object, grants.Object, members.Object, tenant.Object, Options.Create(_operator), new FakeTimeProvider(Now));
    }

    private static TenantMemberRecord Member(Guid subjectId, string role) => new(
        Guid.NewGuid(), Tenant, subjectId, role, role, SubjectIsActive: true, IsSystemSubject: false,
        IsDemoSubject: false, SubjectKind: SubjectKind.Local, HomeServer: null, IsPlatformAdmin: false, HasConfirmedEmail: false,
        Roles: [new TenantMemberRoleRecord(Guid.NewGuid(), role, role, RoleSeeds.Permissions[role])],
        DirectPermissions: null, Label: null, Username: null, LimitTo24Hours: false, AccessEndsAt: null,
        LastUsedAt: null, CreatedFromInviteId: null, SysCreatedAt: Now, Reasons: []);

    private void Grant(string clientId, Guid granter, string scope = Scope.NotificationsSend, DateTime? expiresAt = null) =>
        _grants.Add(new OAuthGrantRecord(
            Guid.NewGuid(), Tenant, Guid.NewGuid(), new OAuthGrantClient(clientId, $"App {clientId}", null, null), default!, granter,
            CreatedBySubjectId: null, OAuthGrantTypes.App, [scope], Label: null, CreatedAt: Now, LastUsedAt: null, LastUsedIp: null,
            LastUsedUserAgent: null, RevokedAt: null, DismissedAt: null, ExpiresAt: expiresAt, ActivatedAt: null, ActivatedIp: null,
            ActivatedUserAgent: null, LimitTo24Hours: false, IsMigrated: false));

    [Fact]
    public async Task AMemberSeesTheOperatorAndOnlyTheAppsThatCanReachThem()
    {
        Grant("own", Viewer);
        Grant("own", Viewer);
        Grant("of-owner", Owner);
        Grant("of-another-member", OtherViewer);
        Grant("cannot-send", Owner, Scope.GlucoseRead);
        Grant("expired", Owner, expiresAt: Now);
        Grant("of-someone-removed", Guid.CreateVersion7());

        (await Mutes().ListAsync(Viewer, CancellationToken.None)).Should().Equal(
            new ExternalNoticeSenderSetting(ExternalNoticeSenderKind.Operator, "operator", "Example Hosting", false),
            new ExternalNoticeSenderSetting(ExternalNoticeSenderKind.App, "of-owner", "App of-owner", true),
            new ExternalNoticeSenderSetting(ExternalNoticeSenderKind.App, "own", "App own", false));
    }

    [Fact]
    public async Task AnOperatorWithNoNameCannotSendAndIsNotListed()
    {
        _operator.Name = " ";

        (await Mutes().ListAsync(Viewer, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task ASenderThatCannotReachTheMemberIsNotMutedButAnyMuteCanEnd()
    {
        Grant("of-another-member", OtherViewer);
        var mutes = Mutes();

        (await mutes.SetMutedAsync(Viewer, ExternalNoticeSenderKind.App, "of-another-member", true, CancellationToken.None)).Should().BeFalse();
        _mutes.Verify(m => m.SetMutedAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        (await mutes.SetMutedAsync(Viewer, ExternalNoticeSenderKind.App, "of-owner", false, CancellationToken.None)).Should().BeTrue();
        (await mutes.SetMutedAsync(Viewer, ExternalNoticeSenderKind.Operator, "operator", true, CancellationToken.None)).Should().BeTrue();
        _mutes.Verify(m => m.SetMutedAsync(Viewer, "app", "of-owner", false, It.IsAny<CancellationToken>()), Times.Once);
        _mutes.Verify(m => m.SetMutedAsync(Viewer, "operator", "operator", true, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A mute stored under another name than the send looks up would hold nothing back.</summary>
    [Fact]
    public void TheKindIsStoredUnderTheNameTheSendLooksUp()
    {
        EnumWireNames<ExternalNoticeSenderKind>.Of(ExternalNoticeSenderKind.Operator)
            .Should().Be(ExternalNotificationSender.Operator("n", []).KindName);
        EnumWireNames<ExternalNoticeSenderKind>.Of(ExternalNoticeSenderKind.App)
            .Should().Be(ExternalNotificationSender.App("c", "n", null, []).KindName);
    }
}
