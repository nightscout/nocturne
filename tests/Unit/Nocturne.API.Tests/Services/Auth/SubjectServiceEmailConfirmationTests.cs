using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// When a provider's assertion confirms an account's address, and when it must not: only a
/// verified email; on a completed sign-in only into an empty address or the same one; on a link
/// only the address the account holds.
/// </summary>
public class SubjectServiceEmailConfirmationTests : IDisposable
{
    private static readonly DateTime Earlier = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private const string Issuer = "https://issuer.example";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly Mock<IEmailConfirmedNotifier> _notifier = new();
    private readonly SubjectService _service;

    public SubjectServiceEmailConfirmationTests()
    {
        _service = new SubjectService(
            new SubjectRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            Mock.Of<IAuthAuditService>(),
            Mock.Of<IRecoveryCodeService>(),
            new NoProviderGrants(),
            NullLogger<SubjectService>.Instance,
            TimeProvider.System,
            _notifier.Object);
    }

    public void Dispose() => _db.Dispose();

    private async Task<Guid> SeedSubjectAsync(string? email = null, DateTime? confirmedAt = null)
    {
        var entity = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "alice", IsActive = true };
        entity.SetEmail(email);
        if (email is not null && confirmedAt is { } at)
            entity.ConfirmEmail(email, at);
        await using var db = _db.CreateContext();
        db.Subjects.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    private async Task<Guid> SeedProviderAsync()
    {
        var id = Guid.CreateVersion7();
        await using var db = _db.CreateContext();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = id, Name = "Keycloak", IssuerUrl = Issuer, ClientId = "nocturne", IsEnabled = true,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedLinkedSubjectAsync(Guid providerId, string? email, DateTime? confirmedAt = null)
    {
        var subjectId = await SeedSubjectAsync(email, confirmedAt);
        await using var db = _db.CreateContext();
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            ProviderId = providerId,
            OidcSubjectId = "ext-1",
            Issuer = Issuer,
            LinkedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return subjectId;
    }

    private async Task<SubjectEntity> RowAsync(Guid id)
    {
        await using var db = _db.CreateContext();
        return await db.Subjects.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    [Fact]
    public async Task SignIn_CreatingAnAccount_WithAVerifiedEmail_StoresItConfirmedAndTellsNothing()
    {
        var providerId = await SeedProviderAsync();

        var subject = await _service.FindOrCreateFromOidcAsync(
            providerId, "new-ext", Issuer, "new@example.test", emailVerified: true, "New User");

        var row = await RowAsync(subject.Id);
        row.Email.Should().Be("new@example.test");
        row.EmailConfirmedAt.Should().NotBeNull();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SignIn_CreatingAnAccount_WithAnUnverifiedEmail_ConfirmsNothing()
    {
        var providerId = await SeedProviderAsync();

        var subject = await _service.FindOrCreateFromOidcAsync(
            providerId, "new-ext", Issuer, "new@example.test", emailVerified: false, "New User");

        var row = await RowAsync(subject.Id);
        row.Email.Should().BeNull();
        row.EmailConfirmedAt.Should().BeNull();
        _notifier.VerifyNoOtherCalls();
    }

    // The address of an existing account waits for the sign-in to complete (AdoptSignInEmailAsync).
    [Fact]
    public async Task SignIn_ToAnExistingAccount_RenamesItAndLeavesTheAddress()
    {
        var providerId = await SeedProviderAsync();
        var subjectId = await SeedLinkedSubjectAsync(providerId, email: null);

        await _service.FindOrCreateFromOidcAsync(
            providerId, "ext-1", Issuer, "new@example.test", emailVerified: true, "New Name");

        var row = await RowAsync(subjectId);
        row.Name.Should().Be("New Name");
        row.Email.Should().BeNull();
        row.EmailConfirmedAt.Should().BeNull();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AdoptSignInEmail_ToAnAccountWithNoAddress_StoresItConfirmedAndTells()
    {
        var subjectId = await SeedSubjectAsync();

        await _service.AdoptSignInEmailAsync(subjectId, " verified@example.test ", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("verified@example.test");
        row.EmailConfirmedAt.Should().NotBeNull();
        _notifier.Verify(n => n.NotifyAsync(subjectId), Times.Once);
    }

    // A confirmed address is the member's choice, and an unconfirmed one may have a confirmation
    // link on its way. A provider's primary address can be one they do not read.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdoptSignInEmail_WithADifferentVerifiedEmail_KeepsTheAddressOnTheAccount(bool confirmed)
    {
        var subjectId = await SeedSubjectAsync("chosen@example.test", confirmed ? Earlier : null);

        await _service.AdoptSignInEmailAsync(subjectId, "provider@example.test", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("chosen@example.test");
        row.EmailConfirmedAt.Should().Be(confirmed ? Earlier : null);
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AdoptSignInEmail_OfTheUnconfirmedAddressOnTheAccount_ConfirmsItInItsStoredSpellingAndTells()
    {
        var subjectId = await SeedSubjectAsync("Same@example.test");

        await _service.AdoptSignInEmailAsync(subjectId, "same@example.test", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("Same@example.test");
        row.EmailConfirmedAt.Should().NotBeNull();
        _notifier.Verify(n => n.NotifyAsync(subjectId), Times.Once);
    }

    [Fact]
    public async Task AdoptSignInEmail_OfTheConfirmedAddressOnTheAccount_KeepsTheFirstConfirmationAndTellsNothing()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test", Earlier);

        await _service.AdoptSignInEmailAsync(subjectId, "Mine@Example.test", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("mine@example.test");
        row.EmailConfirmedAt.Should().Be(Earlier);
        _notifier.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mine@example.test")]
    public async Task AdoptSignInEmail_WithAnUnverifiedClaim_ChangesNothing(string? onAccount)
    {
        var subjectId = await SeedSubjectAsync(onAccount);

        await _service.AdoptSignInEmailAsync(subjectId, "mine@example.test", emailVerified: false);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be(onAccount);
        row.EmailConfirmedAt.Should().BeNull();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Link_WithAVerifiedEmailEqualToTheAccountAddress_ConfirmsIt()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test");
        var providerId = await SeedProviderAsync();

        await _service.AttachOidcIdentityAsync(subjectId, providerId, "ext-1", Issuer, "Mine@example.test", emailVerified: true);

        (await RowAsync(subjectId)).EmailConfirmedAt.Should().NotBeNull();
        _notifier.Verify(n => n.NotifyAsync(subjectId), Times.Once);
    }

    [Fact]
    public async Task Link_WithAVerifiedEmailEqualToAnAlreadyConfirmedAddress_TellsNothing()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test", Earlier);
        var providerId = await SeedProviderAsync();

        await _service.AttachOidcIdentityAsync(subjectId, providerId, "ext-1", Issuer, "mine@example.test", emailVerified: true);

        (await RowAsync(subjectId)).EmailConfirmedAt.Should().Be(Earlier);
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Link_WithAVerifiedEmailThatDiffers_LeavesTheAccountUntouched()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test");
        var providerId = await SeedProviderAsync();

        await _service.AttachOidcIdentityAsync(subjectId, providerId, "ext-1", Issuer, "other@example.test", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("mine@example.test");
        row.EmailConfirmedAt.Should().BeNull();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Link_WithAnUnverifiedEmailEqualToTheAccountAddress_ConfirmsNothing()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test");
        var providerId = await SeedProviderAsync();

        await _service.AttachOidcIdentityAsync(subjectId, providerId, "ext-1", Issuer, "mine@example.test", emailVerified: false);

        (await RowAsync(subjectId)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task Link_ToAnAccountWithNoAddress_NeverAdoptsTheProviderAddress()
    {
        var subjectId = await SeedSubjectAsync();
        var providerId = await SeedProviderAsync();

        await _service.AttachOidcIdentityAsync(subjectId, providerId, "ext-1", Issuer, "other@example.test", emailVerified: true);

        var row = await RowAsync(subjectId);
        row.Email.Should().BeNull();
        row.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task Link_OfAnIdentityLinkedToAnotherAccount_ConfirmsNothingForTheCaller()
    {
        var providerId = await SeedProviderAsync();
        await SeedLinkedSubjectAsync(providerId, email: null);
        var caller = await SeedSubjectAsync("mine@example.test");

        var (outcome, _) = await _service.AttachOidcIdentityAsync(
            caller, providerId, "ext-1", Issuer, "mine@example.test", emailVerified: true);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToOther);
        (await RowAsync(caller)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task OperatorConfirmation_ConfirmsWithoutTellingTheOperator()
    {
        var subjectId = await SeedSubjectAsync("mine@example.test");

        var result = await _service.ConfirmEmailAsync(subjectId, "mine@example.test");

        result.Should().BeOfType<EmailConfirmation.Confirmed>().Which.JustNow.Should().BeTrue();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OperatorSet_ReplacesAConfirmedAddress_ConfirmsIt_AndDoesNotTellTheOperator()
    {
        var subjectId = await SeedSubjectAsync("old@example.test", Earlier);

        var result = await _service.SetEmailForOperatorAsync(subjectId, "  new@example.test ");

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("new@example.test");
        row.EmailConfirmedAt.Should().NotBeNull().And.NotBe(Earlier);
        result.Should().BeOfType<EmailConfirmation.Confirmed>().Which.At.Should().Be(row.EmailConfirmedAt!.Value);
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OperatorSet_OfTheAddressAlreadyConfirmed_KeepsItsSpellingAndFirstTime()
    {
        var subjectId = await SeedSubjectAsync("Mine@example.test", Earlier);

        var result = await _service.SetEmailForOperatorAsync(subjectId, "mine@example.test");

        var row = await RowAsync(subjectId);
        row.Email.Should().Be("Mine@example.test");
        row.EmailConfirmedAt.Should().Be(Earlier);
        result.Should().Be(new EmailConfirmation.Confirmed(Earlier));
    }

    [Fact]
    public async Task OperatorSet_OnARemoteAccount_StoresNothing()
    {
        var entity = SubjectEntity.NewRemote(Guid.CreateVersion7(), "remote");
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(entity);
            await db.SaveChangesAsync();
        }

        var result = await _service.SetEmailForOperatorAsync(entity.Id, "a@example.test");

        result.Should().BeOfType<EmailConfirmation.RemoteAccount>();
        var row = await RowAsync(entity.Id);
        row.Email.Should().BeNull();
        row.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task OperatorSet_ForNoSuchSubject_IsNotFound()
    {
        (await _service.SetEmailForOperatorAsync(Guid.CreateVersion7(), "a@example.test"))
            .Should().BeOfType<EmailConfirmation.NotFound>();
    }

    [Fact]
    public async Task CreateSubjectAsync_StoresTheAddressUnconfirmed()
    {
        var created = await _service.CreateSubjectAsync(new Nocturne.Core.Models.Authorization.Subject { Name = "Owner", Email = "owner@example.test" });

        var row = await RowAsync(created.Subject!.Id);
        row.Email.Should().Be("owner@example.test");
        row.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task SignIn_ToAnExistingAccount_MakesNoWriteForTheAddress()
    {
        var subjectId = Guid.CreateVersion7();
        var identity = new SubjectOidcIdentity { Id = Guid.CreateVersion7(), SubjectId = subjectId, OidcSubjectId = "ext-1", Issuer = Issuer };
        var record = new SubjectRecord(
            subjectId, "alice", null, null, null, null, true, false, false, Nocturne.Core.Models.Authorization.SubjectKind.Local, false,
            "Approved", null, null, null, null, Earlier, Earlier, null, []);
        var repository = new Mock<ISubjectRepository>();
        repository
            .Setup(r => r.FindByOidcIdentityAsync("ext-1", Issuer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OidcIdentityMatch(identity, record));
        var service = new SubjectService(
            repository.Object, Mock.Of<IAuthAuditService>(), Mock.Of<IRecoveryCodeService>(),
            new NoProviderGrants(),
            NullLogger<SubjectService>.Instance,
            TimeProvider.System,
            Mock.Of<IEmailConfirmedNotifier>());

        await service.FindOrCreateFromOidcAsync(Guid.NewGuid(), "ext-1", Issuer, "a@example.test", emailVerified: true);

        repository.Verify(
            r => r.SetConfirmedEmailAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<EmailReplacement>(), It.IsAny<CancellationToken>()),
            Times.Never);
        repository.Verify(
            r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<SubjectEdit>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
