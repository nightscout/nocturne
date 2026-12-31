using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Xunit;
using static Nocturne.API.Tests.Migration.MigrationJobHarness;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// An imported access token gets the permissions the source gives its roles. The source's role list is
/// the only word on them, so an import that cannot read it stores no token and says why.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationTokenRoleTests
{
    private const string RolesPath = "/api/v2/authorization/roles";

    private const string Subjects = """
        [
          {"_id":"a","name":"Admin","roles":["admin"],"accessToken":"admin-0000000000000001"},
          {"_id":"b","name":"Custom","roles":["logger"],"accessToken":"custom-0000000000000002"},
          {"_id":"c","name":"Mixed","roles":["readable","logger"],"accessToken":"mixed-0000000000000003"}
        ]
        """;

    private static HttpMessageHandler Source(Func<HttpResponseMessage> roles, string subjects = Subjects) =>
        new RoutedNightscout(path => path switch
        {
            RolesPath => roles(),
            "/api/v2/authorization/subjects" => Json(HttpStatusCode.OK, subjects),
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            _ => Json(HttpStatusCode.NotFound),
        });

    private static async Task<Dictionary<string, List<string>>> TokensAsync(IServiceProvider provider)
    {
        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        return await db.OAuthGrants.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(g => g.Label!, g => g.Scopes);
    }

    /// <summary>
    /// The instance's own <c>admin</c> and <c>readable</c>, wider than what a source may mean by them, and roles
    /// that <see cref="A_token_keeps_its_role_names_only_when_they_mean_the_same_here"/> names.
    /// </summary>
    private static async Task SeedLocalRolesAsync(IServiceProvider provider)
    {
        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        db.Roles.AddRange(
            new() { Id = Guid.CreateVersion7(), Name = "admin", Permissions = ["*"] },
            new() { Id = Guid.CreateVersion7(), Name = "readable", Permissions = ["*:*:read"] },
            new() { Id = Guid.CreateVersion7(), Name = "writer", Permissions = ["api:treatments:*"] },
            new() { Id = Guid.CreateVersion7(), Name = "api:*", Permissions = ["api:entries:read"] },
            new() { Id = Guid.CreateVersion7(), Name = "denied", Permissions = [] });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "[]", MigrationFailureCause.Status, null)]
    [InlineData(HttpStatusCode.NotFound, "[]", MigrationFailureCause.Status, null)]
    [InlineData(HttpStatusCode.OK, "<html>", MigrationFailureCause.Internal, null)]
    [InlineData(HttpStatusCode.Forbidden, "[]", null, MigrationSkipCause.NeedsAdminSecret)]
    [InlineData(HttpStatusCode.Unauthorized, "[]", null, MigrationSkipCause.NeedsAdminSecret)]
    public async Task No_token_is_stored_without_the_sources_roles_and_the_step_says_why(
        HttpStatusCode status, string body, MigrationFailureCause? failure, MigrationSkipCause? skip)
    {
        await using var provider = BuildProvider(Source(() => Json(status, body)));
        await SeedLocalRolesAsync(provider);

        var run = await RunAsync(provider, "subjects", "entries");

        (await TokensAsync(provider)).Should().BeEmpty();
        run.State.Should().Be(MigrationJobState.Completed, "the other data is still imported");
        run.HasUnimportedCollections.Should().BeTrue();
        run.CollectionProgress["subjects"].FailureCause.Should().Be(failure);
        run.CollectionProgress["subjects"].SkipCause.Should().Be(skip);
        run.CollectionProgress["entries"].IsComplete.Should().BeTrue();
        run.CollectionProgress["entries"].FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_role_list_that_times_out_is_a_source_that_cannot_be_reached()
    {
        await using var provider = BuildProvider(Source(() => throw new TaskCanceledException("timeout")));
        await SeedLocalRolesAsync(provider);

        var run = await RunAsync(provider, "subjects");

        (await TokensAsync(provider)).Should().BeEmpty();
        run.State.Should().Be(MigrationJobState.Failed);
        run.CollectionProgress["subjects"].FailureCause.Should().Be(MigrationFailureCause.Unreachable);
    }

    [Fact]
    public async Task A_cancellation_stops_the_read_of_the_roles()
    {
        MigrationJob? job = null;
        await using var provider = BuildProvider(Source(() =>
        {
            job!.Cancel();
            throw new TaskCanceledException();
        }));
        await SeedLocalRolesAsync(provider);

        var run = await RunAsync(provider, created => job = created, ["subjects"]);

        (await TokensAsync(provider)).Should().BeEmpty();
        run.State.Should().Be(MigrationJobState.Cancelled);
        run.CollectionProgress["subjects"].FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_token_gets_what_the_source_gives_its_roles_and_nothing_for_a_role_it_does_not_define()
    {
        await using var provider = BuildProvider(Source(() => Json(HttpStatusCode.OK, """
            [
              {"name":"logger","permissions":["api:entries:read"]},
              {"name":"logger","permissions":["*"]}
            ]
            """)));
        await SeedLocalRolesAsync(provider);

        await RunAsync(provider, "subjects");

        var tokens = await TokensAsync(provider);
        tokens.Keys.Should().BeEquivalentTo(["Custom", "Mixed"], "the source no longer defines admin");
        tokens.Values.Should().AllSatisfy(scopes => scopes.Should().Equal(Scope.GlucoseRead));
    }

    [Theory]
    [InlineData("""["*:*:read"]""", """["readable"]""", true)]
    [InlineData("""["*:*:read"]""", """["readable","readable"]""", true)]
    [InlineData("""["*"]""", """["admin","readable"]""", true)]
    [InlineData("""["*:*:read"]""", """["readable","denied"]""", true)]
    [InlineData("""["*:*:read"]""", """["writer"]""", true)]
    [InlineData("""["*:*:read"]""", """["api:*"]""", false)]
    [InlineData("""["api:entries:read"]""", """["readable"]""", false)]
    [InlineData("""["*:*:read","api:treatments:create"]""", """["readable"]""", false)]
    [InlineData("""["*:*:read"]""", """["readable","unknown"]""", false)]
    public async Task A_token_keeps_its_role_names_only_when_they_mean_the_same_here(
        string readableOnSource, string roles, bool kept)
    {
        await using var provider = BuildProvider(Source(
            () => Json(HttpStatusCode.OK, $$"""
                [
                  {"name":"admin","permissions":["*"]},
                  {"name":"readable","permissions":{{readableOnSource}}},
                  {"name":"writer","permissions":["api:treatments:read","api:treatments:create"]},
                  {"name":"api:*","permissions":["api:entries:read"]}
                ]
                """),
            subjects: $$"""[{"_id":"a","name":"Tablet","roles":{{roles}},"accessToken":"tablet-0000000000000001"}]"""));
        await SeedLocalRolesAsync(provider);

        await RunAsync(provider, "subjects");

        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        var grant = await db.OAuthGrants.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        grant.RoleNames.Should().BeEquivalentTo(kept ? System.Text.Json.JsonSerializer.Deserialize<string[]>(roles) : null);
    }

    [Fact]
    public async Task A_role_whose_permission_is_text_counts_and_one_with_none_blocks_no_other()
    {
        await using var provider = BuildProvider(Source(() => Json(HttpStatusCode.OK, """
            [{"name":"logger","permissions":"api:entries:read"},{"name":"readable"},{"name":"admin","permissions":null}]
            """)));

        var run = await RunAsync(provider, "subjects");

        run.CollectionProgress["subjects"].FailureCause.Should().BeNull();
        var tokens = await TokensAsync(provider);
        tokens.Keys.Should().BeEquivalentTo(["Custom", "Mixed"]);
        tokens.Values.Should().AllSatisfy(scopes => scopes.Should().Equal(Scope.GlucoseRead));
    }

    [Fact]
    public async Task A_source_with_no_tokens_needs_no_roles()
    {
        await using var provider = BuildProvider(
            Source(() => Json(HttpStatusCode.InternalServerError), subjects: "[]"));

        var run = await RunAsync(provider, "subjects");

        run.State.Should().Be(MigrationJobState.Completed);
        run.CollectionProgress["subjects"].FailureCause.Should().BeNull();
    }
}
