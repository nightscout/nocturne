using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Wrapped;

/// <summary>
/// A public year-in-review link against PostgreSQL as the runtime role, under FORCE ROW LEVEL SECURITY: the link,
/// its images and its route written from a tenant context, the anonymous read on <c>wrapped.{baseDomain}</c> that
/// carries no tenant, and a delete that removes the route and stops the read.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class WrappedPublicReadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    public override async Task DisposeAsync()
    {
        // The fixture's cleanup does not know these tables; the superuser is not bound by row level security.
        await using var conn = new NpgsqlConnection(await Fixture.GetConnectionStringAsync(ServiceNames.PostgreSql));
        await conn.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM wrapped_link_routes; DELETE FROM wrapped_link_images; DELETE FROM wrapped_links;");
        await base.DisposeAsync();
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.MidnightBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static WrappedSlide Slide(WrappedSlideKind kind) =>
        new() { Kind = kind, Chapter = WrappedCatalogue.Of(kind).Chapter, Seconds = WrappedCatalogue.Of(kind).Seconds };

    private static WrappedStory Story() => new()
    {
        Year = 2026,
        From = new DateOnly(2026, 1, 1),
        To = new DateOnly(2026, 12, 3),
        TimeZone = "Australia/Sydney",
        Unit = WrappedUnit.Mmol,
        RangeLowMgdl = 70,
        RangeHighMgdl = 180,
        Dots = [new WrappedDot(0, 600, 110)],
        Days = [new WrappedDay(0, new DateOnly(2026, 1, 1), 80, false, 0.9, 1000)],
        Slides =
        [
            Slide(WrappedSlideKind.Readings) with { Readings = new WrappedCountPayload(90000) },
            Slide(WrappedSlideKind.Crew) with
            {
                Crew = new WrappedCrewPayload([new WrappedPerson("Sam Sample")], 1, 4, new WrappedAlertHero("Sam Sample", 4, 60)),
            },
        ],
    };

    /// <summary>A scope of the API's own services with the fixture's tenant resolved, as a request to its host has.</summary>
    private AsyncServiceScope TenantScope()
    {
        var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        return scope;
    }

    private static WrappedLinkService Service(IServiceProvider scope)
    {
        var wrapped = new Mock<IWrappedService>();
        wrapped.Setup(w => w.GetStoryAsync(2026, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>())).ReturnsAsync(Story());
        return ActivatorUtilities.CreateInstance<WrappedLinkService>(scope, wrapped.Object);
    }

    private async Task<WrappedLinkDto> CreateAsync()
    {
        await using var scope = TenantScope();
        var made = await Service(scope.ServiceProvider).CreateAsync(
            WrappedLinkKind.Story, 2026, null, new WrappedLinkUploads(Png(1080, 1350), Png(1200, 630)),
            new WrappedCaller(Fixture.OwnerSubjectId, new HashSet<string> { Scope.ReportsRead, Scope.GlucoseRead }, true, false),
            maker: null, CancellationToken.None);
        made.Refusal.Should().BeNull();
        return made.Link!;
    }

    private HttpClient WrappedHostClient()
    {
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = Fixture.TenantHost.Replace(ApiIntegrationTestFixture.TenantSlug, "wrapped");
        return client;
    }

    private async Task<long> RoutesAsync()
    {
        await using var db = await Fixture.Services.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        return await db.WrappedLinkRoutes.LongCountAsync();
    }

    [Fact]
    public async Task ALinkWrittenFromItsTenantIsReadOnTheWrappedHostAndADeleteStopsIt()
    {
        var link = await CreateAsync();
        (await RoutesAsync()).Should().Be(1);
        var token = link.Url!.Split('/')[^1];
        using var client = WrappedHostClient();

        using (var read = await client.GetAsync($"/api/v4/public/wrapped/{token}"))
        {
            read.StatusCode.Should().Be(HttpStatusCode.OK);
            var served = (await read.Content.ReadFromJsonAsync<WrappedPublicLink>())!;
            served.Final.Should().BeTrue();
            served.Story!.TimeZone.Should().BeNull();
            served.Story.Slides.Single(s => s.Kind == WrappedSlideKind.Crew).Crew!.People.Should().BeEmpty();
        }
        using (var image = await client.GetAsync($"/api/v4/public/wrapped/{token}/images/preview"))
        {
            image.StatusCode.Should().Be(HttpStatusCode.OK);
            image.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        }

        await using (var other = await Fixture.Services.GetRequiredService<INocturneDbContextFactory>()
                         .CreateForTenantAsync(Guid.CreateVersion7()))
            (await other.WrappedLinks.CountAsync()).Should().Be(0, "row level security keeps the link to its tenant");

        await using (var scope = TenantScope())
            (await Service(scope.ServiceProvider).DeleteAsync(link.Id, Fixture.OwnerSubjectId, CancellationToken.None)).Should().BeTrue();

        (await RoutesAsync()).Should().Be(0);
        using (var gone = await client.GetAsync($"/api/v4/public/wrapped/{token}"))
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var goneImage = await client.GetAsync($"/api/v4/public/wrapped/{token}/images/preview"))
            goneImage.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ATokenIsReadOnNoOtherHost()
    {
        var link = await CreateAsync();

        using var tenantHost = await ApiClient.GetAsync($"/api/v4/public/wrapped/{link.Url!.Split('/')[^1]}");

        tenantHost.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
