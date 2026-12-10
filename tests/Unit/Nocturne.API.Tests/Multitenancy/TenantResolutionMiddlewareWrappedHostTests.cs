using Microsoft.AspNetCore.Http;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Tests.Multitenancy;

/// <summary>
/// The public year-in-review host <c>wrapped.{baseDomain}</c> serves only its own endpoints, as no tenant, no share
/// and no caller, and those endpoints answer on no other host.
/// </summary>
public sealed class TenantResolutionMiddlewareWrappedHostTests : TenantResolutionMiddlewareTestBase
{
    private const string Token = "k7m2q9x4r3wtab12";
    private const string ShareToken = "k7m2q9x4r3wt";

    public TenantResolutionMiddlewareWrappedHostTests() => SeedTenant(new TenantEntity
    {
        Slug = "acme",
        DisplayName = "Acme",
        ShareToken = CredentialHash.ShareToken(ShareToken),
        ShareTokenSetAt = DateTime.UtcNow,
    });

    private string WrappedHost => $"wrapped.{BaseDomain}";

    [Theory]
    [InlineData("/api/v4/public/wrapped/" + Token)]
    [InlineData("/api/v4/public/wrapped/" + Token + "/images/card")]
    [InlineData("/health")]
    public async Task ItsOwnEndpointsPassAsNoTenantAndNoShare(string path)
    {
        var (ctx, nextCalled) = await InvokeAsync(WrappedHost, path);

        nextCalled.Should().BeTrue();
        ctx.IsWrappedPublicAccess().Should().BeTrue();
        ctx.IsShareAccess().Should().BeFalse();
        ctx.Items.ContainsKey("TenantContext").Should().BeFalse();
        Resolve<ITenantAccessor>(ctx).IsResolved.Should().BeFalse();
        Resolve<ICategoryReadContext>(ctx).IsShare.Should().BeFalse();
    }

    [Fact]
    public async Task AHeadOfItsOwnEndpointPasses()
    {
        var (_, nextCalled) = await InvokeAsync(WrappedHost, "/api/v4/public/wrapped/" + Token + "/images/preview", HttpMethods.Head);

        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/v4/entries", "GET")]
    [InlineData("/api/v1/status", "GET")]
    [InlineData("/api/v4/wrapped/links", "GET")]
    [InlineData("/api/v4/me", "GET")]
    [InlineData("/", "GET")]
    [InlineData("/api/v4/public/wrapped/" + Token, "POST")]
    [InlineData("/api/v4/public/wrapped/" + Token, "DELETE")]
    public async Task EveryOtherRequestIsA404(string path, string method)
    {
        var (ctx, nextCalled) = await InvokeAsync(WrappedHost, path, method);

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ctx.IsWrappedPublicAccess().Should().BeFalse();
    }

    [Theory]
    [InlineData("acme.nocturne.run")]
    [InlineData(ShareToken + ".share.nocturne.run")]
    [InlineData("nocturne.run")]
    public async Task ItsEndpointsAre404OnEveryOtherHost(string host)
    {
        var (ctx, nextCalled) = await InvokeAsync(host, "/api/v4/public/wrapped/" + Token);

        nextCalled.Should().BeFalse();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ctx.IsWrappedPublicAccess().Should().BeFalse();
    }

    [Fact]
    public async Task TheHostIsMatchedWhateverItsCase()
    {
        var (ctx, nextCalled) = await InvokeAsync($"WRAPPED.{BaseDomain}", "/api/v4/public/wrapped/" + Token);

        nextCalled.Should().BeTrue();
        ctx.IsWrappedPublicAccess().Should().BeTrue();
    }
}
