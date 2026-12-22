using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Demo;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class EfFirstPartyTokenRepositoryTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly NocturneDbContext _context;
    private readonly EfFirstPartyTokenRepository _repository;
    private readonly Guid _subjectId = Guid.CreateVersion7();
    private readonly Guid _otherSubjectId = Guid.CreateVersion7();

    public EfFirstPartyTokenRepositoryTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = TenantId;
        _repository = new EfFirstPartyTokenRepository(_context.AsFactory());
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private RefreshTokenEntity AddToken(
        Guid subjectId,
        string? oidcSessionId,
        DateTime? revokedAt = null,
        DateTime? expiresAt = null,
        DateTime? issuedAt = null,
        string? tokenHash = null,
        Guid? id = null)
    {
        var entity = new RefreshTokenEntity
        {
            Id = id ?? Guid.CreateVersion7(),
            TokenHash = tokenHash ?? Guid.NewGuid().ToString("N"),
            SubjectId = subjectId,
            OidcSessionId = oidcSessionId,
            IssuedAt = issuedAt ?? DateTime.UtcNow,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(7),
            RevokedAt = revokedAt,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        _context.RefreshTokens.Add(entity);
        _context.SaveChanges();
        return entity;
    }

    [Fact]
    public async Task RevokeSessionForSubject_revokes_all_tokens_of_that_session_only()
    {
        var sessionA = "session-a";
        var a1 = AddToken(_subjectId, sessionA);
        var a2 = AddToken(_subjectId, sessionA);
        var b1 = AddToken(_subjectId, "session-b");

        var count = await _repository.RevokeSessionForSubjectAsync(_subjectId, sessionA, "test");

        count.Should().Be(2);
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == a1.Id).RevokedAt.Should().NotBeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == a2.Id).RevokedAt.Should().NotBeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == b1.Id).RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task RevokeSessionForSubject_does_not_touch_other_subjects_sessions()
    {
        var sessionId = "shared-session-id";
        var theirs = AddToken(_otherSubjectId, sessionId);

        var count = await _repository.RevokeSessionForSubjectAsync(_subjectId, sessionId, "test");

        count.Should().Be(0);
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == theirs.Id).RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task RevokeSessionForSubject_legacy_token_without_session_id_matches_by_token_id()
    {
        var legacy = AddToken(_subjectId, oidcSessionId: null);

        var count = await _repository.RevokeSessionForSubjectAsync(
            _subjectId, legacy.Id.ToString(), "test");

        count.Should().Be(1);
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == legacy.Id).RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RevokeOtherSessionsForSubject_keeps_current_session_and_other_subjects()
    {
        var current = "current-session";
        var mine1 = AddToken(_subjectId, current);
        var mine2 = AddToken(_subjectId, "other-session");
        var legacy = AddToken(_subjectId, oidcSessionId: null);
        var theirs = AddToken(_otherSubjectId, "their-session");

        var count = await _repository.RevokeOtherSessionsForSubjectAsync(_subjectId, current, "test");

        count.Should().Be(2);
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == mine1.Id).RevokedAt.Should().BeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == mine2.Id).RevokedAt.Should().NotBeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == legacy.Id).RevokedAt.Should().NotBeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == theirs.Id).RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task RevokeOtherSessionsForSubject_with_legacy_current_keeps_that_token()
    {
        var legacyCurrent = AddToken(_subjectId, oidcSessionId: null);
        var other = AddToken(_subjectId, "some-session");

        var count = await _repository.RevokeOtherSessionsForSubjectAsync(
            _subjectId, legacyCurrent.Id.ToString(), "test");

        count.Should().Be(1);
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == legacyCurrent.Id).RevokedAt.Should().BeNull();
        _context.RefreshTokens.AsNoTracking().Single(t => t.Id == other.Id).RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task GetActiveSessions_projects_oidc_session_id_and_skips_revoked_and_expired()
    {
        var active = AddToken(_subjectId, "session-a");
        AddToken(_subjectId, "session-b", revokedAt: DateTime.UtcNow);
        AddToken(_subjectId, "session-c", expiresAt: DateTime.UtcNow.AddMinutes(-1));

        var sessions = await _repository.GetActiveSessionsAsync(_subjectId);

        sessions.Should().ContainSingle();
        sessions[0].Id.Should().Be(active.Id);
        sessions[0].OidcSessionId.Should().Be("session-a");
    }

    #region Demo subject IP/user-agent scrubbing

    // A demo tenant's visitor account is shared: anyone can obtain a session for it without
    // signing up, and GET /api/v4/account/sessions lists every session for the subject —
    // IpAddress included — to any member of it. Recording the caller's address would show each
    // visitor where every other current visitor connects from, and let them revoke each other.
    //
    // Enforced at this sink rather than at the callers because the callers do not agree: the
    // sign-in endpoints pass no address on purpose, but RotateRefreshTokenAsync carries the old
    // row's values forward, and POST /api/auth/oidc/refresh is [AllowAnonymous] — so the web
    // app's first automatic refresh put the real client address straight back. Testing the
    // rotate shape here, not just the issue shape, is the point.

    [Fact]
    public async Task CreateAsync_scrubs_ip_and_user_agent_for_a_demo_subject()
    {
        var demoSubjectId = await AddSubjectAsync(isDemoSubject: true);

        await _repository.CreateAsync(NewRecord(
            demoSubjectId, ipAddress: "203.0.113.44", userAgent: "Mozilla/5.0 (visitor)"));

        var stored = _context.RefreshTokens.AsNoTracking().Single(t => t.SubjectId == demoSubjectId);
        stored.IpAddress.Should().BeNull("a shared account must not accumulate visitor addresses");
        stored.UserAgent.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_scrubs_a_rotated_row_carrying_the_previous_values_forward()
    {
        // The exact shape RotateRefreshTokenAsync produces: IpAddress = ipAddress ?? old.IpAddress.
        // The issue path having passed nulls does not help once rotation supplies real ones.
        var demoSubjectId = await AddSubjectAsync(isDemoSubject: true);

        await _repository.CreateAsync(NewRecord(demoSubjectId, ipAddress: null, userAgent: null));
        await _repository.CreateAsync(NewRecord(
            demoSubjectId, ipAddress: "198.51.100.9", userAgent: "Mozilla/5.0 (refresh)"));

        _context.RefreshTokens.AsNoTracking()
            .Where(t => t.SubjectId == demoSubjectId)
            .Should().OnlyContain(t => t.IpAddress == null && t.UserAgent == null,
                "no path may repopulate them, including rotation");
    }

    [Fact]
    public async Task CreateAsync_keeps_ip_and_user_agent_for_an_ordinary_subject()
    {
        // Real members rely on these: the session list is how someone spots a login they do not
        // recognise. Scrubbing everyone would be a privacy regression, not a fix.
        var subjectId = await AddSubjectAsync(isDemoSubject: false);

        await _repository.CreateAsync(NewRecord(
            subjectId, ipAddress: "203.0.113.44", userAgent: "Mozilla/5.0 (real)"));

        var stored = _context.RefreshTokens.AsNoTracking().Single(t => t.SubjectId == subjectId);
        stored.IpAddress.Should().Be("203.0.113.44");
        stored.UserAgent.Should().Be("Mozilla/5.0 (real)");
    }

    [Fact]
    public async Task CreateAsync_keeps_ip_and_user_agent_when_the_subject_row_is_absent()
    {
        // A missing subject is not a demo subject, and the row still has to be written — the
        // scrub must not become a silent data-loss path for tokens whose subject this context
        // cannot see.
        await _repository.CreateAsync(NewRecord(
            _otherSubjectId, ipAddress: "203.0.113.7", userAgent: "cli"));

        var stored = _context.RefreshTokens.AsNoTracking().Single(t => t.SubjectId == _otherSubjectId);
        stored.IpAddress.Should().Be("203.0.113.7");
        stored.UserAgent.Should().Be("cli");
    }

    [Fact]
    public async Task CreateAsync_leaves_an_ordinary_subjects_sessions_alone()
    {
        // Positive control: a real member accumulating sessions across many devices must not have
        // the oldest silently deleted, which is what makes the trim safe to run at this sink.
        var subjectId = await AddSubjectAsync(isDemoSubject: false);

        for (var i = 0; i < DemoSessionLimits.MaxLiveSessions + 5; i++)
        {
            await _repository.CreateAsync(NewRecord(subjectId, ipAddress: null, userAgent: null));
        }

        _context.RefreshTokens.AsNoTracking().Count(t => t.SubjectId == subjectId)
            .Should().Be(DemoSessionLimits.MaxLiveSessions + 5);
    }

    private async Task<Guid> AddSubjectAsync(bool isDemoSubject)
    {
        var subject = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = isDemoSubject ? "Demo Visitor" : "Real Person",
            IsActive = true,
            IsDemoSubject = isDemoSubject,
        };
        _context.Subjects.Add(subject);
        await _context.SaveChangesAsync();
        return subject.Id;
    }

    private static RefreshTokenRecord NewRecord(
        Guid subjectId, string? ipAddress, string? userAgent) => new(
            Id: Guid.CreateVersion7(),
            TokenHash: Guid.NewGuid().ToString("N"),
            SubjectId: subjectId,
            OidcSessionId: null,
            DeviceDescription: "demo-visitor",
            IpAddress: ipAddress,
            UserAgent: userAgent,
            IssuedAt: DateTime.UtcNow,
            ExpiresAt: DateTime.UtcNow.AddDays(30),
            RevokedAt: null,
            RevokedReason: null,
            ReplacedByTokenId: null,
            LastUsedAt: null);

    #endregion

    #region Session liveness: a credential is minted only for a caller whose session is live

    private Task<bool> IsLiveAsync(string sessionId, Guid? subjectId = null) =>
        _repository.HasLiveSessionAsync(subjectId ?? _subjectId, sessionId, DateTime.UtcNow);

    [Fact]
    public async Task A_session_ended_from_the_sessions_list_is_not_live()
    {
        AddToken(_subjectId, "ended");
        AddToken(_subjectId, "ended");

        await _repository.RevokeSessionForSubjectAsync(_subjectId, "ended", "Revoked by user");

        (await IsLiveAsync("ended")).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_whose_chain_reuse_detection_revoked_is_not_live()
    {
        AddToken(_subjectId, "reused", revokedAt: DateTime.UtcNow.AddMinutes(-5));
        AddToken(_subjectId, "reused");

        await _repository.RevokeSessionForSubjectAsync(_subjectId, "reused", "Token reuse detected");

        (await IsLiveAsync("reused")).Should().BeFalse();
    }

    [Fact]
    public async Task No_session_of_a_subject_whose_every_token_was_revoked_is_live()
    {
        AddToken(_subjectId, "first");
        AddToken(_subjectId, "second");

        await _repository.RevokeAllForSubjectAsync(_subjectId, "Token reuse detected");

        (await IsLiveAsync("first")).Should().BeFalse();
        (await IsLiveAsync("second")).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_signed_out_of_is_not_live()
    {
        var current = AddToken(_subjectId, "signed-out");

        await _repository.RevokeAsync(current.Id, "User logout");

        (await IsLiveAsync("signed-out")).Should().BeFalse();
    }

    [Fact]
    public async Task Ending_every_other_session_leaves_the_current_one_live()
    {
        AddToken(_subjectId, "current");
        AddToken(_subjectId, "other");

        await _repository.RevokeOtherSessionsForSubjectAsync(_subjectId, "current", "Revoked by user (logout everywhere else)");

        (await IsLiveAsync("current")).Should().BeTrue();
        (await IsLiveAsync("other")).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_whose_token_expired_is_not_live()
    {
        AddToken(_subjectId, "expired", expiresAt: DateTime.UtcNow.AddMinutes(-1));

        (await IsLiveAsync("expired")).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_whose_token_expires_at_this_instant_is_not_live()
    {
        var now = DateTime.UtcNow;
        AddToken(_subjectId, "edge", expiresAt: now);

        (await _repository.HasLiveSessionAsync(_subjectId, "edge", now)).Should().BeFalse();
        (await _repository.HasLiveSessionAsync(_subjectId, "edge", now.AddTicks(-1))).Should().BeTrue();
    }

    [Fact]
    public async Task A_rotated_session_is_live_through_its_successor()
    {
        AddToken(_subjectId, "rotated", revokedAt: DateTime.UtcNow);
        AddToken(_subjectId, "rotated");

        (await IsLiveAsync("rotated")).Should().BeTrue();
    }

    [Fact]
    public async Task A_legacy_chain_is_named_by_its_first_token_and_stays_live_once_rotated()
    {
        var legacy = AddToken(_subjectId, oidcSessionId: null);
        var sessionId = legacy.Id.ToString();

        (await IsLiveAsync(sessionId)).Should().BeTrue();

        legacy.RevokedAt = DateTime.UtcNow;
        _context.SaveChanges();
        AddToken(_subjectId, sessionId);

        (await IsLiveAsync(sessionId)).Should().BeTrue();
    }

    [Fact]
    public async Task Another_subjects_session_of_the_same_name_does_not_count()
    {
        AddToken(_otherSubjectId, "shared");

        (await IsLiveAsync("shared")).Should().BeFalse();
        (await IsLiveAsync("shared", _otherSubjectId)).Should().BeTrue();
    }

    #endregion
}
