using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>The raw-SQL insert of a rejected upload, which bypasses the column cut of the entity.</summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class RejectedUploadRepositoryTests
{
    private readonly RlsCompletenessFixture _fx;

    public RejectedUploadRepositoryTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task A_source_over_the_column_length_is_cut_to_it_without_splitting_a_surrogate_pair()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = await _fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"rejected-{tenant:N}", "rejected-upload-test");
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var contexts = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();
        var repository = new RejectedUploadRepository(contexts, new TestAuditActor { AuthType = "ApiKey" });
        var length = RejectedUploadEntity.SourceColumnLength;
        var pairAcrossTheCut = new string('o', length - 1) + "\U0001F600" + "tail";

        await repository.UpsertAsync(
            new RejectedUpload
            {
                RecordType = "treatment",
                Identity = "pair-across-the-cut",
                Reason = "refused",
                Origin = pairAcrossTheCut,
                App = pairAcrossTheCut,
                Device = pairAcrossTheCut,
                LastSeenAt = DateTime.UtcNow,
            },
            CancellationToken.None);

        await using var db = await contexts.CreateAsync();
        var stored = db.RejectedUploads.Single();
        var expected = new string('o', length - 1);
        stored.Origin.Should().Be(expected);
        stored.App.Should().Be(expected);
        stored.Device.Should().Be(expected);
    }
}
