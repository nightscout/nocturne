using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Npgsql;

namespace Nocturne.API.Tests.Services.Auth;

public class SubjectServiceConcurrentFirstSignInTests
{
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly SubjectService _service;

    public SubjectServiceConcurrentFirstSignInTests()
    {
        _service = new SubjectService(
            _subjects.Object,
            Mock.Of<IAuthAuditService>(),
            Mock.Of<IRecoveryCodeService>(),
            Mock.Of<IOidcProviderGrantService>(),
            NullLogger<SubjectService>.Instance,
            TimeProvider.System,
            Mock.Of<IEmailConfirmedNotifier>());
    }

    private static DbUpdateException Violation(string sqlState) =>
        new("save failed", new PostgresException("x", "ERROR", "ERROR", sqlState));

    private static OidcIdentityMatch Winner(Guid subjectId) => new(
        new SubjectOidcIdentity { Id = Guid.CreateVersion7(), SubjectId = subjectId },
        new SubjectRecord(
            subjectId, "winner", null, null, null, null, true, false, false, SubjectKind.Local, false,
            "Approved", null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []));

    [Fact]
    public async Task A_lost_race_on_the_identity_returns_the_subject_the_winner_created()
    {
        var winnerId = Guid.CreateVersion7();
        _subjects.SetupSequence(s => s.FindByOidcIdentityAsync("sub", "https://idp.example", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OidcIdentityMatch?)null)
            .ReturnsAsync(Winner(winnerId));
        _subjects.Setup(s => s.CreateAsync(It.IsAny<NewSubject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Violation(PostgresErrorCodes.UniqueViolation));

        var subject = await _service.FindOrCreateFromOidcAsync(Guid.CreateVersion7(), "sub", "https://idp.example");

        subject.Id.Should().Be(winnerId);
    }

    [Fact]
    public async Task A_unique_violation_with_no_identity_behind_it_is_not_swallowed()
    {
        _subjects.Setup(s => s.FindByOidcIdentityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OidcIdentityMatch?)null);
        _subjects.Setup(s => s.CreateAsync(It.IsAny<NewSubject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Violation(PostgresErrorCodes.UniqueViolation));

        var act = () => _service.FindOrCreateFromOidcAsync(Guid.CreateVersion7(), "sub", "https://idp.example");

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task A_save_failure_that_is_not_a_unique_violation_is_not_swallowed()
    {
        _subjects.Setup(s => s.FindByOidcIdentityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OidcIdentityMatch?)null);
        _subjects.Setup(s => s.CreateAsync(It.IsAny<NewSubject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Violation(PostgresErrorCodes.ForeignKeyViolation));

        var act = () => _service.FindOrCreateFromOidcAsync(Guid.CreateVersion7(), "sub", "https://idp.example");

        await act.Should().ThrowAsync<DbUpdateException>();
        _subjects.Verify(s => s.FindByOidcIdentityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
