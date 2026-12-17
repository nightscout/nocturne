using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="PendingIdentityLinkRepository"/> on PostgreSQL as the runtime role: of all the answers
/// to an offer, one after another or at once, exactly one ends it; an expired offer is never returned;
/// and an account that leaves the address it was matched by has no offers left.
/// </summary>
[Trait("Category", "Integration")]
public class PendingIdentityLinkRepositoryPostgresTests(PendingIdentityLinkRepositoryPostgresTests.Database database)
    : IClassFixture<PendingIdentityLinkRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("pending_identity_links");

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private SuppliedContextFactory Contexts() => new(Context);

    private PendingIdentityLinkRepository Links() => new(Contexts());

    private SubjectRepository Subjects() => new(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System);

    private async Task<PendingIdentityLink> LinkAsync(DateTime expiresAt)
    {
        var subject = Guid.CreateVersion7();
        var provider = Guid.CreateVersion7();
        var address = $"{subject:N}@example.test";
        await using var db = await Contexts().CreatePlatformAsync();
        var account = new SubjectEntity { Id = subject, Name = "Member" };
        account.SetEmail(address);
        account.ConfirmEmail(address, DateTime.UtcNow.AddDays(-1));
        db.Subjects.Add(account);
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = provider, Name = "GitHub", IssuerUrl = $"https://github.example/{provider:N}", ClientId = "c",
        });
        await db.SaveChangesAsync();
        return new PendingIdentityLink(
            subject, provider, "github-42", $"https://github.example/{provider:N}", address, new OidcAccountName("octocat", null),
            BoundTenantId: null, DateTime.UtcNow, expiresAt);
    }

    private async Task<bool> IsStoredAsync(Guid id)
    {
        await using var db = await Contexts().CreatePlatformAsync();
        return await db.PendingIdentityLinks.AsNoTracking().AnyAsync(l => l.Id == id);
    }

    [Fact]
    public async Task An_offer_is_read_until_it_is_deleted()
    {
        var link = await LinkAsync(DateTime.UtcNow.AddMinutes(15));
        var id = await Links().CreateAsync(link, default);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            var found = await Links().FindAsync(id, DateTime.UtcNow, default);
            found.Should().BeEquivalentTo(link, o => o
                .Using<DateTime>(c => c.Subject.Should().BeCloseTo(c.Expectation, TimeSpan.FromMilliseconds(1)))
                .WhenTypeIs<DateTime>());
        }

        (await Links().DeleteAsync(id, default)).Should().BeTrue();
        (await Links().DeleteAsync(id, default)).Should().BeFalse();
        (await Links().FindAsync(id, DateTime.UtcNow, default)).Should().BeNull();
    }

    [Fact]
    public async Task Of_many_answers_to_one_offer_at_once_exactly_one_ends_it()
    {
        var id = await Links().CreateAsync(await LinkAsync(DateTime.UtcNow.AddMinutes(15)), default);
        using var start = new ManualResetEventSlim();

        var answers = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await Links().DeleteAsync(id, default);
        })).ToList();
        start.Set();

        (await Task.WhenAll(answers)).Count(ended => ended).Should().Be(1);
    }

    [Fact]
    public async Task An_expired_offer_is_not_returned_and_the_sweep_removes_it()
    {
        var id = await Links().CreateAsync(await LinkAsync(DateTime.UtcNow.AddMinutes(-1)), default);

        (await Links().FindAsync(id, DateTime.UtcNow, default)).Should().BeNull();
        (await Links().DeleteExpiredAsync(DateTime.UtcNow, batchSize: 100, default)).Should().BeGreaterThanOrEqualTo(1);

        (await IsStoredAsync(id)).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_an_accounts_offers_leaves_anothers()
    {
        var link = await LinkAsync(DateTime.UtcNow.AddMinutes(15));
        var first = await Links().CreateAsync(link, default);
        var second = await Links().CreateAsync(link, default);
        var anothers = await Links().CreateAsync(await LinkAsync(DateTime.UtcNow.AddMinutes(15)), default);

        (await Links().DeleteForSubjectAsync(link.SubjectId, default)).Should().Be(2);

        (await IsStoredAsync(first)).Should().BeFalse();
        (await IsStoredAsync(second)).Should().BeFalse();
        (await IsStoredAsync(anothers)).Should().BeTrue();
    }

    public static TheoryData<string> AddressChanges => ["edit", "profile", "confirmation"];

    [Theory]
    [MemberData(nameof(AddressChanges))]
    public async Task An_account_that_changes_its_address_has_no_offers_left(string change)
    {
        var link = await LinkAsync(DateTime.UtcNow.AddMinutes(15));
        var id = await Links().CreateAsync(link, default);
        var subjects = Subjects();

        await ChangeAsync(subjects, link.SubjectId, change, link.Email);
        (await IsStoredAsync(id)).Should().BeTrue("the address is the same");

        await ChangeAsync(subjects, link.SubjectId, change, $"new-{link.SubjectId:N}@example.test");
        (await IsStoredAsync(id)).Should().BeFalse();
    }

    private static Task ChangeAsync(SubjectRepository subjects, Guid id, string change, string address) => change switch
    {
        "edit" => subjects.UpdateAsync(id, new SubjectEdit(Email: address), default),
        "profile" => subjects.UpdateProfileAsync(id, new SubjectProfile("Member", address, null), default),
        _ => subjects.SetConfirmedEmailAsync(id, address, DateTime.UtcNow, EmailReplacement.Any, default),
    };
}
