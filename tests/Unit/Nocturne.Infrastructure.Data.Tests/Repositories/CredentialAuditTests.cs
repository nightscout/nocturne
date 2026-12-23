using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The <c>auth_audit_log</c> rows a change to a passkey, an authenticator, a set of recovery codes or a
/// linked provider identity writes. The details are compared whole, so a row that held a label, a key, a
/// secret, a code, an external subject or an address fails.
/// </summary>
[Trait("Category", "Unit")]
public class CredentialAuditTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Issuer = "https://issuer.example";

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _holder = Guid.CreateVersion7();
    private readonly Guid _stranger = Guid.CreateVersion7();
    private readonly Guid _provider = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly TestAuditActor _caller;

    public CredentialAuditTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
        _caller = SignedIn(_holder);
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _holder, Name = "Holder" });
        db.Subjects.Add(new SubjectEntity { Id = _stranger, Name = "Stranger" });
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _provider,
            Name = "Provider",
            IssuerUrl = Issuer,
            ClientId = "nocturne",
            IsEnabled = true,
        });
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static TestAuditActor SignedIn(Guid subject) =>
        new() { SubjectId = subject, AuthType = nameof(AuthType.SessionCookie) };

    /// <summary>The contexts of a request on the tenant, made by <paramref name="caller"/>.</summary>
    private TestNocturneDbContextFactory Request(IAuditContext? caller) =>
        new(_db.CreateContext().ReadingFrom(SettableTenantAccessor.Resolved(_tenant), audit: caller));

    private PasskeyCredentialRepository Passkeys(IAuditContext? caller = null) => new(Request(caller ?? _caller));

    private TotpCredentialRepository Totp() => new(Request(_caller));

    private RecoveryCodeRepository Codes() => new(Request(_caller));

    private SubjectRepository Subjects(IAuditContext? caller = null) =>
        new(Request(caller ?? _caller), AccountLinkRoutes.Off, time: TimeProvider.System);

    private NewSubjectOidcIdentity Identity(Guid subject, string sub = "external-sub") =>
        new(subject, _provider, sub, Issuer, "holder@example.test", Now, new OidcAccountName("login", "Shown Name"));

    private static NewPasskeyCredential Passkey(Guid subject, byte[]? credentialId = null) =>
        new(subject, credentialId ?? Guid.NewGuid().ToByteArray(), [9, 9], SignCount: 0, [], "Typed label", null, Now);

    private static NewTotpCredential Authenticator(Guid subject) => new(subject, [1, 2, 3], "Typed label", Now, null, null);

    private async Task<List<AuthAuditLogEntity>> RowsAsync()
    {
        await using var db = _db.CreateContext();
        return await db.AuthAuditLog.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    private async Task ClearRowsAsync()
    {
        await using var db = _db.CreateContext();
        await db.AuthAuditLog.ExecuteDeleteAsync();
    }

    private async Task ShouldHoldOneRowAsync(string eventType, string details, Guid? tenant = null)
    {
        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = eventType,
            TargetSubjectId = (Guid?)_holder,
            ActorSubjectId = (Guid?)_holder,
            ActorCredential = (string?)null,
            TenantId = (Guid?)(tenant ?? _tenant),
            Success = true,
            ErrorMessage = (string?)null,
            DetailsJson = details,
        });
    }

    private static string NamingIdentity(Guid identity, Guid provider, string more = "") =>
        $$"""{"identityId":"{{identity}}","providerId":"{{provider}}"{{more}}}""";

    private static string Naming(string kind, Guid id) => $$"""{"credential_kind":"{{kind}}","credential":"{{id}}"}""";

    [Fact]
    public async Task APasskeyAdded_IsRecorded()
    {
        var id = await Passkeys().CreateAsync(Passkey(_holder), Ct);

        await ShouldHoldOneRowAsync("passkey_added", Naming("passkey", id));
    }

    [Fact]
    public async Task APasskeyRemovedByItsHolder_IsRecorded_AndAStrangersAttemptIsNot()
    {
        var id = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();

        (await Passkeys(SignedIn(_stranger)).RemoveAsync(id, _stranger, Ct)).Should().BeFalse();
        (await RowsAsync()).Should().BeEmpty();
        (await Passkeys().RemoveAsync(id, _holder, Ct)).Should().BeTrue();

        await ShouldHoldOneRowAsync("passkey_removed", Naming("passkey", id));
    }

    [Fact]
    public async Task AnAuthenticatorAdded_IsRecorded()
    {
        var id = await Totp().CreateAsync(Authenticator(_holder), Ct);

        await ShouldHoldOneRowAsync("authenticator_added", Naming("authenticator", id));
    }

    [Fact]
    public async Task AnAuthenticatorRemovedByItsHolder_IsRecorded_AndAStrangersAttemptIsNot()
    {
        var id = await Totp().CreateAsync(Authenticator(_holder), Ct);
        await ClearRowsAsync();

        (await Totp().RemoveAsync(id, _stranger, Ct)).Should().BeFalse();
        (await RowsAsync()).Should().BeEmpty();
        (await Totp().RemoveAsync(id, _holder, Ct)).Should().BeTrue();

        await ShouldHoldOneRowAsync("authenticator_removed", Naming("authenticator", id));
    }

    [Fact]
    public async Task RecoveryCodesMade_AreRecordedWithTheirCount_AndWhetherTheyReplacedASet()
    {
        await Codes().ReplaceAsync(_holder, ["hash-1", "hash-2"], Now, Ct);
        await ShouldHoldOneRowAsync(
            "recovery_codes_created", """{"credential_kind":"recovery_codes","count":2,"replaced":false}""");
        await ClearRowsAsync();

        await Codes().ReplaceAsync(_holder, ["hash-3"], Now, Ct);
        await ShouldHoldOneRowAsync(
            "recovery_codes_created", """{"credential_kind":"recovery_codes","count":1,"replaced":true}""");
    }

    [Fact]
    public async Task RecoveryCodesCancelled_AreRecordedOnce_WithHowManyStoppedWorking()
    {
        await Codes().ReplaceAsync(_holder, ["hash-1", "hash-2"], Now, Ct);
        await ClearRowsAsync();

        await Codes().InvalidateLiveAsync(_holder, Now, Ct);
        await Codes().InvalidateLiveAsync(_holder, Now, Ct);

        await ShouldHoldOneRowAsync("recovery_codes_cancelled", """{"credential_kind":"recovery_codes","count":2}""");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(nameof(AuthType.None))]
    public async Task ARequestWithNoCredential_NamesTheHolderAsTheActor(string? authType)
    {
        var id = await Passkeys(new TestAuditActor { AuthType = authType }).CreateAsync(Passkey(_holder), Ct);

        await ShouldHoldOneRowAsync("passkey_added", Naming("passkey", id));
    }

    [Fact]
    public async Task AnotherCaller_IsNamedBySubject_OrByTheFingerprintOfACredentialWithNone()
    {
        await Passkeys(SignedIn(_stranger)).CreateAsync(Passkey(_holder), Ct);
        await Passkeys(new TestAuditActor { AuthType = nameof(AuthType.InstanceKey), CredentialFingerprint = "abc123" })
            .CreateAsync(Passkey(_holder), Ct);

        (await RowsAsync()).Select(r => (r.TargetSubjectId, r.ActorSubjectId, r.ActorCredential)).Should().BeEquivalentTo(
            new (Guid?, Guid?, string?)[] { (_holder, _stranger, null), (_holder, null, "InstanceKey:abc123") });
    }

    [Fact]
    public async Task AWriteThatFails_LeavesNoRow()
    {
        await Passkeys().CreateAsync(Passkey(_holder, [1, 2]), Ct);
        await ClearRowsAsync();

        var duplicate = () => Passkeys().CreateAsync(Passkey(_holder, [1, 2]), Ct);

        await duplicate.Should().ThrowAsync<DbUpdateException>();
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheFirstPasskeyOfASetup_IsRecordedOnTheTenantItCompletes_AndALostClaimIsNot()
    {
        var setup = new TestNocturneDbContextFactory(_db.CreateContext(Guid.Empty).ActingAs(new TestAuditActor()));
        var owner = await new SubjectRepository(setup, AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateSetupOwnerAsync(_tenant, new NewSubject("Owner"), Ct);
        await ClearRowsAsync();
        var passkeys = new PasskeyCredentialRepository(setup);

        var first = await passkeys.CreateForSetupOwnerAsync(_tenant, Passkey(owner), Ct);
        (await passkeys.CreateForSetupOwnerAsync(_tenant, Passkey(owner), Ct)).Should().BeNull();

        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = "passkey_added",
            TargetSubjectId = (Guid?)owner,
            ActorSubjectId = (Guid?)owner,
            TenantId = (Guid?)_tenant,
            DetailsJson = Naming("passkey", first!.Value),
        });
    }

    [Fact]
    public async Task APasskeyRemovedOnTheAccountPage_IsRecordedOnTheRequestsTenant_AndARefusedRemovalIsNot()
    {
        var first = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        var last = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();

        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(first), Ct))
            .Should().Be(FactorRemovalResult.Removed);
        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(first), Ct))
            .Should().Be(FactorRemovalResult.NotFound);
        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(last), Ct))
            .Should().Be(FactorRemovalResult.LastPrimaryFactor);

        await ShouldHoldOneRowAsync("passkey_removed", Naming("passkey", first));
    }

    [Fact]
    public async Task APasskeyRemovedForAnotherTenant_IsRecordedOnThatTenant()
    {
        var otherTenant = Guid.CreateVersion7();
        var removed = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();

        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(removed), Ct, auditTenantId: otherTenant))
            .Should().Be(FactorRemovalResult.Removed);

        await ShouldHoldOneRowAsync("passkey_removed", Naming("passkey", removed), otherTenant);
    }

    [Fact]
    public async Task AnIdentityLinked_IsRecordedOnTheRequestsTenant()
    {
        var id = await Subjects().AddOidcIdentityAsync(Identity(_holder), Ct);

        await ShouldHoldOneRowAsync("oidc_identity_linked", NamingIdentity(id, _provider));
    }

    [Theory]
    [InlineData(OidcIdentityAuditMethod.Recovery, "recovery")]
    [InlineData(OidcIdentityAuditMethod.EmailMatch, "email_match")]
    public async Task AnIdentityLinkedAnotherWay_SaysHow_AndNamesTheHolderWhenTheRequestHasNoCredential(string method, string recorded)
    {
        var id = await Subjects(new TestAuditActor())
            .AddOidcIdentityAsync(Identity(_holder), Ct, new OidcLinkAudit(Method: method));

        await ShouldHoldOneRowAsync(
            "oidc_identity_linked", NamingIdentity(id, _provider, $",\"method\":\"{recorded}\""));
    }

    [Fact]
    public async Task AnIdentityLinkedAndUnlinked_IsRecordedWithTheAddressAndAgentOfTheRequest()
    {
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();
        var caller = SignedIn(_holder);
        caller.IpAddress = "203.0.113.7";
        caller.UserAgent = "test-agent";

        var id = await Subjects(caller).AddOidcIdentityAsync(Identity(_holder), Ct);
        await Subjects(caller).TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(id), Ct);

        (await RowsAsync()).Select(r => (r.EventType, r.IpAddress, r.UserAgent)).Should().BeEquivalentTo(
            new (string, string?, string?)[]
            {
                ("oidc_identity_linked", "203.0.113.7", "test-agent"),
                ("oidc_identity_unlinked", "203.0.113.7", "test-agent"),
            });
    }

    [Fact]
    public async Task AnIdentityLinkedForAnotherTenant_IsRecordedOnThatTenant_WithItsOwnerAsTheActor()
    {
        var otherTenant = Guid.CreateVersion7();

        var id = await Subjects(SignedIn(_stranger))
            .AddOidcIdentityAsync(Identity(_holder), Ct, new OidcLinkAudit(TenantId: otherTenant));

        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = "oidc_identity_linked",
            TargetSubjectId = (Guid?)_holder,
            ActorSubjectId = (Guid?)_stranger,
            TenantId = (Guid?)otherTenant,
            DetailsJson = NamingIdentity(id, _provider),
        });
    }

    [Fact]
    public async Task TheIdentityANewSubjectIsMadeWith_IsRecorded_WithTheSubjectAsTheActor()
    {
        var made = await Subjects(new TestAuditActor()).CreateAsync(
            new NewSubject("New", OidcIdentity: new NewOidcLink(_provider, "external-sub", Issuer, "new@example.test", Now)), Ct);

        await using var db = _db.CreateContext();
        var identity = await db.SubjectOidcIdentities.AsNoTracking().SingleAsync(i => i.SubjectId == made);
        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = "oidc_identity_linked",
            TargetSubjectId = (Guid?)made,
            ActorSubjectId = (Guid?)made,
            TenantId = (Guid?)_tenant,
            DetailsJson = NamingIdentity(identity.Id, _provider),
        });
    }

    [Fact]
    public async Task TheIdentityThatCompletesASetup_IsRecordedOnItsTenant_AndALostClaimIsNot()
    {
        var setup = new SubjectRepository(
            new TestNocturneDbContextFactory(_db.CreateContext(Guid.Empty).ActingAs(new TestAuditActor())),
            AccountLinkRoutes.Off, time: TimeProvider.System);
        var owner = await setup.CreateSetupOwnerAsync(_tenant, new NewSubject("Owner"), Ct);

        var first = await setup.AddSetupOwnerOidcIdentityAsync(_tenant, Identity(owner), Ct);
        (await setup.AddSetupOwnerOidcIdentityAsync(_tenant, Identity(owner, "other-sub"), Ct)).Should().BeNull();

        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = "oidc_identity_linked",
            TargetSubjectId = (Guid?)owner,
            ActorSubjectId = (Guid?)owner,
            TenantId = (Guid?)_tenant,
            DetailsJson = NamingIdentity(first!.Value, _provider),
        });
    }

    [Fact]
    public async Task ARelayIdentityThatReplacesOneOfAnEarlierClientId_IsRecordedAsTheRemovalAndTheLink()
    {
        var relay = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = relay,
                Name = "Relay",
                IssuerUrl = "https://relay.example",
                ClientId = "first",
                IsEnabled = true,
                ProviderType = OidcProvider.NocturneRelayType,
            });
            await db.SaveChangesAsync();
        }

        var old = await Subjects().AddOidcIdentityAsync(Identity(_holder, "pairwise-1") with { ProviderId = relay }, Ct);
        await using (var db = _db.CreateContext())
        {
            (await db.OidcProviders.SingleAsync(p => p.Id == relay)).ClientId = "second";
            await db.SaveChangesAsync();
        }
        await ClearRowsAsync();

        var linked = await Subjects().AddOidcIdentityAsync(Identity(_holder, "pairwise-2") with { ProviderId = relay }, Ct);

        (await RowsAsync()).Select(r => (r.EventType, r.TargetSubjectId, r.DetailsJson)).Should().BeEquivalentTo(
            new (string, Guid?, string?)[]
            {
                ("oidc_identity_unlinked", _holder, NamingIdentity(old, relay, ",\"method\":\"relay_replaced\"")),
                ("oidc_identity_linked", _holder, NamingIdentity(linked, relay)),
            });
    }

    [Fact]
    public async Task AnIdentityUnlinkedOnTheAccountPage_IsRecordedOnce_AndARefusedRemovalIsNot()
    {
        var first = await Subjects().AddOidcIdentityAsync(Identity(_holder, "sub-1"), Ct);
        var last = await Subjects().AddOidcIdentityAsync(Identity(_holder, "sub-2"), Ct);
        await ClearRowsAsync();

        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(first), Ct))
            .Should().Be(FactorRemovalResult.Removed);
        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(first), Ct))
            .Should().Be(FactorRemovalResult.NotFound);
        (await Subjects().TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(last), Ct))
            .Should().Be(FactorRemovalResult.LastPrimaryFactor);

        await ShouldHoldOneRowAsync("oidc_identity_unlinked", NamingIdentity(first, _provider));
    }

    [Fact]
    public async Task AnIdentityUnlinkedForAnotherTenant_IsRecordedOnThatTenant_WithItsOwnerAsTheActor()
    {
        var otherTenant = Guid.CreateVersion7();
        var removed = await Subjects().AddOidcIdentityAsync(Identity(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();

        (await Subjects(SignedIn(_stranger)).TryRemoveFactorAsync(
                _holder, new SignInFactor.OidcIdentity(removed), Ct, auditTenantId: otherTenant))
            .Should().Be(FactorRemovalResult.Removed);

        (await RowsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EventType = "oidc_identity_unlinked",
            TargetSubjectId = (Guid?)_holder,
            ActorSubjectId = (Guid?)_stranger,
            TenantId = (Guid?)otherTenant,
            DetailsJson = NamingIdentity(removed, _provider),
        });
    }

    [Fact]
    public async Task AnIdentityAppleSaysIsDeleted_IsRecordedOnce_WithTheEvent()
    {
        var id = await Subjects().AddOidcIdentityAsync(Identity(_holder), Ct);
        await ClearRowsAsync();
        var notified = new TestAuditActor();

        (await Subjects(notified).RemoveDeadOidcIdentityAsync(id, "account-deleted", Ct)).Should().BeTrue();
        (await Subjects(notified).RemoveDeadOidcIdentityAsync(id, "account-deleted", Ct)).Should().BeFalse();

        await ShouldHoldOneRowAsync(
            "oidc_identity_unlinked",
            NamingIdentity(id, _provider, ",\"method\":\"apple_notification\",\"appleEvent\":\"account-deleted\""));
    }

    [Theory]
    [InlineData(TransactionFault.SaveChanges)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task AnUnlinkRunAgainAfterAFailedAttempt_IsRecordedOnce(TransactionFault failure)
    {
        var removed = await Subjects().AddOidcIdentityAsync(Identity(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();
        var fault = new FirstTransactionFault(failure);
        var retrying = new SubjectRepository(
            TestDbContextFactory.ForOptions(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault)),
            AccountLinkRoutes.Off, time: TimeProvider.System);

        (await retrying.TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(removed), Ct))
            .Should().Be(FactorRemovalResult.Removed);

        fault.Fired.Should().BeTrue();
        (await RowsAsync()).Should().ContainSingle().Which.DetailsJson.Should().Be(NamingIdentity(removed, _provider));
    }

    private sealed record Credentials(
        IReadOnlyList<Guid> Passkeys, IReadOnlyList<Guid> Authenticators, IReadOnlyList<string> LiveCodes,
        IReadOnlyList<Guid> Identities, int Subjects);

    private async Task<Credentials> CredentialsAsync()
    {
        await using var db = _db.CreateContext();
        return new Credentials(
            await db.PasskeyCredentials.OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(),
            await db.TotpCredentials.OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(),
            await db.RecoveryCodes.Where(c => c.InvalidatedAt == null).OrderBy(c => c.CodeHash).Select(c => c.CodeHash).ToListAsync(),
            await db.SubjectOidcIdentities.OrderBy(i => i.Id).Select(i => i.Id).ToListAsync(),
            await db.Subjects.CountAsync());
    }

    [Theory]
    [InlineData("passkey added")]
    [InlineData("passkey removed")]
    [InlineData("passkey removed on the account page")]
    [InlineData("authenticator added")]
    [InlineData("authenticator removed")]
    [InlineData("recovery codes replaced")]
    [InlineData("recovery codes cancelled")]
    [InlineData("identity linked")]
    [InlineData("identity of a new subject")]
    [InlineData("identity unlinked on the account page")]
    [InlineData("identity removed on Apple's notice")]
    public async Task AChangeWhoseRowIsRefused_DoesNotLand(string change)
    {
        var passkey = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        var authenticator = await Totp().CreateAsync(Authenticator(_holder), Ct);
        await Codes().ReplaceAsync(_holder, ["hash-1", "hash-2"], Now, Ct);
        var identity = await Subjects().AddOidcIdentityAsync(Identity(_holder), Ct);
        await ClearRowsAsync();
        var before = await CredentialsAsync();
        var refusing = TestDbContextFactory.ForOptions(
            new DbContextOptionsBuilder<NocturneDbContext>(_db.Options).AddInterceptors(new AuditRowRejector()).Options,
            _tenant);

        SubjectRepository RefusingSubjects() => new(refusing, AccountLinkRoutes.Off, time: TimeProvider.System);

        Func<Task> write = change switch
        {
            "passkey added" => () => new PasskeyCredentialRepository(refusing).CreateAsync(Passkey(_holder), Ct),
            "passkey removed" => () => new PasskeyCredentialRepository(refusing).RemoveAsync(passkey, _holder, Ct),
            "passkey removed on the account page" => () =>
                new SubjectRepository(refusing, AccountLinkRoutes.Off, time: TimeProvider.System)
                    .TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(passkey), Ct),
            "authenticator added" => () => new TotpCredentialRepository(refusing).CreateAsync(Authenticator(_holder), Ct),
            "authenticator removed" => () => new TotpCredentialRepository(refusing).RemoveAsync(authenticator, _holder, Ct),
            "recovery codes replaced" => () => new RecoveryCodeRepository(refusing).ReplaceAsync(_holder, ["hash-3"], Now, Ct),
            "recovery codes cancelled" => () => new RecoveryCodeRepository(refusing).InvalidateLiveAsync(_holder, Now, Ct),
            "identity linked" => () => RefusingSubjects().AddOidcIdentityAsync(Identity(_holder, "another-sub"), Ct),
            "identity of a new subject" => () => RefusingSubjects().CreateAsync(
                new NewSubject("New", OidcIdentity: new NewOidcLink(_provider, "another-sub", Issuer, null, Now)), Ct),
            "identity unlinked on the account page" => () =>
                RefusingSubjects().TryRemoveFactorAsync(_holder, new SignInFactor.OidcIdentity(identity), Ct),
            "identity removed on Apple's notice" => () =>
                RefusingSubjects().RemoveDeadOidcIdentityAsync(identity, "account-deleted", Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };

        await write.Should().ThrowAsync<DbUpdateException>();
        (await CredentialsAsync()).Should().BeEquivalentTo(before);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TransactionFault.SaveChanges)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task ARemovalRunAgainAfterAFailedAttempt_IsRecordedOnce(TransactionFault failure)
    {
        var removed = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await ClearRowsAsync();
        var fault = new FirstTransactionFault(failure);
        var retrying = new SubjectRepository(
            TestDbContextFactory.ForOptions(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault)),
            AccountLinkRoutes.Off, time: TimeProvider.System);

        (await retrying.TryRemoveFactorAsync(_holder, new SignInFactor.Passkey(removed), Ct))
            .Should().Be(FactorRemovalResult.Removed);

        fault.Fired.Should().BeTrue();
        (await RowsAsync()).Should().ContainSingle().Which.DetailsJson.Should().Be(Naming("passkey", removed));
    }

    [Fact]
    public void TheMemberHistory_DoesNotListThem()
    {
        AuthAuditEventType.MemberChanges.Should().NotContain(new[]
        {
            AuthAuditEventType.PasskeyAdded, AuthAuditEventType.PasskeyRemoved,
            AuthAuditEventType.AuthenticatorAdded, AuthAuditEventType.AuthenticatorRemoved,
            AuthAuditEventType.RecoveryCodesCreated, AuthAuditEventType.RecoveryCodesCancelled,
            AuthAuditEventType.OidcIdentityLinked, AuthAuditEventType.OidcIdentityUnlinked,
        });
    }
}
