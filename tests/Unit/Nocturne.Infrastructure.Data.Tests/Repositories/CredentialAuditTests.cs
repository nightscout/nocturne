using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The <c>auth_audit_log</c> rows a change to a passkey, an authenticator or a set of recovery codes
/// writes. The details are compared whole, so a row that held a label, a key, a secret or a code fails.
/// </summary>
[Trait("Category", "Unit")]
public class CredentialAuditTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _holder = Guid.CreateVersion7();
    private readonly Guid _stranger = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly TestAuditActor _caller;

    public CredentialAuditTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
        _caller = SignedIn(_holder);
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _holder, Name = "Holder" });
        db.Subjects.Add(new SubjectEntity { Id = _stranger, Name = "Stranger" });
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

    private SubjectRepository Subjects() => new(Request(_caller), AccountLinkRoutes.Off, time: TimeProvider.System);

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

    private sealed record Credentials(IReadOnlyList<Guid> Passkeys, IReadOnlyList<Guid> Authenticators, IReadOnlyList<string> LiveCodes);

    private async Task<Credentials> CredentialsAsync()
    {
        await using var db = _db.CreateContext();
        return new Credentials(
            await db.PasskeyCredentials.OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(),
            await db.TotpCredentials.OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(),
            await db.RecoveryCodes.Where(c => c.InvalidatedAt == null).OrderBy(c => c.CodeHash).Select(c => c.CodeHash).ToListAsync());
    }

    [Theory]
    [InlineData("passkey added")]
    [InlineData("passkey removed")]
    [InlineData("passkey removed on the account page")]
    [InlineData("authenticator added")]
    [InlineData("authenticator removed")]
    [InlineData("recovery codes replaced")]
    [InlineData("recovery codes cancelled")]
    public async Task AChangeWhoseRowIsRefused_DoesNotLand(string change)
    {
        var passkey = await Passkeys().CreateAsync(Passkey(_holder), Ct);
        await Passkeys().CreateAsync(Passkey(_holder), Ct);
        var authenticator = await Totp().CreateAsync(Authenticator(_holder), Ct);
        await Codes().ReplaceAsync(_holder, ["hash-1", "hash-2"], Now, Ct);
        await ClearRowsAsync();
        var before = await CredentialsAsync();
        var refusing = TestDbContextFactory.ForOptions(
            new DbContextOptionsBuilder<NocturneDbContext>(_db.Options).AddInterceptors(new AuditRowRejector()).Options,
            _tenant);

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
        });
    }
}
