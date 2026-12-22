using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Apple's account-deleted notification on PostgreSQL under the runtime role: the ended sessions, the removed
/// identity and its audit row are one commit, so whichever of them is refused, nothing changes and the next
/// notification does all of it.
/// </summary>
[Trait("Category", "Integration")]
public class AppleAccountDeletedPostgresTests(AppleAccountDeletedPostgresTests.Database database)
    : IClassFixture<AppleAccountDeletedPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("apple_account_deleted")
    {
        public Guid Provider { get; } = Guid.CreateVersion7();

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = TestContexts.Context(AppConnectionString, Guid.Empty);
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = Provider,
                Name = "Apple",
                ProviderType = "apple",
                IssuerUrl = AppleNotices.Issuer,
                ClientId = AppleNotices.ServicesId,
                IsEnabled = true,
            });
            await db.SaveChangesAsync();
        }
    }

    private sealed record Person(Guid Subject, Guid Identity, Guid Passkey, string AppleSub);

    private sealed record Held(bool Identity, int LiveSessions, bool Passkey, bool ActiveSubject, int UnlinkRows);

    private static readonly Held Untouched = new(true, 2, true, true, 0);
    private static readonly Held Done = new(false, 0, true, true, 1);

    private readonly AppleNotices _apple = new(database.Provider);

    // Strict: the notification ends the sessions in the repository's commit, not in a call of its own.
    private readonly Mock<IRefreshTokenService> _sessions = new(MockBehavior.Strict);

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, Guid.Empty);

    /// <summary>A person who signs in with Apple and with a passkey, and has two live sessions.</summary>
    private async Task<Person> PersonAsync()
    {
        var subject = Guid.CreateVersion7();
        var person = new Person(subject, Guid.CreateVersion7(), Guid.CreateVersion7(), $"apple-{subject:N}");
        await using var db = Context();
        db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Person", IsActive = true });
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = person.Identity,
            SubjectId = subject,
            ProviderId = database.Provider,
            OidcSubjectId = person.AppleSub,
            Issuer = AppleNotices.Issuer,
            LinkedAt = DateTime.UtcNow,
        });
        db.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = person.Passkey,
            SubjectId = subject,
            CredentialId = person.Passkey.ToByteArray(),
            PublicKey = [1],
            CreatedAt = DateTime.UtcNow,
        });
        for (var i = 0; i < 2; i++)
        {
            db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.CreateVersion7(),
                TokenHash = Guid.NewGuid().ToString("N"),
                SubjectId = subject,
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
            });
        }

        await db.SaveChangesAsync();
        return person;
    }

    private Task<bool> NotifyAsync(Person person) =>
        _apple.Service(
                new SubjectRepository(new SuppliedContextFactory(Context), AccountLinkRoutes.Off, time: TimeProvider.System),
                _sessions.Object, Mock.Of<IAuthAuditService>())
            .HandleAsync(_apple.Notification("account-deleted", sub: person.AppleSub));

    private async Task<Held> HeldAsync(Person person)
    {
        await using var db = Context();
        return new Held(
            await db.SubjectOidcIdentities.AnyAsync(i => i.Id == person.Identity),
            await db.RefreshTokens.CountAsync(t => t.SubjectId == person.Subject && t.RevokedAt == null),
            await db.PasskeyCredentials.AnyAsync(p => p.Id == person.Passkey),
            await db.Subjects.AnyAsync(s => s.Id == person.Subject && s.IsActive),
            await db.AuthAuditLog.CountAsync(a =>
                a.TargetSubjectId == person.Subject && a.EventType == AuthAuditEventType.OidcIdentityUnlinked));
    }

    private Task<RowRefusal> RefuseAsync(string step, Person person)
    {
        var (operation, table, when) = step switch
        {
            "the sessions" => ("UPDATE", "refresh_tokens", $"NEW.subject_id = '{person.Subject}'"),
            "the identity" => ("DELETE", "subject_oidc_identities", $"OLD.id = '{person.Identity}'"),
            "the audit row" => ("INSERT", "auth_audit_log", $"NEW.target_subject_id = '{person.Subject}'"),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
        };
        return RowRefusal.OfAsync(database.MigratorConnectionString, operation, table, when);
    }

    [Theory]
    [InlineData("the sessions")]
    [InlineData("the identity")]
    [InlineData("the audit row")]
    public async Task ANotificationThatFailsAtAnyStep_ChangesNothing_AndTheNextOneDoesAllOfIt(string step)
    {
        var person = await PersonAsync();
        await using (await RefuseAsync(step, person))
        {
            var notify = () => NotifyAsync(person);

            await notify.Should().ThrowAsync<DbUpdateException>("a notification that did not finish is not answered as handled");
            (await HeldAsync(person)).Should().Be(Untouched);
        }

        (await NotifyAsync(person)).Should().BeTrue();

        (await HeldAsync(person)).Should().Be(Done);
    }

    [Fact]
    public async Task ASecondNotification_IsAcceptedAndLeavesALaterSessionLive()
    {
        var person = await PersonAsync();
        (await NotifyAsync(person)).Should().BeTrue();
        await using (var db = Context())
        {
            db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.CreateVersion7(),
                TokenHash = Guid.NewGuid().ToString("N"),
                SubjectId = person.Subject,
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
            });
            await db.SaveChangesAsync();
        }

        (await NotifyAsync(person)).Should().BeTrue();

        (await HeldAsync(person)).Should().Be(Done with { LiveSessions = 1 }, "the person signed in again with the passkey");
    }

    [Fact]
    public async Task ANotification_LeavesAnotherPersonsSessionsAndIdentity()
    {
        var (person, other) = (await PersonAsync(), await PersonAsync());

        (await NotifyAsync(person)).Should().BeTrue();

        (await HeldAsync(other)).Should().Be(Untouched);
    }
}
