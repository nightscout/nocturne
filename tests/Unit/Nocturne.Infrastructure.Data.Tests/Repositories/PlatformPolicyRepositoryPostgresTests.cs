using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="PlatformPolicyRepository"/> on PostgreSQL: each switch round-trips, and an update that
/// names one switch leaves the other as it was saved.
/// </summary>
[Trait("Category", "Integration")]
public class PlatformPolicyRepositoryPostgresTests(PlatformPolicyRepositoryPostgresTests.Database database)
    : IClassFixture<PlatformPolicyRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("platform_policy_repo");

    private NocturneDbContext Context() =>
        TestContexts.Context(database.AppConnectionString);

    private PlatformPolicyRepository Policies() => new(new SuppliedContextFactory(Context), TimeProvider.System);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Both_switches_round_trip(bool allowOwnerSlugChange, bool restrictTeamCreation)
    {
        var saved = await Policies().UpdateAsync(new PlatformPolicyUpdate(allowOwnerSlugChange, restrictTeamCreation), default);

        var expected = new PlatformPolicy(allowOwnerSlugChange, restrictTeamCreation);
        saved.Should().Be(expected);
        (await Policies().GetAsync(default)).Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saving_the_slug_switch_alone_keeps_the_team_switch(bool restrictTeamCreation)
    {
        await Policies().UpdateAsync(new PlatformPolicyUpdate(false, restrictTeamCreation), default);

        await Policies().UpdateAsync(new PlatformPolicyUpdate(AllowOwnerSlugChange: true), default);

        (await Policies().GetAsync(default)).Should().Be(new PlatformPolicy(true, restrictTeamCreation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saving_the_team_switch_alone_keeps_the_slug_switch(bool allowOwnerSlugChange)
    {
        await Policies().UpdateAsync(new PlatformPolicyUpdate(allowOwnerSlugChange, false), default);

        await Policies().UpdateAsync(new PlatformPolicyUpdate(RestrictTeamCreationToAdmins: true), default);

        (await Policies().GetAsync(default)).Should().Be(new PlatformPolicy(allowOwnerSlugChange, true));
    }

    [Fact]
    public async Task Two_updates_of_different_switches_at_once_both_land()
    {
        await Policies().UpdateAsync(new PlatformPolicyUpdate(false, false), default);

        await Task.WhenAll(
            Policies().UpdateAsync(new PlatformPolicyUpdate(AllowOwnerSlugChange: true), default),
            Policies().UpdateAsync(new PlatformPolicyUpdate(RestrictTeamCreationToAdmins: true), default));

        (await Policies().GetAsync(default)).Should().Be(new PlatformPolicy(true, true));
    }

    [Theory]
    [InlineData(PeerPolicy.ListedOnly)]
    [InlineData(PeerPolicy.Off)]
    [InlineData(PeerPolicy.Open)]
    public async Task The_peer_policy_round_trips_and_an_update_that_does_not_name_it_keeps_it(PeerPolicy policy)
    {
        try
        {
            (await Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: policy), default)).PeerPolicy.Should().Be(policy);

            await Policies().UpdateAsync(new PlatformPolicyUpdate(AllowOwnerSlugChange: true), default);

            (await Policies().GetAsync(default)).PeerPolicy.Should().Be(policy);
        }
        finally
        {
            await Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Open), default);
        }
    }

    [Fact]
    public async Task Two_changes_at_once_each_report_the_policy_they_replaced()
    {
        try
        {
            for (var round = 0; round < 20; round++)
            {
                await Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Open), default);

                var changes = await Task.WhenAll(
                    Policies().ChangeAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.ListedOnly), default),
                    Policies().ChangeAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Off), default));

                var first = changes.Single(c => c.Before.PeerPolicy == PeerPolicy.Open);
                var second = changes.Single(c => c != first);
                second.Before.Should().Be(first.After, "the second change replaced what the first one wrote");
                (await Policies().GetAsync(default)).Should().Be(second.After);
            }
        }
        finally
        {
            await Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Open), default);
        }
    }

    /// <summary>
    /// The lock is spelt out here because processes of two versions exclude each other during an
    /// update only while it stays the same.
    /// </summary>
    [Fact]
    public async Task Only_a_change_of_the_peer_policy_waits_for_the_peer_lock_and_it_holds_no_row_meanwhile()
    {
        await Policies().UpdateAsync(new PlatformPolicyUpdate(false, false, PeerPolicy.Open), default);
        try
        {
            Task<PlatformPolicy> changing;
            await using (var holder = new NpgsqlConnection(database.AppConnectionString))
            {
                await holder.OpenAsync();
                await using var held = await holder.BeginTransactionAsync();
                await using (var hold = new NpgsqlCommand(
                    "SELECT pg_advisory_xact_lock(x'4E504144'::int, hashtext('peer-admission'))", holder, held))
                    await hold.ExecuteNonQueryAsync();

                changing = Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Off), default);
                await PostgresLockWaits.UntilBlockedByAsync(database.AppConnectionString, holder.ProcessID, changing);

                (await Policies().UpdateAsync(new PlatformPolicyUpdate(AllowOwnerSlugChange: true), default)
                        .WaitAsync(TimeSpan.FromSeconds(30)))
                    .Should().Be(new PlatformPolicy(true, false, PeerPolicy.Open));
            }

            (await changing).Should().Be(new PlatformPolicy(true, false, PeerPolicy.Off));
        }
        finally
        {
            await Policies().UpdateAsync(new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.Open), default);
        }
    }

    [Fact]
    public async Task A_policy_saved_without_a_peer_policy_is_open()
    {
        await using (var db = Context())
            await db.PlatformPolicy.ExecuteDeleteAsync();

        (await Policies().GetAsync(default)).PeerPolicy.Should().Be(PeerPolicy.Open);
        (await Policies().UpdateAsync(new PlatformPolicyUpdate(RestrictTeamCreationToAdmins: false), default))
            .PeerPolicy.Should().Be(PeerPolicy.Open);
    }
}
