using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The config sync against real Postgres, where <c>ix_oidc_providers_issuer_url</c> is enforced:
/// a configured provider whose issuer matches a stored row keeps that row, its id and its linked
/// identities, whatever the row's slash or padding.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class OidcProviderConfigSyncPostgresTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly RlsCompletenessFixture _fx;

    public OidcProviderConfigSyncPostgresTests(RlsCompletenessFixture fx) => _fx = fx;

    private static string NewIssuer() => $"https://sync-{Guid.NewGuid():N}.example";

    private OidcProviderRepository Repository(NocturneDbContext db) => new(db.AsFactory());

    private NocturneDbContext Context() => TestContexts.Context(_fx.AppConnectionString);

    private static NewOidcProvider Configured(Guid id, string issuer) =>
        new("Sync IdP", "oidc", issuer, "nocturne", Id: id, Scopes: ["openid"], DefaultRoles: []);

    private async Task<IReadOnlyDictionary<string, Guid>> SyncAsync(params NewOidcProvider[] providers)
    {
        await using var db = Context();
        return await Repository(db).SyncConfiguredAsync(providers, Now, CancellationToken.None);
    }

    private async Task<Guid> LinkIdentityAsync(Guid providerId, string issuer)
    {
        await using var db = Context();
        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Linked" };
        db.Subjects.Add(subject);
        db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subject.Id,
            ProviderId = providerId,
            OidcSubjectId = "sub",
            Issuer = issuer,
            LinkedAt = Now,
        });
        await db.SaveChangesAsync();
        return subject.Id;
    }

    private async Task<List<OidcProviderEntity>> ProvidersOfAsync(string issuer)
    {
        await using var db = Context();
        return await db.OidcProviders.AsNoTracking().Where(p => p.IssuerUrl.Contains(issuer)).ToListAsync();
    }

    private async Task<List<Guid>> LinkedProvidersAsync(Guid subjectId)
    {
        await using var db = Context();
        return await db.SubjectOidcIdentities.AsNoTracking()
            .Where(i => i.SubjectId == subjectId).Select(i => i.ProviderId).ToListAsync();
    }

    [Theory]
    [InlineData("{0}")]
    [InlineData("{0}/")]
    [InlineData(" {0} ")]
    public async Task A_stored_row_with_another_id_and_the_same_issuer_is_kept_with_its_identities(string stored)
    {
        var issuer = NewIssuer();
        var oldId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(oldId, string.Format(stored, issuer)), CancellationToken.None);
        }
        var subject = await LinkIdentityAsync(oldId, issuer);

        var served = await SyncAsync(Configured(Guid.CreateVersion7(), issuer));

        served.Should().Equal(new Dictionary<string, Guid> { [issuer] = oldId });
        var rows = await ProvidersOfAsync(issuer);
        rows.Should().ContainSingle();
        rows[0].Id.Should().Be(oldId);
        rows[0].IssuerUrl.Should().Be(issuer);
        rows[0].IsEnabled.Should().BeTrue();
        (await LinkedProvidersAsync(subject)).Should().Equal(oldId);
    }

    [Fact]
    public async Task Toggling_the_slash_across_two_syncs_keeps_one_provider_and_its_identities()
    {
        var issuer = NewIssuer();
        var first = Guid.CreateVersion7();
        await SyncAsync(Configured(first, issuer));
        var subject = await LinkIdentityAsync(first, issuer);

        var slashed = await SyncAsync(Configured(Guid.CreateVersion7(), issuer + "/"));
        var plain = await SyncAsync(Configured(Guid.CreateVersion7(), issuer));

        slashed.Should().Equal(new Dictionary<string, Guid> { [issuer] = first });
        plain.Should().Equal(slashed);
        var rows = await ProvidersOfAsync(issuer);
        rows.Should().ContainSingle();
        rows[0].Id.Should().Be(first);
        rows[0].IsEnabled.Should().BeTrue();
        (await LinkedProvidersAsync(subject)).Should().Equal(first);
    }

    [Fact]
    public async Task A_provider_absent_from_the_config_is_still_disabled()
    {
        var kept = NewIssuer();
        var gone = NewIssuer();
        var goneId = Guid.CreateVersion7();
        await SyncAsync(Configured(Guid.CreateVersion7(), kept), Configured(goneId, gone));

        await SyncAsync(Configured(Guid.CreateVersion7(), kept + "/"));

        (await ProvidersOfAsync(kept)).Should().ContainSingle().Which.IsEnabled.Should().BeTrue();
        (await ProvidersOfAsync(gone)).Should().ContainSingle().Which.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_row_kept_by_id_is_not_also_taken_by_the_issuer_of_another_configured_provider()
    {
        var first = NewIssuer();
        var second = NewIssuer();
        var rowId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(rowId, second), CancellationToken.None);
        }
        var secondId = Guid.CreateVersion7();

        var served = await SyncAsync(Configured(rowId, first), Configured(secondId, second));

        served.Should().Equal(new Dictionary<string, Guid> { [first] = rowId, [second] = secondId });
        served.Values.Distinct().Should().HaveCount(2);
        (await ProvidersOfAsync(first)).Should().ContainSingle().Which.Id.Should().Be(rowId);
        (await ProvidersOfAsync(second)).Should().ContainSingle().Which.Id.Should().Be(secondId);
    }

    [Fact]
    public async Task With_a_plain_and_a_slashed_row_stored_the_plain_one_is_kept_and_the_slashed_one_is_disabled()
    {
        var issuer = NewIssuer();
        var plainId = Guid.CreateVersion7();
        var slashedId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(slashedId, issuer + "/"), CancellationToken.None);
            await Repository(db).CreateAsync(Configured(plainId, issuer), CancellationToken.None);
        }

        var served = await SyncAsync(Configured(Guid.CreateVersion7(), issuer));

        served.Should().Equal(new Dictionary<string, Guid> { [issuer] = plainId });
        var rows = (await ProvidersOfAsync(issuer)).ToDictionary(p => p.Id);
        rows.Should().HaveCount(2);
        rows[plainId].IssuerUrl.Should().Be(issuer);
        rows[plainId].IsEnabled.Should().BeTrue();
        rows[slashedId].IssuerUrl.Should().Be(issuer + "/");
        rows[slashedId].IsEnabled.Should().BeFalse();
    }
}
