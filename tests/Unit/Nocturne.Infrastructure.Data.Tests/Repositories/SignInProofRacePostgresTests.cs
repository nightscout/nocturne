using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A sign-in that overlaps the removal of what it was proved with, and a device trusted while its trust is
/// being ended, on PostgreSQL as the runtime role, in each order. The contexts do not retry, so a deadlock
/// fails the test.
/// </summary>
[Trait("Category", "Integration")]
public class SignInProofRacePostgresTests(SignInProofRacePostgresTests.Database database)
    : IClassFixture<SignInProofRacePostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private const string Current = "current";
    private const string KeptDevice = "kept-device";

    public sealed class Database() : MigratedDatabase("sign_in_proof_race")
    {
        public Guid Provider { get; } = Guid.CreateVersion7();

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = TestContexts.Context(MigratorConnectionString);
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = Provider,
                Name = "Provider",
                IssuerUrl = "https://provider.example",
                ClientId = "nocturne",
                IsEnabled = true,
            });
            await db.SaveChangesAsync(Ct);
        }
    }

    public enum Removed
    {
        Identity,
        Passkey,
        Authenticator,
    }

    /// <summary>An action after which no other session and no other trusted device may be left.</summary>
    public enum Ending
    {
        OthersSignedOut,
        AuthenticatorRemoved,
    }

    private sealed record Person(Guid Subject, Guid Identity, Guid Passkey, Guid Authenticator, string Device);

    private SuppliedContextFactory Contexts(params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, null, interceptors));

    private SuppliedContextFactory Retrying(IInterceptor fault) =>
        new(() => TestContexts.Context(
            database.AppConnectionString, null, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

    private EfFirstPartyTokenRepository Tokens(params IInterceptor[] interceptors) => new(Contexts(interceptors));

    private TrustedDeviceRepository Devices(params IInterceptor[] interceptors) => new(Contexts(interceptors));

    private SubjectRepository Subjects(params IInterceptor[] interceptors) =>
        new(Contexts(interceptors), AccountLinkRoutes.Off, time: TimeProvider.System);

    /// <summary>A person who holds every kind of factor, a trusted device and a live session.</summary>
    private async Task<Person> PersonAsync()
    {
        var person = new Person(
            await Subjects().CreateAsync(new NewSubject($"proof-{Guid.NewGuid():N}"), Ct),
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), $"device-{Guid.NewGuid():N}");
        await using (var db = TestContexts.Context(database.AppConnectionString))
        {
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = person.Identity,
                SubjectId = person.Subject,
                ProviderId = database.Provider,
                OidcSubjectId = person.Subject.ToString(),
                Issuer = "https://provider.example",
                LinkedAt = DateTime.UtcNow,
            });
            db.PasskeyCredentials.Add(new PasskeyCredentialEntity
            {
                Id = person.Passkey,
                SubjectId = person.Subject,
                CredentialId = person.Passkey.ToByteArray(),
                PublicKey = [1],
                CreatedAt = DateTime.UtcNow,
            });
            db.TotpCredentials.Add(new TotpCredentialEntity
            {
                Id = person.Authenticator,
                SubjectId = person.Subject,
                SecretKey = [1],
                CreatedAt = DateTime.UtcNow,
            });
            db.TrustedDevices.Add(new TrustedDeviceEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = person.Subject,
                TokenHash = person.Device,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
            });
            await db.SaveChangesAsync(Ct);
        }

        await Tokens().CreateAsync(Token(person, Current));
        return person;
    }

    private static RefreshTokenRecord Token(Person person, string sessionId) => new(
        Id: Guid.CreateVersion7(),
        TokenHash: $"{sessionId}-{person.Subject:N}",
        SubjectId: person.Subject,
        OidcSessionId: sessionId,
        DeviceDescription: null,
        IpAddress: null,
        UserAgent: null,
        IssuedAt: DateTime.UtcNow,
        ExpiresAt: DateTime.UtcNow.AddDays(7),
        RevokedAt: null,
        RevokedReason: null,
        ReplacedByTokenId: null,
        LastUsedAt: null);

    private const string SignIn = "sign-in";

    private Task SignInAsync(Person person, SignInProof proof, params IInterceptor[] interceptors) =>
        Tokens(interceptors).CreateAsync(Token(person, SignIn), proof);

    private Task<bool> IsLiveAsync(Person person, string sessionId) =>
        Tokens().HasLiveSessionAsync(person.Subject, sessionId, DateTime.UtcNow, Ct);

    private async Task<List<string>> DeviceTokensAsync(Person person) =>
        (await Devices().ListAsync(person.Subject, Ct)).Select(d => d.TokenHash).ToList();

    private static SignInProof ProofBy(Removed factor, Person person) => factor switch
    {
        Removed.Identity => new SignInProof(new SignInFactor.OidcIdentity(person.Identity)),
        Removed.Passkey => new SignInProof(new SignInFactor.Passkey(person.Passkey)),
        Removed.Authenticator => new SignInProof(new SignInFactor.Passkey(person.Passkey), AuthenticatorId: person.Authenticator),
        _ => throw new ArgumentOutOfRangeException(nameof(factor)),
    };

    /// <summary>The real removal of each factor: the provider's notice, the person's own and the authenticator's.</summary>
    private async Task RemoveAsync(Removed factor, Person person, params IInterceptor[] interceptors)
    {
        switch (factor)
        {
            case Removed.Identity:
                (await Subjects(interceptors).RemoveDeadOidcIdentityAsync(person.Identity, "account-deleted", Ct)).Should().BeTrue();
                break;
            case Removed.Passkey:
                (await Subjects(interceptors).TryRemoveFactorAsync(person.Subject, new SignInFactor.Passkey(person.Passkey), Ct))
                    .Should().Be(FactorRemovalResult.Removed);
                break;
            case Removed.Authenticator:
                (await new TotpCredentialRepository(Contexts(interceptors)).RemoveAsync(person.Authenticator, person.Subject, Ct))
                    .Should().NotBeNull();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(factor));
        }
    }

    private static string TableOf(Removed factor) => factor switch
    {
        Removed.Identity => "subject_oidc_identities",
        Removed.Passkey => "passkey_credentials",
        Removed.Authenticator => "totp_credentials",
        _ => throw new ArgumentOutOfRangeException(nameof(factor)),
    };

    private async Task EndAsync(Ending ending, Person person, params IInterceptor[] interceptors)
    {
        switch (ending)
        {
            case Ending.OthersSignedOut:
                await Tokens(interceptors).EndOthersForSubjectAsync(person.Subject, Current, KeptDevice, "Ended", Ct);
                break;
            case Ending.AuthenticatorRemoved:
                await RemoveAsync(Removed.Authenticator, person, interceptors);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(ending));
        }
    }

    /// <summary>Holds a transaction at the point where it is about to write a row of <paramref name="table"/>.</summary>
    private static (BeforeStatement Interceptor, TaskCompletionSource Reached, TaskCompletionSource Release) HoldBeforeWriteOf(string table)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (
            new BeforeStatement(
                BeforeStatement.WriteOf(table),
                times: 1,
                () =>
                {
                    reached.TrySetResult();
                    return release.Task.WaitAsync(Eventually.DefaultPatience);
                },
                readers: true),
            reached,
            release);
    }

    /// <summary>
    /// Holds a transaction that inserts into a table once it has saved, before it commits. A <c>SaveChanges</c>
    /// batch runs as a reader, which <see cref="HoldAfterStatement"/> does not see.
    /// </summary>
    private sealed class HoldBeforeCommit : DbTransactionInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(Eventually.DefaultPatience, cancellationToken);
            return result;
        }
    }

    [Theory]
    [InlineData(Removed.Identity)]
    [InlineData(Removed.Passkey)]
    [InlineData(Removed.Authenticator)]
    public async Task A_sign_in_that_waits_for_the_removal_of_its_factor_stores_no_session(Removed factor)
    {
        var person = await PersonAsync();
        var (hold, reached, release) = HoldBeforeWriteOf(TableOf(factor));

        var removal = RemoveAsync(factor, person, hold);
        await reached.Task.WaitAsync(Eventually.DefaultPatience);
        var signIn = SignInAsync(person, ProofBy(factor, person));
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, signIn);
        release.SetResult();

        await removal.WaitAsync(Eventually.DefaultPatience);
        (await FluentActions.Awaiting(() => signIn.WaitAsync(Eventually.DefaultPatience))
            .Should().ThrowAsync<SignInProofEndedException>()).Which.OnlyTrustedDevice.Should().BeFalse();
        (await IsLiveAsync(person, SignIn)).Should().BeFalse();
    }

    [Fact]
    public async Task A_sign_in_stored_before_its_identitys_notice_is_ended_by_it()
    {
        var person = await PersonAsync();
        var hold = new HoldBeforeCommit();

        var signIn = SignInAsync(person, ProofBy(Removed.Identity, person), hold);
        await hold.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var removal = RemoveAsync(Removed.Identity, person);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, removal);
        hold.Release.SetResult();

        await signIn.WaitAsync(Eventually.DefaultPatience);
        await removal.WaitAsync(Eventually.DefaultPatience);
        (await IsLiveAsync(person, SignIn)).Should().BeFalse();
    }

    [Theory]
    [InlineData(Ending.OthersSignedOut)]
    [InlineData(Ending.AuthenticatorRemoved)]
    public async Task A_sign_in_over_a_trusted_device_that_waits_for_the_end_of_its_trust_stores_no_session(Ending ending)
    {
        var person = await PersonAsync();
        var (hold, reached, release) = HoldBeforeWriteOf("trusted_devices");

        var end = EndAsync(ending, person, hold);
        await reached.Task.WaitAsync(Eventually.DefaultPatience);
        var signIn = SignInAsync(
            person, new SignInProof(new SignInFactor.Passkey(person.Passkey), TrustedDeviceTokenHash: person.Device));
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, signIn);
        release.SetResult();

        await end.WaitAsync(Eventually.DefaultPatience);
        (await FluentActions.Awaiting(() => signIn.WaitAsync(Eventually.DefaultPatience))
            .Should().ThrowAsync<SignInProofEndedException>()).Which.OnlyTrustedDevice.Should().BeTrue();
        (await IsLiveAsync(person, SignIn)).Should().BeFalse();
        (await DeviceTokensAsync(person)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_in_over_a_trusted_device_stored_before_the_others_are_signed_out_is_ended()
    {
        var person = await PersonAsync();
        var hold = new HoldBeforeCommit();

        var signIn = SignInAsync(
            person, new SignInProof(new SignInFactor.Passkey(person.Passkey), TrustedDeviceTokenHash: person.Device), hold);
        await hold.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var end = EndAsync(Ending.OthersSignedOut, person);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, end);
        hold.Release.SetResult();

        await signIn.WaitAsync(Eventually.DefaultPatience);
        await end.WaitAsync(Eventually.DefaultPatience);
        (await IsLiveAsync(person, SignIn)).Should().BeFalse();
        (await IsLiveAsync(person, Current)).Should().BeTrue();
        (await DeviceTokensAsync(person)).Should().BeEmpty();
    }

    private Task<Guid?> TrustAsync(Person person, params IInterceptor[] interceptors) =>
        Devices(interceptors).CreateAsync(
            new NewTrustedDevice(person.Subject, $"new-{person.Subject:N}", "Browser", DateTime.UtcNow, DateTime.UtcNow.AddDays(30)),
            new DeviceTrustBasis(person.Authenticator, $"{SignIn}-{person.Subject:N}"),
            Ct);

    [Theory]
    [InlineData(Ending.OthersSignedOut, true)]
    [InlineData(Ending.OthersSignedOut, false)]
    [InlineData(Ending.AuthenticatorRemoved, true)]
    [InlineData(Ending.AuthenticatorRemoved, false)]
    public async Task A_device_trusted_at_the_same_time_as_its_trust_ends_does_not_stay(Ending ending, bool trustFirst)
    {
        var person = await PersonAsync();
        await SignInAsync(person, ProofBy(Removed.Authenticator, person));
        Task end;
        Task<Guid?> trust;
        if (trustFirst)
        {
            var hold = new HoldBeforeCommit();
            trust = TrustAsync(person, hold);
            await hold.Reached.Task.WaitAsync(Eventually.DefaultPatience);
            end = EndAsync(ending, person);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, end);
            hold.Release.SetResult();
        }
        else
        {
            var (hold, reached, release) = HoldBeforeWriteOf("trusted_devices");
            end = EndAsync(ending, person, hold);
            await reached.Task.WaitAsync(Eventually.DefaultPatience);
            trust = TrustAsync(person);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, trust);
            release.SetResult();
        }

        await end.WaitAsync(Eventually.DefaultPatience);
        (await trust.WaitAsync(Eventually.DefaultPatience)).HasValue.Should().Be(trustFirst);
        (await DeviceTokensAsync(person)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_removal_of_every_device_waits_for_one_being_trusted_and_removes_it()
    {
        var person = await PersonAsync();
        await SignInAsync(person, ProofBy(Removed.Authenticator, person));
        var hold = new HoldBeforeCommit();

        var trust = TrustAsync(person, hold);
        await hold.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var removal = Devices().RemoveAllAsync(person.Subject, Ct);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, removal);
        hold.Release.SetResult();

        (await trust.WaitAsync(Eventually.DefaultPatience)).Should().NotBeNull();
        (await removal.WaitAsync(Eventually.DefaultPatience)).Should().Be(2);
        (await DeviceTokensAsync(person)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Ending.OthersSignedOut)]
    [InlineData(Ending.AuthenticatorRemoved)]
    public async Task An_end_whose_devices_cannot_be_removed_changes_nothing_and_the_next_does_all_of_it(Ending ending)
    {
        var person = await PersonAsync();
        await SignInAsync(person, ProofBy(Removed.Passkey, person));
        await using (await RowRefusal.OfAsync(
            database.MigratorConnectionString, "DELETE", "trusted_devices", $"OLD.subject_id = '{person.Subject}'"))
        {
            await FluentActions.Awaiting(() => EndAsync(ending, person)).Should().ThrowAsync<Npgsql.PostgresException>();

            (await IsLiveAsync(person, SignIn)).Should().BeTrue();
            (await AuthenticatorsAsync(person)).Should().Be(1);
            (await DeviceTokensAsync(person)).Should().Equal(person.Device);
        }

        await EndAsync(ending, person);

        (await DeviceTokensAsync(person)).Should().BeEmpty();
        (await IsLiveAsync(person, SignIn)).Should().Be(ending == Ending.AuthenticatorRemoved);
        (await AuthenticatorsAsync(person)).Should().Be(ending == Ending.AuthenticatorRemoved ? 0 : 1);
    }

    private Task<int> AuthenticatorsAsync(Person person) =>
        new TotpCredentialRepository(Contexts()).CountAsync(person.Subject, Ct);

    [Fact]
    public async Task Signing_the_others_out_keeps_the_calling_device_and_everything_of_another_person()
    {
        var (person, other) = (await PersonAsync(), await PersonAsync());
        await SignInAsync(person, ProofBy(Removed.Passkey, person));
        await SignInAsync(other, ProofBy(Removed.Passkey, other));
        (await TrustAsync(person)).Should().NotBeNull();

        var ended = await Tokens().EndOthersForSubjectAsync(person.Subject, Current, person.Device, "Ended", Ct);

        ended.Should().Be(new EndedElsewhere(Tokens: 1, TrustedDevices: 1));
        (await DeviceTokensAsync(person)).Should().Equal(person.Device);
        (await IsLiveAsync(person, Current)).Should().BeTrue();
        (await IsLiveAsync(other, SignIn)).Should().BeTrue();
        (await DeviceTokensAsync(other)).Should().Equal(other.Device);
    }

    [Theory]
    [InlineData(Removed.Identity)]
    [InlineData(Removed.Passkey)]
    [InlineData(Removed.Authenticator)]
    public async Task A_factor_or_device_of_another_person_proves_nothing(Removed factor)
    {
        var (person, other) = (await PersonAsync(), await PersonAsync());
        var proof = factor == Removed.Authenticator
            ? new SignInProof(new SignInFactor.Passkey(person.Passkey), AuthenticatorId: other.Authenticator)
            : ProofBy(factor, other);

        (await FluentActions.Awaiting(() => SignInAsync(person, proof)).Should().ThrowAsync<SignInProofEndedException>())
            .Which.OnlyTrustedDevice.Should().BeFalse();
        (await FluentActions.Awaiting(() => SignInAsync(
                person, new SignInProof(new SignInFactor.Passkey(person.Passkey), TrustedDeviceTokenHash: other.Device)))
            .Should().ThrowAsync<SignInProofEndedException>()).Which.OnlyTrustedDevice.Should().BeTrue();
        (await IsLiveAsync(person, SignIn)).Should().BeFalse();
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_write_whose_commit_reports_failure_is_done_once_and_answers_what_it_did(TransactionFault at)
    {
        var person = await PersonAsync();

        var fault = new FirstTransactionFault(at);
        await new EfFirstPartyTokenRepository(Retrying(fault))
            .CreateAsync(Token(person, SignIn), ProofBy(Removed.Authenticator, person));
        fault.Fired.Should().BeTrue();
        (await IsLiveAsync(person, SignIn)).Should().BeTrue();

        fault = new FirstTransactionFault(at);
        (await new TrustedDeviceRepository(Retrying(fault)).CreateAsync(
                new NewTrustedDevice(person.Subject, KeptDevice, null, DateTime.UtcNow, DateTime.UtcNow.AddDays(30)),
                new DeviceTrustBasis(person.Authenticator, $"{SignIn}-{person.Subject:N}"), Ct))
            .Should().NotBeNull();
        fault.Fired.Should().BeTrue();
        (await DeviceTokensAsync(person)).Should().BeEquivalentTo(person.Device, KeptDevice);

        fault = new FirstTransactionFault(at);
        (await new EfFirstPartyTokenRepository(Retrying(fault))
                .EndOthersForSubjectAsync(person.Subject, Current, KeptDevice, "Ended", Ct))
            .Should().Be(new EndedElsewhere(Tokens: 1, TrustedDevices: 1));
        fault.Fired.Should().BeTrue();

        fault = new FirstTransactionFault(at);
        (await new TotpCredentialRepository(Retrying(fault)).RemoveAsync(person.Authenticator, person.Subject, Ct))
            .Should().Be(1);
        fault.Fired.Should().BeTrue();
        (await DeviceTokensAsync(person)).Should().BeEmpty();
    }
}
