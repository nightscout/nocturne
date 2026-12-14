using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A Nightscout migration stores free text as 15.0.9's storage purifier does, as a phone's upload
/// does: markup is stripped, and text that is not markup is kept.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationPurifiesFreeTextTests
{
    private const string Markup = "<script>x</script>Name";
    private const string NotMarkup = "BG < 70 & falling";

    private readonly Guid _tenantId = Guid.NewGuid();

    private static DocumentProcessingService Purifier() =>
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    private static Dictionary<string, string> Source(string collection, string document) =>
        new() { [$"/api/v1/{collection}.json"] = $"[{document}]" };

    [Theory]
    [InlineData(Markup, "Name")]
    [InlineData(NotMarkup, NotMarkup)]
    public async Task A_migrated_food_is_stored_purified(string sent, string stored)
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving(Source("food", $$"""
                {"_id":"65f0000000000000000000f1","name":"{{sent}}","category":"{{sent}}","type":"food","carbs":12}
                """.Replace("<", "\\u003c"))),
            processing: Purifier());

        var status = await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);

        status.CollectionProgress["food"].DocumentsFailed.Should().Be(0);
        using var scope = provider.CreateScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(_tenantId);
        var food = (await context.Foods.ToListAsync()).Should().ContainSingle().Subject;
        food.Name.Should().Be(stored);
        food.Category.Should().Be(stored);
    }

    [Theory]
    [InlineData(Markup, "Name")]
    [InlineData(NotMarkup, NotMarkup)]
    public async Task A_migrated_activity_is_decomposed_purified(string sent, string stored)
    {
        var pages = new List<Activity>();
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving(Source("activity", $$"""
                {"_id":"65f0000000000000000000b1","created_at":"2026-02-02T02:40:00Z","description":"{{sent}}","notes":"{{sent}}"}
                """.Replace("<", "\\u003c"))),
            activityPages: pages,
            processing: Purifier());

        var status = await MigrationJobHarness.RunAsync(provider, "activity");

        status.CollectionProgress["activity"].DocumentsFailed.Should().Be(0);
        pages.Should().ContainSingle().Which.Should().Match<Activity>(a => a.Description == stored && a.Notes == stored);
    }

    [Theory]
    [InlineData(Markup, "Name")]
    [InlineData(NotMarkup, NotMarkup)]
    public async Task A_migrated_profile_is_decomposed_purified(string sent, string stored)
    {
        Profile? written = null;
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving(Source("profile", $$"""
                {"_id":"65f0000000000000000000a1","defaultProfile":"{{sent}}","startDate":"2026-06-01T00:00:00.000Z",
                 "mills":1780272000000,"units":"mg/dl","store":{"Default":{"dia":3} } }
                """.Replace("<", "\\u003c"))),
            profileOutcome: profile =>
            {
                written = profile;
                return new InvalidatingDecomposition<Profile>();
            },
            processing: Purifier());

        await MigrationJobHarness.RunAsync(provider, "profile");

        written.Should().NotBeNull();
        written!.DefaultProfile.Should().Be(stored);
    }
}
