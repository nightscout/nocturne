using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Helpers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Auth;

public sealed class ShareLinkServiceTests : IDisposable
{
    private static readonly Guid TenantId = TestDatabaseSeeder.TenantId;

    private readonly NocturneDbContext _db;
    private readonly ShareLinkService _service;
    private readonly string _dbName;
    private readonly Guid _ownerSubjectId = Guid.CreateVersion7();

    /// <summary>
    /// The real AES-GCM service over a fixed instance key, so the reveal tests exercise an actual
    /// round trip rather than a mock that would pass whatever it was handed.
    /// </summary>
    private static ISecretEncryptionService Encryption(string? instanceKey = "test-instance-key") =>
        new SecretEncryptionService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [ServiceNames.ConfigKeys.InstanceKey] = instanceKey,
                })
                .Build(),
            NullLogger<SecretEncryptionService>.Instance);

    public ShareLinkServiceTests()
    {
        var dbName = $"sharelink_{Guid.NewGuid()}";
        _dbName = dbName;
        _db = TestDbContextFactory.CreateInMemoryContext(dbName);
        TestDatabaseSeeder.Seed(_db);
        _db.ActingAs(new TestAuditActor { SubjectId = _ownerSubjectId });

        // The seeder grants the Public subject the Clinician role; keep a Viewer role available too
        // so the legacy role-based link scenario can be exercised.
        _db.TenantRoles.Add(new TenantRoleEntity
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Name = "Viewer",
            Slug = RoleSeeds.Viewer,
            Permissions = RoleSeeds.Permissions[RoleSeeds.Viewer],
            IsSystem = true,
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        _db.SaveChanges();

        _service = CreateService(_db, Encryption());
    }

    /// <summary>A service over <paramref name="db"/> with the given encryption available to it.</summary>
    private ShareLinkService CreateService(
        NocturneDbContext db, ISecretEncryptionService secrets, ILogger<ShareLinkService>? logger = null)
    {
        var factory = new Mock<IDbContextFactory<NocturneDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => TestDbContextFactory.CreateInMemoryContext(_dbName));

        return new ShareLinkService(
            db.AsFactory(),
            new TenantRepository(db.AsFactory()),
            new TenantMembershipRepository(db.AsFactory(), AccountLinkRoutes.Off),
            new ShareTokenGenerator(),
            new ShareTokenCacheService(
                new MemoryCache(new MemoryCacheOptions()), new TenantRepository(factory.Object.AsNocturneFactory()), NullLogger<ShareTokenCacheService>.Instance),
            new PublicAccessCacheService(
                new MemoryCache(new MemoryCacheOptions()), new TenantMembershipRepository(factory.Object.AsNocturneFactory(), AccountLinkRoutes.Off), NullLogger<PublicAccessCacheService>.Instance),
            secrets,
            logger ?? NullLogger<ShareLinkService>.Instance,
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.run:8443" }), AccountLinkRoutes.Off);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Loads the Public subject's membership with its role assignments.</summary>
    private Task<TenantMemberEntity> GetPublicMemberAsync() =>
        _db.TenantMembers.AsNoTracking().Include(m => m.MemberRoles)
            .Where(m => m.TenantId == TenantId).OfPublicSubject().FirstAsync();

    /// <summary>Strips the seeded role/scope grant so the Public subject mirrors a fresh tenant.</summary>
    private async Task ResetPublicMemberAccessAsync()
    {
        var member = await _db.TenantMembers.Include(m => m.MemberRoles)
            .Where(m => m.TenantId == TenantId).OfPublicSubject().FirstAsync();
        _db.TenantMemberRoles.RemoveRange(member.MemberRoles);
        member.MemberRoles.Clear();
        member.DirectPermissions = null;
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task Rotate_enables_sharing_and_returns_a_url()
    {
        var dto = await _service.RotateAsync(TenantId);

        dto.Enabled.Should().BeTrue();
        dto.Url.Should().MatchRegex(@"^https://[0-9a-z]+\.share\.nocturne\.run:8443$");

        // The URL carries the token; the column carries only its digest.
        var token = new Uri(dto.Url!).Host.Split('.')[0];
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId);
        tenant.ShareToken.Should().Be(CredentialHash.ShareToken(token))
            .And.NotBe(token);
    }

    [Fact]
    public async Task Get_reports_the_link_as_enabled_without_revealing_the_url()
    {
        await _service.RotateAsync(TenantId);

        var dto = await _service.GetAsync(TenantId);

        dto.Enabled.Should().BeTrue();
        dto.Url.Should().BeNull("the secret travels only when the owner asks for it");
        dto.RedactedUrl.Should().Be("https://••••••••••••••••.share.nocturne.run:8443");
        dto.CanReveal.Should().BeTrue();
    }

    [Fact]
    public async Task Rotate_keeps_a_copy_the_owner_can_be_shown_again()
    {
        var url = (await _service.RotateAsync(TenantId)).Url;
        var token = new Uri(url!).Host.Split('.')[0];

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId);
        tenant.ShareTokenEncrypted.Should().NotBeNull().And.NotBe(token,
            "the column holds ciphertext, not the token");
        Encryption().Decrypt(tenant.ShareTokenEncrypted!).Should().Be(token);
    }

    [Fact]
    public async Task Reveal_returns_the_live_url_rather_than_a_new_one()
    {
        var minted = (await _service.RotateAsync(TenantId)).Url;

        var dto = await _service.RevealAsync(TenantId);

        dto.Url.Should().Be(minted, "revealing must not invalidate the link people already hold");
        dto.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Reveal_reports_a_link_it_cannot_reproduce_without_breaking_it()
    {
        await _service.RotateAsync(TenantId);

        // What a link minted before the recoverable copy existed looks like.
        _db.ChangeTracker.Clear();
        var stored = await _db.Tenants.FirstAsync(t => t.Id == TenantId);
        stored.ShareTokenEncrypted = null;
        await _db.SaveChangesAsync();

        var dto = await _service.RevealAsync(TenantId);

        dto.Url.Should().BeNull();
        dto.CanReveal.Should().BeFalse();
        dto.Enabled.Should().BeTrue("the link still resolves; only showing it is impossible");
        dto.RedactedUrl.Should().NotBeNull("the owner should still see that a link exists");
    }

    [Fact]
    public async Task Reveal_survives_a_stored_copy_that_no_longer_decrypts()
    {
        await _service.RotateAsync(TenantId);

        // What a changed instance key leaves behind.
        _db.ChangeTracker.Clear();
        var stored = await _db.Tenants.FirstAsync(t => t.Id == TenantId);
        stored.ShareTokenEncrypted = Convert.ToBase64String(new byte[48]);
        await _db.SaveChangesAsync();

        var dto = await _service.RevealAsync(TenantId);

        dto.Url.Should().BeNull();
        dto.CanReveal.Should().BeFalse("only the attempt can tell this case from a healthy one");
        dto.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Reveal_warns_once_for_a_stored_copy_that_no_longer_decrypts()
    {
        var logger = new Mock<ILogger<ShareLinkService>>();
        var service = CreateService(_db, Encryption(), logger.Object);
        await service.RotateAsync(TenantId);
        _db.ChangeTracker.Clear();
        var stored = await _db.Tenants.FirstAsync(t => t.Id == TenantId);
        stored.ShareTokenEncrypted = Convert.ToBase64String(new byte[48]);
        await _db.SaveChangesAsync();

        await service.RevealAsync(TenantId);

        logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("Stored share token did not decrypt")),
            null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Theory]
    [InlineData(typeof(SecretEncryptionNotConfiguredException))]
    [InlineData(typeof(System.Security.Cryptography.CryptographicException))]
    public async Task Rotate_still_mints_a_link_and_warns_when_the_copy_cannot_be_encrypted(Type failure)
    {
        var secrets = new Mock<ISecretEncryptionService>();
        secrets.SetupGet(s => s.IsConfigured).Returns(true);
        secrets.Setup(s => s.Encrypt(It.IsAny<string>())).Throws((Exception)Activator.CreateInstance(failure)!);
        var logger = new Mock<ILogger<ShareLinkService>>();
        var service = CreateService(_db, secrets.Object, logger.Object);

        var dto = await service.RotateAsync(TenantId);

        dto.Url.Should().NotBeNull();
        (await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId)).ShareTokenEncrypted.Should().BeNull();
        logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("Could not keep a recoverable copy")),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task Get_cannot_tell_a_stale_ciphertext_from_a_good_one()
    {
        await _service.RotateAsync(TenantId);
        _db.ChangeTracker.Clear();
        var stored = await _db.Tenants.FirstAsync(t => t.Id == TenantId);
        stored.ShareTokenEncrypted = Convert.ToBase64String(new byte[48]);
        await _db.SaveChangesAsync();

        // Pins the asymmetry the card is built around: the plain read sees a ciphertext and says
        // so, and only the reveal that tries to use it can correct that.
        (await _service.GetAsync(TenantId)).CanReveal.Should().BeTrue();
        (await _service.RevealAsync(TenantId)).CanReveal.Should().BeFalse();
    }

    [Fact]
    public async Task Rotate_still_mints_a_link_on_an_instance_with_no_key()
    {
        var service = CreateService(_db, Encryption(instanceKey: null));

        var dto = await service.RotateAsync(TenantId);

        dto.Url.Should().NotBeNull("a missing key must not stop someone sharing");
        dto.CanReveal.Should().BeFalse();

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId);
        tenant.ShareToken.Should().NotBeNull();
        tenant.ShareTokenEncrypted.Should().BeNull();
    }

    [Fact]
    public async Task Rotate_seeds_default_scopes_as_direct_permissions_on_first_enable()
    {
        await ResetPublicMemberAccessAsync();

        var dto = await _service.RotateAsync(TenantId);

        dto.Scopes.Should().BeEquivalentTo(Scope.DefaultPublicShareScopes);

        var member = await GetPublicMemberAsync();
        member.DirectPermissions.Should().BeEquivalentTo(Scope.DefaultPublicShareScopes);
        member.MemberRoles.Should().BeEmpty("rotation seeds direct permissions rather than a role");
    }

    /// <summary>The audit rows written against the Public subject, as event and the details' item.</summary>
    private async Task<List<(string Event, string Details)>> PublicAuditAsync()
    {
        var subjectId = (await GetPublicMemberAsync()).SubjectId;
        var rows = await _db.AuthAuditLog.AsNoTracking().Where(a => a.TargetSubjectId == subjectId).OrderBy(a => a.Id).ToListAsync();
        rows.Should().OnlyContain(a => a.ActorSubjectId == _ownerSubjectId && a.TenantId == TenantId && a.Success);
        return [.. rows.Select(a => (a.EventType, a.DetailsJson!))];
    }

    private static (string Event, string Details) Row(string eventType, string key, string item) =>
        (eventType, $$"""{"{{key}}":"{{item}}","kind":"tenant"}""");

    [Fact]
    public async Task Rotate_audits_the_default_scopes_and_the_clamp_it_seeds_on_first_enable()
    {
        await ResetPublicMemberAccessAsync();
        var publicMember = await _db.TenantMembers.OfPublicSubject().FirstAsync();
        publicMember.LimitTo24Hours = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await _service.RotateAsync(TenantId);

        var expected = Scope.DefaultPublicShareScopes
            .Select(p => Row(AuthAuditEventType.RoleAssigned, "permission", p))
            .Append(Row(AuthAuditEventType.HistoryLimitChanged, "history_limit", "24_hours"));
        (await PublicAuditAsync()).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Rotate_again_audits_nothing_because_the_access_is_kept()
    {
        await ResetPublicMemberAccessAsync();
        await _service.RotateAsync(TenantId);
        var after = await PublicAuditAsync();

        await _service.RotateAsync(TenantId);

        (await PublicAuditAsync()).Should().BeEquivalentTo(after);
    }

    [Fact]
    public async Task Disable_audits_each_role_and_permission_it_removes()
    {
        await _service.SetScopesAsync(TenantId, [Scope.GlucoseRead]);
        await _service.RotateAsync(TenantId);
        var before = (await PublicAuditAsync()).Count;

        await _service.DisableAsync(TenantId);

        (await PublicAuditAsync()).Skip(before).Should().Equal(
            Row(AuthAuditEventType.RoleRemoved, "permission", Scope.GlucoseRead));
    }

    [Fact]
    public async Task SetFullHistory_audits_each_change_of_the_clamp_and_nothing_when_it_does_not_move()
    {
        await _service.RotateAsync(TenantId);
        var before = (await PublicAuditAsync()).Count;

        await _service.SetFullHistoryAsync(TenantId, fullHistory: true);
        await _service.SetFullHistoryAsync(TenantId, fullHistory: true);
        await _service.SetFullHistoryAsync(TenantId, fullHistory: false);

        (await PublicAuditAsync()).Skip(before).Should().Equal(
            Row(AuthAuditEventType.HistoryLimitChanged, "history_limit", "full"),
            Row(AuthAuditEventType.HistoryLimitChanged, "history_limit", "24_hours"));
    }

    [Fact]
    public async Task SetScopes_audits_the_role_it_drops_and_the_permissions_it_swaps()
    {
        var clinician = await _db.TenantRoles.AsNoTracking().SingleAsync(r => r.Slug == RoleSeeds.Clinician);
        await ResetPublicMemberAccessAsync();
        var publicMemberId = (await GetPublicMemberAsync()).Id;
        var member = await _db.TenantMembers.SingleAsync(m => m.Id == publicMemberId);
        member.DirectPermissions = [Scope.GlucoseRead];
        _db.TenantMemberRoles.Add(new TenantMemberRoleEntity
        {
            Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = clinician.Id,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await _service.SetScopesAsync(TenantId, [Scope.TreatmentsRead]);

        (await PublicAuditAsync()).Should().BeEquivalentTo([
            Row(AuthAuditEventType.RoleRemoved, "role", RoleSeeds.Clinician),
            Row(AuthAuditEventType.RoleRemoved, "permission", Scope.GlucoseRead),
            Row(AuthAuditEventType.RoleAssigned, "permission", Scope.TreatmentsRead)]);
    }

    [Fact]
    public async Task Rotate_changes_the_token_each_time()
    {
        var first = (await _service.RotateAsync(TenantId)).Url;
        var second = (await _service.RotateAsync(TenantId)).Url;

        second.Should().NotBe(first);
    }

    [Fact]
    public async Task Every_answer_names_the_link_by_when_it_was_made_and_a_new_link_was_made_later()
    {
        var made = (await _service.RotateAsync(TenantId)).LinkCreatedAt;

        made.Should().NotBeNull();
        (await _service.GetAsync(TenantId)).LinkCreatedAt.Should().Be(made);
        (await _service.RevealAsync(TenantId)).LinkCreatedAt.Should().Be(made);
        (await _service.SetFullHistoryAsync(TenantId, fullHistory: true)).LinkCreatedAt.Should().Be(made);

        await Task.Delay(TimeSpan.FromMilliseconds(5));
        (await _service.RotateAsync(TenantId)).LinkCreatedAt.Should().BeAfter(made!.Value);
        (await _service.DisableAsync(TenantId)).LinkCreatedAt.Should().BeNull();
    }

    [Fact]
    public async Task Disable_clears_the_token_roles_and_scopes()
    {
        await _service.RotateAsync(TenantId);

        var dto = await _service.DisableAsync(TenantId);

        dto.Enabled.Should().BeFalse();
        dto.Url.Should().BeNull();
        dto.Scopes.Should().BeEmpty();

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId);
        tenant.ShareToken.Should().BeNull();
        tenant.ShareTokenEncrypted.Should().BeNull("a turned-off link leaves nothing to decrypt");

        var member = await GetPublicMemberAsync();
        member.MemberRoles.Should().BeEmpty();
        (member.DirectPermissions ?? []).Should().BeEmpty();
    }

    [Fact]
    public async Task SetFullHistory_toggles_the_24_hour_limit()
    {
        await _service.RotateAsync(TenantId); // defaults to 24h

        (await _service.SetFullHistoryAsync(TenantId, fullHistory: true)).FullHistory.Should().BeTrue();
        (await _service.SetFullHistoryAsync(TenantId, fullHistory: false)).FullHistory.Should().BeFalse();
    }

    [Fact]
    public async Task A_link_with_full_history_reads_as_24_hours_once_off_and_starts_there_when_on_again()
    {
        await _service.RotateAsync(TenantId);
        await _service.SetScopesAsync(TenantId, [Scope.GlucoseRead, Scope.TreatmentsRead]);
        await _service.SetFullHistoryAsync(TenantId, fullHistory: true);

        var off = await _service.DisableAsync(TenantId);
        var read = await _service.GetAsync(TenantId);
        var on = await _service.RotateAsync(TenantId);

        off.FullHistory.Should().BeFalse();
        read.FullHistory.Should().BeFalse();
        on.FullHistory.Should().Be(read.FullHistory);
        on.Scopes.Should().BeEquivalentTo(read.NewLinkScopes);
        (await GetPublicMemberAsync()).LimitTo24Hours.Should().BeTrue();
    }

    /// <summary>The seeded Public subject holds the Clinician role, which reads more than a new link shares.</summary>
    [Fact]
    public async Task A_new_link_shares_the_default_categories_alone_when_the_public_member_held_a_role()
    {
        var read = await _service.GetAsync(TenantId);

        var on = await _service.RotateAsync(TenantId);

        on.Scopes.Should().BeEquivalentTo(read.NewLinkScopes);
        (await GetPublicMemberAsync()).MemberRoles.Should().BeEmpty();
    }

    [Fact]
    public async Task Full_history_chosen_while_the_link_is_off_does_not_reach_the_next_link()
    {
        await _service.RotateAsync(TenantId);
        await _service.DisableAsync(TenantId);

        (await _service.SetFullHistoryAsync(TenantId, fullHistory: true)).FullHistory.Should().BeFalse();

        (await _service.RotateAsync(TenantId)).FullHistory.Should().BeFalse();
        (await GetPublicMemberAsync()).LimitTo24Hours.Should().BeTrue();
    }

    [Fact]
    public async Task Get_reflects_disabled_state_by_default()
    {
        var dto = await _service.GetAsync(TenantId);

        dto.Enabled.Should().BeFalse();
        dto.Url.Should().BeNull();
    }

    [Fact]
    public async Task Get_reports_role_derived_scopes_for_the_public_member()
    {
        // The seeder grants the Public subject the Clinician role; its read atoms must surface as
        // the current public scopes so legacy (role-based) links keep working.
        var dto = await _service.GetAsync(TenantId);

        dto.Scopes.Should().Contain([
            Scope.GlucoseRead,
            Scope.TreatmentsRead,
        ]);
        dto.Scopes.Should().OnlyContain(s => Scope.PublicShareScopes.Contains(s));
    }

    [Fact]
    public async Task Rerotate_preserves_the_full_history_choice()
    {
        await _service.RotateAsync(TenantId);
        await _service.SetFullHistoryAsync(TenantId, fullHistory: true);

        var dto = await _service.RotateAsync(TenantId);

        dto.FullHistory.Should().BeTrue("re-rotation must not reset the owner's full-history choice");
    }

    [Fact]
    public async Task Rerotate_preserves_the_chosen_scopes()
    {
        await ResetPublicMemberAccessAsync();
        await _service.RotateAsync(TenantId);
        await _service.SetScopesAsync(TenantId, [Scope.GlucoseRead]);

        var dto = await _service.RotateAsync(TenantId);

        dto.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    /// <summary>Gives the Public subject a role holding <paramref name="permission"/>, beside what the link shares.</summary>
    private async Task GivePublicMemberARoleAsync(string permission)
    {
        var member = await GetPublicMemberAsync();
        var role = new TenantRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Name = "Made for the link",
            Slug = "made-for-the-link",
            Permissions = [permission],
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        };
        _db.TenantRoles.Add(role);
        _db.TenantMemberRoles.Add(new TenantMemberRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantMemberId = member.Id,
            TenantRoleId = role.Id,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Get_lists_the_read_a_write_permission_of_a_role_shares()
    {
        await _service.RotateAsync(TenantId);
        await GivePublicMemberARoleAsync(Scope.TreatmentsReadWrite);

        var dto = await _service.GetAsync(TenantId);

        dto.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
    }

    [Fact]
    public async Task Get_lists_every_category_but_alerts_for_a_full_access_role()
    {
        await _service.RotateAsync(TenantId);
        await GivePublicMemberARoleAsync(Scope.FullAccess);

        var dto = await _service.GetAsync(TenantId);

        dto.Scopes.Should().BeEquivalentTo(Scope.PublicShareScopes.Where(s => s != Scope.AlertsRead));
    }

    [Fact]
    public async Task SetScopes_replaces_direct_permissions_and_drops_role_grants()
    {
        // Start from the seeded Clinician-role link, then choose explicit scopes.
        await _service.RotateAsync(TenantId);

        var dto = await _service.SetScopesAsync(TenantId,
            [Scope.GlucoseRead, Scope.TreatmentsRead]);

        dto.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);

        var member = await GetPublicMemberAsync();
        member.MemberRoles.Should().BeEmpty("choosing scopes migrates the link onto direct permissions");
        member.DirectPermissions.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
    }

    [Theory]
    [InlineData(Scope.FoodRead, true, new[] { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.FoodRead })]
    [InlineData(Scope.TreatmentsRead, false, new[] { Scope.GlucoseRead })]
    [InlineData(Scope.TreatmentsRead, true, new[] { Scope.GlucoseRead, Scope.TreatmentsRead })]
    [InlineData(Scope.FoodRead, false, new[] { Scope.GlucoseRead, Scope.TreatmentsRead })]
    public async Task SwitchScope_changes_that_category_alone(string scope, bool shared, string[] expected)
    {
        await _service.RotateAsync(TenantId);
        await _service.SetScopesAsync(TenantId, [Scope.GlucoseRead, Scope.TreatmentsRead]);

        var dto = await _service.SwitchScopeAsync(TenantId, scope, shared);

        dto.Scopes.Should().BeEquivalentTo(expected);
        (await GetPublicMemberAsync()).DirectPermissions.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task SwitchScope_keeps_the_other_categories_a_role_gave_and_drops_the_role()
    {
        await _service.RotateAsync(TenantId);
        await GivePublicMemberARoleAsync(Scope.TreatmentsReadWrite);

        var dto = await _service.SwitchScopeAsync(TenantId, Scope.GlucoseRead, shared: false);

        dto.Scopes.Should().BeEquivalentTo([Scope.TreatmentsRead]);
        var member = await GetPublicMemberAsync();
        member.MemberRoles.Should().BeEmpty();
        member.DirectPermissions.Should().BeEquivalentTo([Scope.TreatmentsRead]);
    }

    [Fact]
    public async Task SwitchScope_shares_alerts_only_once_that_category_is_switched_on()
    {
        await _service.RotateAsync(TenantId);
        await GivePublicMemberARoleAsync(Scope.FullAccess);

        await _service.SwitchScopeAsync(TenantId, Scope.FoodRead, shared: false);

        var member = await GetPublicMemberAsync();
        member.MemberRoles.Should().BeEmpty();
        member.DirectPermissions.Should().BeEquivalentTo(
            Scope.PublicShareScopes.Except([Scope.AlertsRead, Scope.FoodRead]));

        var dto = await _service.SwitchScopeAsync(TenantId, Scope.AlertsRead, shared: true);

        dto.Scopes.Should().BeEquivalentTo(Scope.PublicShareScopes.Except([Scope.FoodRead]));
    }

    [Theory]
    [InlineData(Scope.GlucoseReadWrite, true)]
    [InlineData(Scope.MembersManage, true)]
    [InlineData(Scope.MembersManage, false)]
    public async Task SwitchScope_rejects_a_scope_outside_the_public_allow_list(string scope, bool shared)
    {
        await _service.RotateAsync(TenantId);

        await FluentActions.Awaiting(() => _service.SwitchScopeAsync(TenantId, scope, shared))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SetScopes_allows_an_empty_list_while_the_link_stays_live()
    {
        await _service.RotateAsync(TenantId);

        var dto = await _service.SetScopesAsync(TenantId, []);

        dto.Enabled.Should().BeTrue("the link is live via its token, independent of shared scopes");
        dto.Scopes.Should().BeEmpty();

        var member = await GetPublicMemberAsync();
        (member.DirectPermissions ?? []).Should().BeEmpty();
        member.MemberRoles.Should().BeEmpty();
    }

    [Fact]
    public async Task SetScopes_rejects_scopes_outside_the_public_allow_list()
    {
        await _service.RotateAsync(TenantId);

        var setReadWrite = async () => await _service.SetScopesAsync(TenantId, [Scope.GlucoseReadWrite]);
        var setAdmin = async () => await _service.SetScopesAsync(TenantId, [Scope.MembersManage]);

        await setReadWrite.Should().ThrowAsync<ArgumentException>();
        await setAdmin.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Disable_without_a_public_member_still_clears_the_token()
    {
        await _service.RotateAsync(TenantId);

        // The first enable deleted the seeded role row through another context.
        _db.ChangeTracker.Clear();
        // Remove the Public membership entirely, then disable.
        var publicMember = await _db.TenantMembers.Include(m => m.MemberRoles)
            .Where(m => m.TenantId == TenantId).OfPublicSubject().FirstAsync();
        _db.TenantMemberRoles.RemoveRange(publicMember.MemberRoles);
        _db.TenantMembers.Remove(publicMember);
        await _db.SaveChangesAsync();

        var dto = await _service.DisableAsync(TenantId); // must not throw

        dto.Enabled.Should().BeFalse();
        (await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == TenantId)).ShareToken.Should().BeNull();
    }

    /// <summary>Stores display preferences against the seeded owner subject.</summary>
    private async Task GiveTheOwnerPreferencesAsync(UserDisplayPreferences preferences)
    {
        var owner = await _db.Subjects.FirstAsync(s => s.Id == TestDatabaseSeeder.TestSubjectId);
        owner.Preferences = preferences.Serialize();
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Adds a second owner of the tenant, joining <paramref name="joinedAfter"/> the seeded one.
    /// </summary>
    private Task AddOwnerAsync(
        UserDisplayPreferences preferences,
        DateTime joinedAfter,
        bool isSystemSubject = false,
        bool isActiveSubject = true) =>
        TestDatabaseSeeder.SeedMemberAsync(
            _db, TenantId,
            isActive: isActiveSubject,
            isSystemSubject: isSystemSubject,
            joinedAt: joinedAfter,
            preferences: preferences.Serialize());

    /// <summary>Backdates the seeded owner's membership so later arrivals sort after it.</summary>
    private async Task<DateTime> BackdateTheSeededOwnerAsync()
    {
        var joined = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var member = await _db.TenantMembers
            .FirstAsync(m => m.SubjectId == TestDatabaseSeeder.TestSubjectId);
        member.SysCreatedAt = joined;
        await _db.SaveChangesAsync();
        return joined;
    }

    [Fact]
    public async Task TenantAppearance_is_the_owners_presentation_settings()
    {
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences
        {
            GlucoseUnits = "mmol",
            TimeFormat = "24",
            RegionFormat = "en-GB",
            ColorTheme = "trio",
            Chart = new ChartPreferences { LineColorMode = "threshold", Lookback = 6 },
            Prediction = new PredictionPreferences { Enabled = true, Minutes = 45 },
        });

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol");
        appearance.TimeFormat.Should().Be("24");
        appearance.RegionFormat.Should().Be("en-GB");
        appearance.ColorTheme.Should().Be("trio");
        appearance.Chart!.LineColorMode.Should().Be("threshold");
        appearance.Chart.Lookback.Should().Be(6);
        appearance.Prediction!.Minutes.Should().Be(45);
    }

    [Fact]
    public async Task TenantAppearance_withholds_what_the_owner_does_rather_than_how_it_looks()
    {
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences
        {
            GlucoseUnits = "mmol",
            DashboardTopWidgets = [WidgetId.Tdd, WidgetId.Meals],
            DashboardRail = new DashboardRailPreference { Order = [RailItemId.Trackers, RailItemId.Reservoir] },
            NightModeSchedule = true,
        });

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol");
        appearance.DashboardTopWidgets.Should().BeNull(
            "the widgets an owner pins describe what they track, not how it looks");
        appearance.DashboardRail.Should().BeNull(
            "the status pills an owner picks describe what they track, not how it looks");
        appearance.NightModeSchedule.Should().BeNull(
            "it tells a stranger holding the link roughly when the owner sleeps");
    }

    [Fact]
    public async Task TenantAppearance_is_empty_when_the_tenant_has_no_owner_left()
    {
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mmol" });

        var owner = await _db.TenantMembers.FirstAsync(m => m.SubjectId == TestDatabaseSeeder.TestSubjectId);
        _db.TenantMembers.Remove(owner);
        await _db.SaveChangesAsync();

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().BeNull("a removed member no longer speaks for the tenant");
    }

    [Fact]
    public async Task TenantAppearance_ignores_another_tenants_owner()
    {
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mmol" });

        var appearance = await _service.GetTenantAppearanceAsync(Guid.NewGuid());

        appearance.GlucoseUnits.Should().BeNull();
    }

    [Fact]
    public async Task TenantAppearance_settles_on_the_longest_standing_of_several_owners()
    {
        var seededJoined = await BackdateTheSeededOwnerAsync();
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mmol" });
        await AddOwnerAsync(
            new UserDisplayPreferences { GlucoseUnits = "mg/dl" }, seededJoined.AddYears(1));

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol", "a later co-owner does not restyle the link");
    }

    [Fact]
    public async Task TenantAppearance_follows_join_time_rather_than_the_order_owners_were_written()
    {
        var seededJoined = await BackdateTheSeededOwnerAsync();
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mg/dl" });
        await AddOwnerAsync(
            new UserDisplayPreferences { GlucoseUnits = "mmol" }, seededJoined.AddYears(-1));

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol", "the co-owner written second joined first");
    }

    [Fact]
    public async Task TenantAppearance_ignores_a_system_subject_holding_the_owner_role()
    {
        var seededJoined = await BackdateTheSeededOwnerAsync();
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mmol" });
        await AddOwnerAsync(
            new UserDisplayPreferences { GlucoseUnits = "mg/dl" },
            seededJoined.AddYears(-1),
            isSystemSubject: true);

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol", "no person is behind a system subject");
    }

    [Fact]
    public async Task TenantAppearance_ignores_an_owner_whose_subject_is_deactivated()
    {
        var seededJoined = await BackdateTheSeededOwnerAsync();
        await GiveTheOwnerPreferencesAsync(new UserDisplayPreferences { GlucoseUnits = "mmol" });
        await AddOwnerAsync(
            new UserDisplayPreferences { GlucoseUnits = "mg/dl" },
            seededJoined.AddYears(-1),
            isActiveSubject: false);

        var appearance = await _service.GetTenantAppearanceAsync(TenantId);

        appearance.GlucoseUnits.Should().Be("mmol", "a deactivated subject cannot sign in either");
    }

    [Fact]
    public async Task An_invalid_scope_is_quoted_to_one_short_line()
    {
        var scope = new string('s', 30) + "\n" + new string('t', 470);

        var refused = await FluentActions.Awaiting(() => _service.SetScopesAsync(TenantId, [scope])).Should().ThrowAsync<ArgumentException>();

        refused.Which.Message.Should().StartWith($"Invalid public share scopes: {LogText.Quote(scope)}");
        LogText.Quote(scope).Should().HaveLength(LogText.MaxQuotedLength);
        refused.Which.Message.Should().NotContain("\n");
    }
}
