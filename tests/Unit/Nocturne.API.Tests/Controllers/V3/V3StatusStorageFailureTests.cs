using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Nightscout v15.0.9 answers 500 and <c>STORAGE_ERROR</c> on <c>/api/v3/status</c> and <c>/api/v3/version</c>
/// when it cannot read its storage version. Runs alone because the version is cached for the process.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
[Trait("Category", "Unit")]
public class V3StatusStorageFailureTests : IClassFixture<V3StatusStorageFailureTests.PlatformFailingFactory>
{
    private readonly HttpClient _client;

    public V3StatusStorageFailureTests(PlatformFailingFactory factory)
    {
        _client = factory.CreateClient();
        _client.DefaultRequestHeaders.Add("Accept", "application/json");
        _client.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
        factory.FailPlatformReads = true;
    }

    [Theory]
    [InlineData("/api/v3/status")]
    [InlineData("/api/v3/version")]
    public async Task AColdStorageVersionThatCannotBeRead_Answers500WithTheStorageErrorEnvelope(string route)
    {
        var previous = PostgresVersionCache.Swap(null);
        try
        {
            var response = await _client.GetAsync(route);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await response.Content.ReadAsStringAsync()).Should().Be("""{"status":500,"message":"Database error"}""");
            PostgresVersionCache.Current.Should().BeNull();
        }
        finally
        {
            PostgresVersionCache.Swap(previous);
        }
    }

    public sealed class PlatformFailingFactory : GoldenFileWebAppFactory
    {
        public bool FailPlatformReads { get; set; }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            base.ConfigureTestServices(services);
            services.AddTransient<INocturneDbContextFactory>(sp =>
                new PlatformFailingContexts(sp.GetRequiredService<NocturneDbContextFactory>(), () => FailPlatformReads));
        }
    }

    private sealed class PlatformFailingContexts(INocturneDbContextFactory inner, Func<bool> failPlatform) : INocturneDbContextFactory
    {
        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) => inner.CreateAsync(ct);

        public ValueTask<NocturneDbContext> CreateForTenantAsync(Guid tenantId, CancellationToken ct = default) =>
            inner.CreateForTenantAsync(tenantId, ct);

        public ValueTask<NocturneDbContext> CreateForSubjectAsync(Guid subjectId, CancellationToken ct = default) =>
            inner.CreateForSubjectAsync(subjectId, ct);

        public ValueTask<NocturneDbContext> CreatePlatformAsync(CancellationToken ct = default) =>
            failPlatform() ? throw new InvalidOperationException("storage unreachable") : inner.CreatePlatformAsync(ct);

        public ValueTask<NocturneDbContext> CreateSystemPinnedAsync(Guid tenantId, CancellationToken ct = default) =>
            inner.CreateSystemPinnedAsync(tenantId, ct);
    }
}
