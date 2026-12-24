using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="ISubjectRepository.TakeUnclaimedOidcIdentityAsync"/> on PostgreSQL as the runtime role, when
/// its commit reports failure: the take is answered by whether the commit landed.
/// </summary>
[Trait("Category", "Integration")]
public class TakeUnclaimedIdentityCommitPostgresTests(TakeUnclaimedIdentityCommitPostgresTests.Database database)
    : IClassFixture<TakeUnclaimedIdentityCommitPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("take_unclaimed_commit");

    private sealed record Scene(Guid Holder, Guid Identity, string ExternalId, Guid Taker);

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private SubjectRepository Subjects() =>
        new(new SuppliedContextFactory(Context), AccountLinkRoutes.Off, time: TimeProvider.System);

    /// <summary>Takes as the runtime does, retrying the fault one of <paramref name="interceptors"/> throws.</summary>
    private SubjectRepository Retrying(params IInterceptor[] interceptors) =>
        new(
            new SuppliedContextFactory(() => TestContexts.Context(
                database.AppConnectionString, null, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))),
            AccountLinkRoutes.Off,
            time: TimeProvider.System);

    private async Task<Scene> SceneAsync()
    {
        var provider = Guid.CreateVersion7();
        var issuer = $"https://{provider:N}.example";
        await using (var db = TestContexts.Context(database.MigratorConnectionString))
        {
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = provider,
                Name = "Keycloak",
                IssuerUrl = issuer,
                ClientId = "nocturne",
                IsEnabled = true,
            });
            await db.SaveChangesAsync(Ct);
        }

        var holder = await Subjects().CreateAsync(new NewSubject("holder"), Ct);
        var externalId = $"ext-{holder:N}";
        var identity = await Subjects().AddOidcIdentityAsync(
            new NewSubjectOidcIdentity(holder, provider, externalId, issuer, null, DateTime.UtcNow), Ct);
        return new Scene(holder, identity, externalId, await Subjects().CreateAsync(new NewSubject("taker"), Ct));
    }

    private async Task<SubjectOidcIdentityEntity> LinkAsync(Scene scene)
    {
        await using var db = Context();
        return await db.SubjectOidcIdentities.AsNoTracking().SingleAsync(o => o.OidcSubjectId == scene.ExternalId, Ct);
    }

    private async Task<int> LinkedRowsAsync(Guid subject)
    {
        await using var db = Context();
        return await db.AuthAuditLog.CountAsync(
            a => a.EventType == AuthAuditEventType.OidcIdentityLinked && a.TargetSubjectId == subject, Ct);
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_take_whose_commit_reports_failure_links_once_and_answers_with_the_link(TransactionFault at)
    {
        var scene = await SceneAsync();
        var fault = new FirstTransactionFault(at);

        var taken = await Retrying(fault).TakeUnclaimedOidcIdentityAsync(scene.Identity, scene.Taker, null, Ct);

        fault.Fired.Should().BeTrue();
        var link = await LinkAsync(scene);
        link.SubjectId.Should().Be(scene.Taker);
        taken.Should().Be(link.Id);
        (await LinkedRowsAsync(scene.Taker)).Should().Be(1);
        await using var db = Context();
        (await db.Subjects.AnyAsync(s => s.Id == scene.Holder, Ct)).Should().BeFalse();
    }

    /// <summary>Under a weaker level, a session stored for the holder after the check would go with the holder's account.</summary>
    [Fact]
    public async Task Each_attempt_of_a_take_is_serializable()
    {
        var scene = await SceneAsync();
        var levels = new RecordedIsolationLevels();

        await Retrying(new FirstTransactionFault(TransactionFault.BeforeCommit), levels)
            .TakeUnclaimedOidcIdentityAsync(scene.Identity, scene.Taker, null, Ct);

        levels.Started.Should().HaveCount(2).And.OnlyContain(level => level == IsolationLevel.Serializable);
    }

    private sealed class RecordedIsolationLevels : DbTransactionInterceptor
    {
        public List<IsolationLevel> Started { get; } = [];

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Started.Add(eventData.IsolationLevel);
            return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task A_retry_refuses_a_link_another_person_took_after_the_first_attempt_was_lost()
    {
        var scene = await SceneAsync();
        var other = await Subjects().CreateAsync(new NewSubject("other"), Ct);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);
        Guid? takenByOther = null;
        var otherTakesBeforeTheRetryReads = new BeforeStatement(
            command => fault.Fired && command.CommandText.Contains("subject_oidc_identities", StringComparison.Ordinal),
            times: 1,
            async () => takenByOther = await Subjects().TakeUnclaimedOidcIdentityAsync(scene.Identity, other, null, Ct),
            readers: true);

        var taken = await Retrying(fault, otherTakesBeforeTheRetryReads)
            .TakeUnclaimedOidcIdentityAsync(scene.Identity, scene.Taker, null, Ct);

        otherTakesBeforeTheRetryReads.Fired.Should().Be(1);
        takenByOther.Should().NotBeNull();
        taken.Should().BeNull();
        (await LinkAsync(scene)).SubjectId.Should().Be(other);
        (await LinkedRowsAsync(scene.Taker)).Should().Be(0);
        (await LinkedRowsAsync(other)).Should().Be(1);
    }
}
