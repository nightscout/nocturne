using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Which tokens <see cref="EfFirstPartyTokenRepository.EndOthersForSubjectAsync"/> ends. Its trusted devices, and
/// what it does beside a sign-in, are in <see cref="SignInProofRacePostgresTests"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public sealed class EndOtherSessionsTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly NocturneDbContext _context;
    private readonly EfFirstPartyTokenRepository _repository;
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly Guid _otherSubjectId = Guid.CreateVersion7();

    public EndOtherSessionsTests()
    {
        _context = _db.CreateContext();
        _context.Subjects.AddRange(
            new SubjectEntity { Id = _subjectId, Name = "Mine" }, new SubjectEntity { Id = _otherSubjectId, Name = "Theirs" });
        _context.SaveChanges();
        _repository = new EfFirstPartyTokenRepository(_context.AsFactory());
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private async Task<RefreshTokenEntity> AddTokenAsync(Guid subjectId, string? oidcSessionId)
    {
        var token = new RefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TokenHash = Guid.NewGuid().ToString("N"),
            SubjectId = subjectId,
            OidcSessionId = oidcSessionId,
            IssuedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        _context.RefreshTokens.Add(token);
        await _context.SaveChangesAsync();
        return token;
    }

    private Task<RefreshTokenEntity> RowAsync(Guid id) =>
        _context.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == id);

    [Fact]
    public async Task EndOthersForSubject_keeps_current_session_and_other_subjects()
    {
        var current = "current-session";
        var mine1 = await AddTokenAsync(_subjectId, current);
        var mine2 = await AddTokenAsync(_subjectId, "other-session");
        var legacy = await AddTokenAsync(_subjectId, oidcSessionId: null);
        var theirs = await AddTokenAsync(_otherSubjectId, "their-session");

        var ended = await _repository.EndOthersForSubjectAsync(_subjectId, current, keepDeviceTokenHash: null, "test");

        ended.Tokens.Should().Be(2);
        (await RowAsync(mine1.Id)).RevokedAt.Should().BeNull();
        (await RowAsync(mine2.Id)).RevokedAt.Should().NotBeNull();
        (await RowAsync(legacy.Id)).RevokedAt.Should().NotBeNull();
        (await RowAsync(theirs.Id)).RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task EndOthersForSubject_with_legacy_current_keeps_that_token()
    {
        var legacyCurrent = await AddTokenAsync(_subjectId, oidcSessionId: null);
        var other = await AddTokenAsync(_subjectId, "some-session");

        var ended = await _repository.EndOthersForSubjectAsync(
            _subjectId, legacyCurrent.Id.ToString(), keepDeviceTokenHash: null, "test");

        ended.Tokens.Should().Be(1);
        (await RowAsync(legacyCurrent.Id)).RevokedAt.Should().BeNull();
        (await RowAsync(other.Id)).RevokedAt.Should().NotBeNull();
    }
}
