using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="PendingIdentityLinkRepository"/> on PostgreSQL as the runtime role: an offer is
/// returned at most once, whether its consumers come one after another or all at once, and never
/// once it has expired.
/// </summary>
[Trait("Category", "Integration")]
public class PendingIdentityLinkRepositoryPostgresTests(PendingIdentityLinkRepositoryPostgresTests.Database database)
    : IClassFixture<PendingIdentityLinkRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("pending_identity_links");

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private SuppliedContextFactory Contexts() => new(Context);

    private PendingIdentityLinkRepository Links() => new(Contexts());

    private async Task<PendingIdentityLink> OfferAsync(DateTime expiresAt)
    {
        var subject = Guid.CreateVersion7();
        var provider = Guid.CreateVersion7();
        await using var db = await Contexts().CreatePlatformAsync();
        db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Member" });
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = provider, Name = "GitHub", IssuerUrl = $"https://github.example/{provider:N}", ClientId = "c",
        });
        await db.SaveChangesAsync();
        return new PendingIdentityLink(
            subject, provider, "github-42", $"https://github.example/{provider:N}", "member@example.test",
            BoundTenantId: null, DateTime.UtcNow, expiresAt);
    }

    [Fact]
    public async Task An_offer_is_returned_once()
    {
        var link = await OfferAsync(DateTime.UtcNow.AddMinutes(15));
        var id = await Links().CreateAsync(link, default);

        var first = await Links().ConsumeAsync(id, DateTime.UtcNow, default);
        var second = await Links().ConsumeAsync(id, DateTime.UtcNow, default);

        first.Should().NotBeNull();
        first!.SubjectId.Should().Be(link.SubjectId);
        first.OidcSubjectId.Should().Be("github-42");
        second.Should().BeNull();
    }

    [Fact]
    public async Task Of_many_consumers_of_one_offer_at_once_exactly_one_gets_it()
    {
        var id = await Links().CreateAsync(await OfferAsync(DateTime.UtcNow.AddMinutes(15)), default);
        using var start = new ManualResetEventSlim();

        var consumers = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await Links().ConsumeAsync(id, DateTime.UtcNow, default);
        })).ToList();
        start.Set();

        (await Task.WhenAll(consumers)).Count(link => link is not null).Should().Be(1);
    }

    [Fact]
    public async Task An_expired_offer_is_not_returned_and_the_sweep_removes_it()
    {
        var expiresAt = DateTime.UtcNow.AddMinutes(-1);
        var id = await Links().CreateAsync(await OfferAsync(expiresAt), default);

        (await Links().ConsumeAsync(id, DateTime.UtcNow, default)).Should().BeNull();
        (await Links().DeleteExpiredAsync(DateTime.UtcNow, batchSize: 100, default)).Should().BeGreaterThanOrEqualTo(1);

        await using var db = await Contexts().CreatePlatformAsync();
        (await db.PendingIdentityLinks.AsNoTracking().AnyAsync(l => l.Id == id)).Should().BeFalse();
    }
}
