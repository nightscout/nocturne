using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.API.Services.Platform.Releases;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class ReleaseNoticesIntegrationTests : ApiIntegrationTestBase
{
    public ReleaseNoticesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task TheAppRoleClaimsANoticeOncePerOwner()
    {
        var ledger = Fixture.Services.GetRequiredService<IOwnerNoticeLedger>();
        var version = $"9.9.{Random.Shared.Next(1_000_000)}";
        var tenant = Fixture.TenantId;
        var owner = Guid.NewGuid();

        (await ledger.TryClaimAsync(ReleaseNoticeJob.AvailableKind, version, tenant, owner, CancellationToken.None)).Should().BeTrue();
        (await ledger.TryClaimAsync(ReleaseNoticeJob.AvailableKind, version, tenant, owner, CancellationToken.None)).Should().BeFalse();
        (await ledger.TryClaimAsync(ReleaseNoticeJob.InstalledKind, version, tenant, owner, CancellationToken.None)).Should().BeTrue();
        (await ledger.TryClaimAsync(ReleaseNoticeJob.AvailableKind, version, tenant, Guid.NewGuid(), CancellationToken.None)).Should().BeTrue();

        await ledger.ReleaseAsync(ReleaseNoticeJob.AvailableKind, version, tenant, owner, CancellationToken.None);
        (await ledger.TryClaimAsync(ReleaseNoticeJob.AvailableKind, version, tenant, owner, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task TheAppRoleReadsWhetherAnOwnerHasHadANoticeOfAKind()
    {
        var ledger = Fixture.Services.GetRequiredService<IOwnerNoticeLedger>();
        var version = $"9.9.{Random.Shared.Next(1_000_000)}";
        var tenant = Fixture.TenantId;
        var owner = Guid.NewGuid();
        string[] releaseKinds = [ReleaseNoticeJob.InstalledKind, ReleaseNoticeJob.AvailableKind];

        (await ledger.HasAnyAsync(releaseKinds, tenant, owner, CancellationToken.None)).Should().BeFalse();

        await ledger.TryClaimAsync(InstanceKeyChangeService.TenantKind, version, tenant, owner, CancellationToken.None);
        (await ledger.HasAnyAsync(releaseKinds, tenant, owner, CancellationToken.None)).Should().BeFalse("another kind is not a release notice");

        await ledger.TryClaimAsync(ReleaseNoticeJob.AvailableKind, version, tenant, owner, CancellationToken.None);
        (await ledger.HasAnyAsync(releaseKinds, tenant, owner, CancellationToken.None)).Should().BeTrue();
        (await ledger.HasAnyAsync(releaseKinds, Guid.NewGuid(), owner, CancellationToken.None)).Should().BeFalse("the record is per tenant");
    }

    [Fact]
    public async Task TheOwnerReadsTheReleaseStatus()
    {
        var response = await AuthenticatedClient.GetAsync("/api/v4/releases/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<ReleaseStatusDto>();
        status!.IsReleaseBuild.Should().BeFalse("a test build is not stamped from a release tag");
        status.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task AnAnonymousCallerCannotReadTheReleaseStatus()
    {
        var response = await ApiClient.GetAsync("/api/v4/releases/status");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }
}
