using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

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

    [Fact]
    public async Task Two_first_syncs_at_once_both_succeed_and_leave_one_row()
    {
        var issuer = NewIssuer();
        var id = Guid.CreateVersion7();
        Task<IReadOnlyDictionary<string, Guid>> first, second;
        {
            await using var holder = Context();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await holder.LockOidcConfigSyncAsync(CancellationToken.None);

            first = Task.Run(() => SyncAsync(Configured(id, issuer)));
            second = Task.Run(() => SyncAsync(Configured(id, issuer)));
            await WaitForSyncsWaitingOnTheLockAsync(holder, 2);
            await transaction.CommitAsync();
        }

        var served = await Task.WhenAll(first, second);

        served.Should().AllSatisfy(ids => ids.Should().Equal(new Dictionary<string, Guid> { [issuer] = id }));
        (await ProvidersOfAsync(issuer)).Should().ContainSingle().Which.Id.Should().Be(id);
    }

    private static async Task WaitForSyncsWaitingOnTheLockAsync(NocturneDbContext db, int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await db.Database
                .SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND classid = {OidcConfigSyncLock.Class} AND NOT granted")
                .SingleAsync();
            if (waiting >= expected)
                return;
            await Task.Delay(50);
        }

        throw new TimeoutException("The syncs did not queue on the config sync lock.");
    }

    [Fact]
    public async Task A_kept_row_that_would_take_the_issuer_of_a_row_not_kept_keeps_its_issuer_and_is_logged()
    {
        var issuerA = NewIssuer();
        var issuerB = NewIssuer();
        var keptId = Guid.CreateVersion7();
        var heldId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(keptId, issuerB), CancellationToken.None);
            await Repository(db).CreateAsync(Configured(heldId, issuerA), CancellationToken.None);
        }
        var logger = new ListLogger<OidcProviderRepository>();
        IReadOnlyDictionary<string, Guid> served;
        {
            await using var db = Context();
            served = await new OidcProviderRepository(db.AsFactory(), logger)
                .SyncConfiguredAsync([Configured(keptId, issuerA)], Now, CancellationToken.None);
        }

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = keptId });
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Should().Match<OidcProviderEntity>(
            p => p.Id == keptId && p.IssuerUrl == issuerB && p.IsEnabled);
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(heldId);
        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain(keptId.ToString()).And.Contain(heldId.ToString()).And.Contain(issuerA);
    }

    private async Task<(IReadOnlyDictionary<string, Guid> Served, ListLogger<OidcProviderRepository> Log)> SyncLoggedAsync(
        params NewOidcProvider[] providers)
    {
        var logger = new ListLogger<OidcProviderRepository>();
        await using var db = Context();
        var served = await new OidcProviderRepository(db.AsFactory(), logger)
            .SyncConfiguredAsync(providers, Now, CancellationToken.None);
        return (served, logger);
    }

    private static NewOidcProvider[] InOrder(bool reversed, params NewOidcProvider[] providers) =>
        reversed ? [.. providers.Reverse()] : providers;

    private async Task CreateAsync(params (Guid Id, string Issuer)[] rows)
    {
        await using var db = Context();
        foreach (var (id, issuer) in rows)
            await Repository(db).CreateAsync(Configured(id, issuer), CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_skipped_rewrite_does_not_let_another_configured_provider_take_the_issuer_the_row_keeps(bool reversed)
    {
        var issuerA = NewIssuer();
        var issuerB = NewIssuer();
        var keptId = Guid.CreateVersion7();
        var heldId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(keptId, issuerB), CancellationToken.None);
            await Repository(db).CreateAsync(Configured(heldId, issuerA), CancellationToken.None);
        }

        var (served, log) = await SyncLoggedAsync(InOrder(reversed,
            Configured(keptId, issuerA), Configured(Guid.CreateVersion7(), issuerB)));

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = keptId });
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Id.Should().Be(keptId);
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(heldId);
        log.Errors.Should().HaveCount(2);
        log.Errors.Should().Contain(m => m.Contains(heldId.ToString()) && m.Contains(issuerA));
        log.Errors.Should().Contain(m => m.Contains(keptId.ToString()) && m.Contains(issuerB));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_kept_row_moved_off_an_issuer_lets_another_configured_provider_take_it_in_one_sync(bool reversed)
    {
        var issuerA = NewIssuer();
        var issuerB = NewIssuer();
        var keptId = Guid.CreateVersion7();
        {
            await using var db = Context();
            await Repository(db).CreateAsync(Configured(keptId, issuerB), CancellationToken.None);
        }
        var newId = Guid.CreateVersion7();

        var (served, log) = await SyncLoggedAsync(InOrder(reversed, Configured(keptId, issuerA), Configured(newId, issuerB)));

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = keptId, [issuerB] = newId });
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(keptId);
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Id.Should().Be(newId);
        log.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_kept_rows_each_moving_onto_the_issuer_the_other_leaves_both_move(bool reversed)
    {
        var (issuerA, issuerB, issuerC) = (NewIssuer(), NewIssuer(), NewIssuer());
        var (idA, idB) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await CreateAsync((idA, issuerB), (idB, issuerC));

        var (served, log) = await SyncLoggedAsync(InOrder(reversed, Configured(idA, issuerA), Configured(idB, issuerB)));

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = idA, [issuerB] = idB });
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(idA);
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Id.Should().Be(idB);
        (await ProvidersOfAsync(issuerC)).Should().BeEmpty();
        log.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_kept_rows_that_would_swap_issuers_both_keep_theirs_and_are_logged(bool reversed)
    {
        var (issuerA, issuerB) = (NewIssuer(), NewIssuer());
        var (idA, idB) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await CreateAsync((idA, issuerB), (idB, issuerA));

        var (served, log) = await SyncLoggedAsync(InOrder(reversed, Configured(idA, issuerA), Configured(idB, issuerB)));

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = idA, [issuerB] = idB });
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(idB);
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Id.Should().Be(idA);
        log.Errors.Should().HaveCount(2);
        log.Properties.Select(p => $"{p["Issuer"]} on {p["KeptId"]} held by {p["HolderId"]}").Should()
            .BeEquivalentTo($"{issuerA} on {idA} held by {idB}", $"{issuerB} on {idB} held by {idA}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Three_kept_rows_that_would_rotate_issuers_all_keep_theirs_and_are_logged(bool reversed)
    {
        var (issuerA, issuerB, issuerC) = (NewIssuer(), NewIssuer(), NewIssuer());
        var (idA, idB, idC) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await CreateAsync((idA, issuerB), (idB, issuerC), (idC, issuerA));

        var (served, log) = await SyncLoggedAsync(InOrder(reversed,
            Configured(idA, issuerA), Configured(idB, issuerB), Configured(idC, issuerC)));

        served.Should().Equal(new Dictionary<string, Guid> { [issuerA] = idA, [issuerB] = idB, [issuerC] = idC });
        (await ProvidersOfAsync(issuerA)).Should().ContainSingle().Which.Id.Should().Be(idC);
        (await ProvidersOfAsync(issuerB)).Should().ContainSingle().Which.Id.Should().Be(idA);
        (await ProvidersOfAsync(issuerC)).Should().ContainSingle().Which.Id.Should().Be(idB);
        log.Errors.Should().HaveCount(3);
        log.Properties.Select(p => $"{p["Issuer"]} on {p["KeptId"]} held by {p["HolderId"]}").Should().BeEquivalentTo(
            $"{issuerA} on {idA} held by {idC}", $"{issuerB} on {idB} held by {idA}", $"{issuerC} on {idC} held by {idB}");
    }

    private async Task<List<OidcProviderEntity>> RelayRowsAsync()
    {
        await using var db = Context();
        return await db.OidcProviders.AsNoTracking().Where(p => p.ProviderType == OidcProvider.NocturneRelayType).ToListAsync();
    }

    private async Task SaveRelayAsync(string issuer, string? clientId, bool enabled)
    {
        await using var db = Context();
        await Repository(db).SaveNocturneRelayAsync(issuer, clientId, enabled, Now, CancellationToken.None);
    }

    [Fact]
    public async Task The_relay_row_is_one_row_that_follows_the_issuer_the_client_id_and_the_offer()
    {
        var (issuerA, issuerB) = (NewIssuer(), NewIssuer());
        var (clientA, clientB) = (Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        try
        {
            await SaveRelayAsync(issuerA, clientA, enabled: true);
            var first = (await RelayRowsAsync()).Should().ContainSingle().Subject;
            first.Should().BeEquivalentTo(new { IssuerUrl = issuerA, ClientId = clientA, IsEnabled = true, ClientSecretEncrypted = (string?)null });

            await SaveRelayAsync(issuerB, clientB, enabled: true);
            var moved = (await RelayRowsAsync()).Should().ContainSingle().Subject;
            moved.Should().BeEquivalentTo(new { first.Id, IssuerUrl = issuerB, ClientId = clientB, IsEnabled = true });

            await SaveRelayAsync(issuerB, clientId: null, enabled: false);
            var off = (await RelayRowsAsync()).Should().ContainSingle().Subject;
            off.Should().BeEquivalentTo(new { first.Id, ClientId = clientB, IsEnabled = false },
                "a disconnected instance keeps the row and the identities on it");
        }
        finally
        {
            await using var db = Context();
            await db.OidcProviders.Where(p => p.ProviderType == OidcProvider.NocturneRelayType).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task No_relay_row_is_written_for_an_instance_that_never_offered_sign_in()
    {
        await SaveRelayAsync(NewIssuer(), clientId: null, enabled: false);

        (await RelayRowsAsync()).Should().BeEmpty();
    }
}
