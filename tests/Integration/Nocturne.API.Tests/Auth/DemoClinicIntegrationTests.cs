using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// The demo clinic over HTTP: provisioned beside the demo host, signed in to as the clinic persona on the host's host,
/// and read through the people overview the persona's team gives it.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class DemoClinicIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string HostSlug = "demo";

    private string BaseDomain => AuthTestHelpers.GetBaseDomain(Fixture.ApiClient);

    [Fact]
    public async Task The_persona_reads_every_person_of_the_clinic_and_both_groups()
    {
        await ProvisionAsync();
        using var persona = await PersonaClientAsync();

        var overview = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", new { });
        overview.StatusCode.Should().Be(HttpStatusCode.OK, await overview.Content.ReadAsStringAsync());
        var slugs = (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenants").EnumerateArray()
            .Select(t => t.GetProperty("slug").GetString()).ToList();
        var groups = await persona.GetFromJsonAsync<JsonElement>("/api/v4/me/tenants/overview/groups");

        slugs.Should().BeEquivalentTo([HostSlug, .. DemoClinic.People.Select(p => DemoClinic.SlugOf(HostSlug, p))]);
        slugs.Should().HaveCount(11);
        groups.EnumerateArray().Select(g => g.GetProperty("name").GetString())
            .Should().BeEquivalentTo([DemoClinic.Paediatrics, DemoClinic.MyList]);
    }

    [Fact]
    public async Task Only_the_personas_membership_of_John_is_limited_to_24_hours()
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();

        await using var conn = await OpenPostgresAsync();
        var limits = await conn.QueryAsync(
            """
            SELECT t.slug, m.limit_to_24_hours FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.subject_id = @persona
            """,
            r => (Slug: r.GetString(0), Limited: r.GetBoolean(1)),
            ("persona", personaId));

        limits.Should().HaveCount(11);
        limits.Where(l => l.Limited).Select(l => l.Slug).Should().Equal(DemoClinic.SlugOf(HostSlug, DemoClinic.People[0]));
        DemoClinic.People[0].DisplayName.Should().Be("John Limitedaccess");
    }

    [Fact]
    public async Task Each_persons_goals_are_seeded_once_in_their_owners_and_the_clinics_names_and_afresh_after_a_reset()
    {
        string Owned(string key, string field, string state)
        {
            var name = DemoClinic.People.Single(p => p.Key == key).DisplayName;
            return $"{key}:{field}:{state}:{name}:{name}";
        }
        string[] expected =
        [
            $"sam:timeInRangePercent:active:{DemoClinic.PersonaName}:Sam Steady",
            $"sam:cv:active:{DemoClinic.PersonaName}:Sam Steady",
            Owned("tom", "timeInRangePercent", "active"),
            Owned("lena", "timeBelow", "active"),
            Owned("liam", "timeInRangePercent", "reached"),
            Owned("liam", "timeInRangePercent", "active"),
            $"rory:timeAbove:proposed:{DemoClinic.PersonaName}:",
            Owned("paula", "timeBelow", "active"),
            Owned("katie", "mean", "active"),
            Owned("john", "timeInRangePercent", "active"),
        ];

        await ProvisionAsync();
        await ProvisionAsync();
        (await GoalRowsAsync()).Should().BeEquivalentTo(expected);
        var owners = await PersonOwnerIdsAsync();
        owners.Should().HaveCount(DemoClinic.People.Count);

        using (var admin = AdminClient())
        {
            var reset = await admin.PostAsync("/api/v4/admin/demo/reset", null);
            reset.StatusCode.Should().Be(HttpStatusCode.OK, await reset.Content.ReadAsStringAsync());
        }

        (await GoalRowsAsync()).Should().BeEquivalentTo(expected);
        (await PersonOwnerIdsAsync()).Should().HaveCount(DemoClinic.People.Count).And.NotIntersectWith(owners);
        await using var conn = await OpenPostgresAsync();
        foreach (var old in owners)
            (await conn.ScalarAsync<long>("SELECT count(*) FROM subjects WHERE id = @s", ("s", old))).Should().Be(0);
    }

    [Fact]
    public async Task A_second_provision_changes_nothing()
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();
        var first = await ClinicRowsAsync(personaId);

        await ProvisionAsync();

        (await PersonaIdAsync()).Should().Be(personaId);
        (await ClinicRowsAsync(personaId)).Should().BeEquivalentTo(first, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Two_first_provisions_at_once_make_one_clinic()
    {
        var hostId = await AuthTestHelpers.SeedTenantAsync(Fixture, HostSlug, "Nocturne Demo");
        long personasBefore;
        await using (var conn = await OpenPostgresAsync())
        {
            personasBefore = await PersonaCountAsync(conn);
            await conn.ExecuteAsync(
                """
                UPDATE tenants SET is_demo = true WHERE id = @host;
                INSERT INTO tenant_demo_config (tenant_id, access_mode, backfill_days, interval_minutes, reset_interval_minutes, kind)
                VALUES (@host, 'open', 30, 5, 0, 'host');
                """,
                ("host", hostId));
        }

        await Task.WhenAll(ProvisionClinicInScopeAsync(), ProvisionClinicInScopeAsync());

        await using var check = await OpenPostgresAsync();
        (await check.ScalarAsync<long>("SELECT count(*) FROM teams")).Should().Be(1);
        (await check.ScalarAsync<long>("SELECT count(*) FROM team_members")).Should().Be(1);
        (await PersonaCountAsync(check)).Should().Be(personasBefore + 1);
        var personaId = await PersonaIdAsync();
        (await check.ScalarAsync<long>("SELECT count(*) FROM people_views WHERE subject_id = @p", ("p", personaId)))
            .Should().Be(DemoClinicSeeds.Views.Count);
        (await check.ScalarAsync<long>("SELECT count(*) FROM flag_rules WHERE subject_id = @p", ("p", personaId)))
            .Should().Be(0, "the clinic's rules are its team's");
        (await check.ScalarAsync<long>("SELECT count(*) FROM flag_rules WHERE team_id = @t", ("t", await ClinicTeamIdAsync())))
            .Should().Be(DemoClinicSeeds.TeamRules.Count);
        (await check.ScalarAsync<long>("SELECT count(*) FROM tenant_members WHERE subject_id = @p", ("p", personaId)))
            .Should().Be(11);
    }

    [Fact]
    public async Task A_visitor_reset_returns_the_personas_views_to_their_seeds_drops_its_rules_and_keeps_its_sessions()
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();
        using var persona = await PersonaClientAsync();
        using (var scope = Fixture.Services.CreateScope())
        {
            var views = scope.ServiceProvider.GetRequiredService<IPeopleViewRepository>();
            var rules = scope.ServiceProvider.GetRequiredService<IFlagRuleRepository>();
            await views.CreateAsync(personaId, DemoClinicSeeds.Views[0] with { Name = "Visitor view" }, default);
            var seeded = (await views.GetOfSubjectAsync(personaId, default)).Single(v => v.Name == DemoClinicSeeds.Views[1].Name);
            await views.UpdateAsync(personaId, seeded.Id, DemoClinicSeeds.Views[1] with { Lens = PeopleLens.Review, ReviewDays = 14 }, default);
            await rules.CreateAsync(personaId, DemoClinicSeeds.TeamRules[0], default);
        }
        var teamRule = await SeedTeamRuleAsync(await ClinicTeamIdAsync());
        var sessionsBefore = await SessionCountAsync(personaId);

        using (var admin = AdminClient())
        {
            var reset = await admin.PostAsync("/api/v4/admin/demo/visitor-reset", null);
            reset.StatusCode.Should().Be(HttpStatusCode.NoContent, await reset.Content.ReadAsStringAsync());
        }

        using (var scope = Fixture.Services.CreateScope())
        {
            var views = await scope.ServiceProvider.GetRequiredService<IPeopleViewRepository>().GetOfSubjectAsync(personaId, default);
            var rules = await scope.ServiceProvider.GetRequiredService<IFlagRuleRepository>().GetOfSubjectAsync(personaId, default);
            views.Select(v => (v.Name, v.Lens, v.ReviewDays))
                .Should().BeEquivalentTo(DemoClinicSeeds.Views.Select(v => (v.Name, v.Lens, v.ReviewDays)));
            rules.Should().BeEmpty("a personal rule of the persona's is a seed of an earlier release");
        }
        (await PersonaIdAsync()).Should().Be(personaId);
        await using (var conn = await OpenPostgresAsync())
            (await conn.ScalarAsync<long>("SELECT count(*) FROM flag_rules WHERE id = @r", ("r", teamRule)))
                .Should().Be(1, "the team's own rules are not the persona's to lose");
        sessionsBefore.Should().BePositive();
        (await SessionCountAsync(personaId)).Should().Be(sessionsBefore);
        var overview = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", new { });
        overview.StatusCode.Should().Be(HttpStatusCode.OK, "a session issued before the visitor reset still works");
        (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenants").GetArrayLength().Should().Be(11);
    }

    [Fact]
    public async Task A_world_reset_keeps_nothing_of_the_clinic_and_leaves_what_a_fresh_provision_makes()
    {
        await ProvisionAsync();
        var fresh = await ClinicShapeAsync();
        var personaId = await PersonaIdAsync();
        using (await PersonaClientAsync())
        using (var scope = Fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IPeopleViewRepository>()
                .CreateAsync(personaId, DemoClinicSeeds.Views[0] with { Name = "Visitor view" }, default);
        var before = await ClinicRowsAsync(personaId);
        var personRolesBefore = await PersonRoleIdsAsync();

        using (var admin = AdminClient())
        {
            var reset = await admin.PostAsync("/api/v4/admin/demo/reset", null);
            reset.StatusCode.Should().Be(HttpStatusCode.OK, await reset.Content.ReadAsStringAsync());
        }

        var newPersonaId = await PersonaIdAsync();
        newPersonaId.Should().NotBe(personaId);
        var after = await ClinicRowsAsync(newPersonaId);
        foreach (var table in before.Keys.Where(t => t != "tenants"))
            after[table].Should().NotIntersectWith(before[table], "no {0} row from before the reset survives it", table);
        after["tenants"].Select(t => t.Split(':')[0]).Should().BeEquivalentTo(before["tenants"].Select(t => t.Split(':')[0]));
        (await PersonRoleIdsAsync()).Should().NotIntersectWith(personRolesBefore, "each person's site is wiped and re-seeded");
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ScalarAsync<long>("SELECT count(*) FROM subjects WHERE id = @p", ("p", personaId))).Should().Be(0);
            (await SessionCountAsync(personaId)).Should().Be(0);
        }
        (await ClinicShapeAsync()).Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task A_world_reset_that_fails_at_a_persons_wipe_leaves_no_old_subject_after_the_next_provision()
    {
        await ProvisionAsync();
        var fresh = await ClinicShapeAsync();
        var personaId = await PersonaIdAsync();
        var demoMemberId = await DemoMemberIdAsync();
        using (await PersonaClientAsync())
            (await SessionAsync(HostSlug, persona: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SessionCountAsync(personaId)).Should().BePositive();
        (await SessionCountAsync(demoMemberId)).Should().BePositive();

        var cache = new Mock<ITenantCache>();
        var wipes = 0;
        cache.Setup(c => c.RemoveTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++wipes == 2 ? Task.FromException(new InvalidOperationException("A person's wipe failed")) : Task.CompletedTask);
        using (var scope = Fixture.Services.CreateScope())
        {
            var service = ActivatorUtilities.CreateInstance<DemoTenantService>(scope.ServiceProvider, cache.Object);
            await service.Invoking(s => s.ResetAsync()).Should().ThrowAsync<InvalidOperationException>();
        }

        await ProvisionAsync();

        await using (var conn = await OpenPostgresAsync())
        {
            foreach (var old in new[] { demoMemberId, personaId })
            {
                (await conn.ScalarAsync<long>("SELECT count(*) FROM subjects WHERE id = @s", ("s", old))).Should().Be(0);
                (await SessionCountAsync(old)).Should().Be(0);
            }
        }
        (await ClinicShapeAsync()).Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
    }

    /// <summary>Each step of a reset that deletes, failed in the database, as a statement timeout fails it.</summary>
    [Theory]
    [InlineData("sensor_glucose", HostSlug)]
    [InlineData("sensor_glucose", "a person")]
    [InlineData("tenants", HostSlug)]
    [InlineData("tenants", "a person")]
    public async Task A_world_reset_that_fails_leaves_a_demo_a_visitor_can_open(string table, string site)
    {
        await ProvisionAsync();
        var fresh = await ClinicShapeAsync();
        var slug = site == HostSlug ? HostSlug : DemoClinic.SlugOf(HostSlug, DemoClinic.People[1]);
        var tenantId = await TenantIdAsync(slug);
        await SeedReadingsAsync(tenantId, 1);
        var key = table == "tenants" ? "id" : "tenant_id";
        using var admin = AdminClient();

        await using (await InstallAsync(
            $"""
            CREATE FUNCTION demo_reset_probe() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'the delete failed'; END $$;
            CREATE TRIGGER demo_reset_probe BEFORE DELETE ON {table}
                FOR EACH ROW WHEN (OLD.{key} = '{tenantId}') EXECUTE FUNCTION demo_reset_probe();
            """,
            "DROP FUNCTION demo_reset_probe() CASCADE"))
        {
            (await admin.PostAsync("/api/v4/admin/demo/reset", null)).IsSuccessStatusCode.Should().BeFalse();

            (await SessionAsync(HostSlug, persona: null)).StatusCode.Should().Be(HttpStatusCode.OK);
            using var persona = await PersonaClientAsync();
            var overview = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", new { });
            (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenants").GetArrayLength().Should().Be(11);
        }

        (await admin.PostAsync("/api/v4/admin/demo/reset", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadingsOfAsync(tenantId)).Should().Be(0);
        (await ClinicShapeAsync()).Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task A_world_reset_its_caller_gives_up_after_the_accounts_are_retired_leaves_a_demo_a_visitor_can_open()
    {
        await ProvisionAsync();
        var demoMemberId = await DemoMemberIdAsync();
        using var caller = new CancellationTokenSource();
        var cache = new Mock<ITenantCache>();
        cache.Setup(c => c.RemoveTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(() => { caller.Cancel(); return Task.CompletedTask; });

        using (var scope = Fixture.Services.CreateScope())
        {
            var service = ActivatorUtilities.CreateInstance<DemoTenantService>(scope.ServiceProvider, cache.Object);
            await service.Invoking(s => s.ResetAsync(caller.Token)).Should().ThrowAsync<OperationCanceledException>();
        }

        (await DemoMemberIdAsync()).Should().NotBe(demoMemberId).And.NotBeEmpty();
        (await SessionAsync(HostSlug, persona: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SessionAsync(HostSlug, DemoClinic.SessionPersona)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_world_reset_that_fails_as_it_empties_the_host_is_still_due_and_clears_what_is_cached_of_every_site()
    {
        await ProvisionAsync();
        var hostId = await TenantIdAsync(HostSlug);
        var personId = await TenantIdAsync(DemoClinic.SlugOf(HostSlug, DemoClinic.People[1]));
        await SeedReadingsAsync(hostId, 1);
        var cache = new Mock<ITenantCache>();

        await using (await InstallAsync(
            """
            CREATE FUNCTION demo_reset_probe() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'the delete failed'; END $$;
            CREATE TRIGGER demo_reset_probe BEFORE DELETE ON sensor_glucose
                FOR EACH ROW EXECUTE FUNCTION demo_reset_probe();
            """,
            "DROP FUNCTION demo_reset_probe() CASCADE"))
        {
            using var scope = Fixture.Services.CreateScope();
            var service = ActivatorUtilities.CreateInstance<DemoTenantService>(scope.ServiceProvider, cache.Object);
            await service.Invoking(s => s.ResetAsync()).Should().ThrowAsync<PostgresException>();
        }

        cache.Verify(c => c.RemoveTenantAsync(hostId, CancellationToken.None), Times.Once);
        cache.Verify(c => c.RemoveTenantAsync(personId, CancellationToken.None), Times.Once, "it was emptied before the host");
        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<bool>("SELECT next_reset_at <= now() FROM tenant_demo_config WHERE tenant_id = @t", ("t", hostId)))
            .Should().BeTrue("a demo service that restarts reads from it that the demo may be half empty");
    }

    [Fact]
    public async Task No_statement_of_a_world_reset_deletes_more_than_one_step_of_a_large_table()
    {
        const int largestStep = 10_000;
        const int readings = largestStep + 2_000;
        await ProvisionAsync();
        var sites = new[] { await TenantIdAsync(HostSlug), await TenantIdAsync(DemoClinic.SlugOf(HostSlug, DemoClinic.People[1])) };
        foreach (var site in sites)
            await SeedReadingsAsync(site, readings);

        List<long> steps;
        await using (await InstallAsync(
            """
            CREATE TABLE demo_reset_steps (deleted bigint NOT NULL);
            CREATE FUNCTION demo_reset_probe() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = public AS
            $$ BEGIN INSERT INTO demo_reset_steps SELECT count(*) FROM gone; RETURN NULL; END $$;
            CREATE TRIGGER demo_reset_probe AFTER DELETE ON sensor_glucose
                REFERENCING OLD TABLE AS gone FOR EACH STATEMENT EXECUTE FUNCTION demo_reset_probe();
            """,
            "DROP FUNCTION demo_reset_probe() CASCADE; DROP TABLE demo_reset_steps"))
        {
            using var admin = AdminClient();
            (await admin.PostAsync("/api/v4/admin/demo/reset", null)).StatusCode.Should().Be(HttpStatusCode.OK);
            await using var conn = await OpenPostgresAsync();
            steps = await conn.QueryAsync("SELECT deleted FROM demo_reset_steps", r => r.GetInt64(0));
        }

        steps.Sum().Should().Be(readings * sites.Length);
        steps.Should().OnlyContain(deleted => deleted <= largestStep);
    }

    [Fact]
    public async Task A_world_reset_leaves_a_real_site_on_a_persons_slug_with_its_data_and_accounts()
    {
        var gus = DemoClinic.SlugOf(HostSlug, DemoClinic.People.Single(p => p.Key == "gus"));
        var real = await AuthTestHelpers.SeedTenantAsync(Fixture, gus, "Real Gus");
        await ProvisionAsync();
        await SeedReadingsAsync(real, 3);
        var owner = await AddPersonOwnerAsync(real);
        await using var conn = await OpenPostgresAsync();
        var before = await TenantRowAsync(conn, real);

        using var admin = AdminClient();
        (await admin.PostAsync("/api/v4/admin/demo/reset", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await TenantRowAsync(conn, real)).Should().Be(before);
        (await ReadingsOfAsync(real)).Should().Be(3);
        (await MembershipsAsync(owner)).Should().Be(1);
    }

    [Fact]
    public async Task A_host_that_stops_being_a_demo_before_the_reset_holds_the_lock_keeps_its_data_and_accounts()
    {
        await ProvisionAsync();
        var hostId = await TenantIdAsync(HostSlug);
        var demoMemberId = await DemoMemberIdAsync();
        await SeedReadingsAsync(hostId, 3);
        using var scope = Fixture.Services.CreateScope();
        await using var holder = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        using var admin = AdminClient();
        Task<HttpResponseMessage> reset = null!;

        await holder.HoldWhileAsync(DemoTenantService.ClinicLockClass, hostId, async _ =>
        {
            reset = admin.PostAsync("/api/v4/admin/demo/reset", null);
            await using var conn = await OpenPostgresAsync();
            await Eventually.UntilAsync("the reset to wait on the clinic lock", async () => await conn.ScalarAsync<long>(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND classid::bigint = @c",
                ("c", (long)DemoTenantService.ClinicLockClass)) > 0);
            await conn.ExecuteAsync("UPDATE tenants SET is_demo = false WHERE id = @host", ("host", hostId));
        }, default);

        (await reset).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadingsOfAsync(hostId)).Should().Be(3);
        (await DemoMemberIdAsync()).Should().Be(demoMemberId);
        await using var check = await OpenPostgresAsync();
        (await TenantRowAsync(check, hostId)).IsDemo.Should().BeFalse();
    }

    /// <summary>
    /// The site stops being a demo once an earlier step has begun: as the site emptied first loses its reading, or as the
    /// host's row is replaced.
    /// </summary>
    [Theory]
    [InlineData("host", "sensor_glucose")]
    [InlineData("person", "sensor_glucose")]
    [InlineData("person", "tenants")]
    public async Task A_site_that_stops_being_a_demo_during_the_reset_is_left_as_it_is(string site, string afterDeleteOf)
    {
        await ProvisionAsync();
        var hostId = await TenantIdAsync(HostSlug);
        var slug = site == "host" ? HostSlug : DemoClinic.SlugOf(HostSlug, DemoClinic.People[1]);
        var siteId = await TenantIdAsync(slug);
        var firstId = await TenantIdAsync(DemoClinic.SlugOf(HostSlug, DemoClinic.People[0]));
        await SeedReadingsAsync(firstId, 1);
        await SeedReadingsAsync(siteId, 3);
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("UPDATE tenants SET display_name = 'A real person', allow_public_docs = false WHERE id = @p", ("p", siteId));
        var before = await SiteAccessAsync(conn, siteId);
        var probe = afterDeleteOf == "tenants" ? $"OLD.id = '{hostId}'" : $"OLD.tenant_id = '{firstId}'";

        await using (await InstallAsync(
            $"""
            CREATE FUNCTION demo_reset_probe() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = public AS
            $$ BEGIN UPDATE tenants SET is_demo = false WHERE id = '{siteId}'; RETURN NULL; END $$;
            CREATE TRIGGER demo_reset_probe AFTER DELETE ON {afterDeleteOf}
                FOR EACH ROW WHEN ({probe}) EXECUTE FUNCTION demo_reset_probe();
            """,
            "DROP FUNCTION demo_reset_probe() CASCADE"))
        {
            using var admin = AdminClient();
            (await admin.PostAsync("/api/v4/admin/demo/reset", null)).StatusCode.Should().Be(
                site == "host" ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        }

        (await TenantRowAsync(conn, siteId)).Should().Be((slug, "A real person", false, true));
        (await conn.ScalarAsync<bool>("SELECT allow_public_docs FROM tenants WHERE id = @p", ("p", siteId))).Should().BeFalse();
        (await RoleIdsAsync(conn, siteId)).Should().NotBeEmpty();
        if (afterDeleteOf == "tenants")
            return; // Emptied, and its owner retired, while it was still a demo.

        (await ReadingsOfAsync(siteId)).Should().Be(3);
        (await SiteAccessAsync(conn, siteId)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_world_reset_removes_the_clinic_team_whoever_else_has_joined_it()
    {
        await ProvisionAsync();
        var teamId = await ClinicTeamIdAsync();
        var otherMember = await AddTeamMemberAsync(teamId);
        var teamRule = await SeedTeamRuleAsync(teamId);

        using (var admin = AdminClient())
        {
            var reset = await admin.PostAsync("/api/v4/admin/demo/reset", null);
            reset.StatusCode.Should().Be(HttpStatusCode.OK, await reset.Content.ReadAsStringAsync());
        }

        await using var conn = await OpenPostgresAsync();
        foreach (var table in new[] { "teams WHERE id", "team_members WHERE team_id", "team_groups WHERE team_id", "team_tenant_access WHERE team_id" })
            (await conn.ScalarAsync<long>($"SELECT count(*) FROM {table} = @t", ("t", teamId))).Should().Be(0, table);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM flag_rules WHERE id = @r", ("r", teamRule))).Should().Be(0);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM subjects WHERE id = @s", ("s", otherMember)))
            .Should().Be(1, "an account that is not the demo's is left in place");
        (await ClinicTeamIdAsync()).Should().NotBe(teamId);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("visitor-reset")]
    [InlineData("provision")]
    public async Task Each_clinic_write_waits_for_the_clinic_lock(string operation)
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();
        using (var views = Fixture.Services.CreateScope())
            await views.ServiceProvider.GetRequiredService<IPeopleViewRepository>()
                .CreateAsync(personaId, DemoClinicSeeds.Views[0] with { Name = "Visitor view" }, default);
        Guid hostId;
        await using (var conn = await OpenPostgresAsync())
            hostId = await conn.ScalarAsync<Guid>("SELECT id FROM tenants WHERE slug = @s", ("s", HostSlug));

        using var scope = Fixture.Services.CreateScope();
        await using var holder = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = holder.HoldWhileAsync(DemoTenantService.ClinicLockClass, hostId, async _ =>
        {
            acquired.TrySetResult();
            await release.Task;
        }, default);
        await acquired.Task;

        using var admin = AdminClient();
        var write = admin.PostAsync($"/api/v4/admin/demo/{operation}", null);
        await using (var conn = await OpenPostgresAsync())
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (await conn.ScalarAsync<long>(
                       "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND classid::bigint = @c",
                       ("c", (long)DemoTenantService.ClinicLockClass)) == 0)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the {0} should be waiting on the clinic lock", operation);
                await Task.Delay(50);
            }
        }

        write.IsCompleted.Should().BeFalse();
        (await PersonaIdAsync()).Should().Be(personaId, "nothing is written while another holds the lock");
        await using (var conn = await OpenPostgresAsync())
            (await conn.ScalarAsync<long>(
                "SELECT count(*) FROM people_views WHERE subject_id = @p AND name = 'Visitor view'", ("p", personaId)))
                .Should().Be(1, "the visitor's view is untouched while another holds the lock");
        release.SetResult();
        await holding;
        using var response = await write;
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_world_reset_and_a_provision_at_once_leave_one_fresh_clinic()
    {
        await ProvisionAsync();
        var fresh = await ClinicShapeAsync();

        using var admin = AdminClient();
        var responses = await Task.WhenAll(
            admin.PostAsync("/api/v4/admin/demo/reset", null),
            admin.PostAsync("/api/v4/admin/demo/provision", null));

        responses.Should().OnlyContain(r => r.IsSuccessStatusCode);
        (await ClinicShapeAsync()).Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task A_world_reset_that_fails_between_wipe_and_reseed_is_repaired_by_the_next_provision()
    {
        await ProvisionAsync();
        var fresh = await ClinicShapeAsync();
        var failing = new Mock<ITenantService>();
        failing.Setup(t => t.SeedAfterResetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The re-seed failed"));

        using (var scope = Fixture.Services.CreateScope())
        {
            var service = ActivatorUtilities.CreateInstance<DemoTenantService>(scope.ServiceProvider, failing.Object);
            await service.Invoking(s => s.ResetAsync()).Should().ThrowAsync<InvalidOperationException>();
        }

        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ScalarAsync<long>("SELECT count(*) FROM teams")).Should().Be(0, "the reset failed after it tore the clinic down");
            (await conn.ScalarAsync<long>(
                "SELECT count(*) FROM tenant_roles r JOIN tenants t ON t.id = r.tenant_id WHERE t.slug = @s", ("s", HostSlug)))
                .Should().Be(0, "and before it re-seeded the host");
        }

        await ProvisionAsync();

        (await ClinicShapeAsync()).Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
        (await SessionAsync(HostSlug, persona: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var persona = await PersonaClientAsync();
        var overview = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", new { });
        (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenants").GetArrayLength().Should().Be(11);
    }

    [Fact]
    public async Task A_session_is_refused_on_a_persons_host_and_for_any_other_persona()
    {
        await ProvisionAsync();
        var john = DemoClinic.SlugOf(HostSlug, DemoClinic.People[0]);

        (await SessionAsync(john, persona: null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SessionAsync(john, DemoClinic.SessionPersona)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SessionAsync(HostSlug, "manager")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SessionAsync(HostSlug, DemoClinic.SessionPersona)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_real_tenant_on_a_persons_slug_is_left_as_it_is()
    {
        var gus = DemoClinic.SlugOf(HostSlug, DemoClinic.People.Single(p => p.Key == "gus"));
        var real = await AuthTestHelpers.SeedTenantAsync(Fixture, gus, "Real Gus");
        await using var conn = await OpenPostgresAsync();
        var before = await TenantRowAsync(conn, real);

        await ProvisionAsync();
        var personaId = await PersonaIdAsync();

        (await TenantRowAsync(conn, real)).Should().Be(before);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM tenant_demo_config WHERE tenant_id = @t", ("t", real))).Should().Be(0);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM team_tenant_access WHERE tenant_id = @t", ("t", real))).Should().Be(0);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM tenant_members WHERE tenant_id = @t AND subject_id = @p",
            ("t", real), ("p", personaId))).Should().Be(0);

        using var persona = await PersonaClientAsync();
        var overview = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", new { });
        (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenants").GetArrayLength().Should().Be(10);
    }

    [Fact]
    public async Task The_persona_manages_nothing_and_belongs_only_to_demo_tenants()
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();

        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<long>("SELECT count(*) FROM team_members WHERE subject_id = @p AND kind <> @staff",
            ("p", personaId), ("staff", TeamMemberKind.Staff))).Should().Be(0);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM team_members WHERE subject_id = @p", ("p", personaId))).Should().Be(1);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id WHERE m.subject_id = @p AND NOT t.is_demo",
            ("p", personaId))).Should().Be(0);
        (await conn.ScalarAsync<bool>("SELECT is_demo_subject FROM subjects WHERE id = @p", ("p", personaId))).Should().BeTrue();
    }

    [Fact]
    public async Task The_personas_views_and_the_teams_rules_check_against_the_reports_engine()
    {
        await ProvisionAsync();
        var personaId = await PersonaIdAsync();

        using var scope = Fixture.Services.CreateScope();
        var catalogue = scope.ServiceProvider.GetRequiredService<IFlagRuleCatalogue>();
        var views = await scope.ServiceProvider.GetRequiredService<IPeopleViewRepository>().GetOfSubjectAsync(personaId, default);
        var rules = await scope.ServiceProvider.GetRequiredService<IFlagRuleRepository>()
            .GetOfTeamAsync(await ClinicTeamIdAsync(), personaId, DateTime.UtcNow, default);

        views.Should().HaveCount(3);
        rules.Should().HaveCount(DemoClinicSeeds.TeamRules.Count);
        rules!.Should().NotContain(r => r.Level == NotificationUrgency.Hazard);
        foreach (var view in views)
            catalogue.CheckFacts(view.Query).Should().BeEmpty(view.Name);
        foreach (var rule in rules)
            catalogue.Check(rule.Dataset, rule.Field, rule.Days, rule.Comparison, rule.Value).Should().BeEmpty(rule.Field);
    }

    private static readonly object OwnView = new { name = "Visitor's view", lens = "Now" };

    private static readonly object StaleReading =
        new { dataset = "current_status", field = "hoursSinceReading", comparison = "Above", value = 3, level = "Hazard" };

    [Fact]
    public async Task The_persona_writes_its_own_views_and_no_rule_its_own_or_the_teams()
    {
        await ProvisionAsync();
        using var persona = await PersonaClientAsync();
        var teamId = await OnlyTeamIdAsync(persona);
        var ruleId = await FirstTeamRuleIdAsync(persona, teamId);

        var view = await persona.PostAsJsonAsync("/api/v4/me/people-views", OwnView);
        view.StatusCode.Should().Be(HttpStatusCode.Created, await view.Content.ReadAsStringAsync());
        (await persona.PostAsJsonAsync("/api/v4/me/flag-rules", StaleReading)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await persona.PutAsJsonAsync($"/api/v4/me/flag-rules/{ruleId}", StaleReading)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await persona.DeleteAsync($"/api/v4/me/flag-rules/{ruleId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await persona.GetAsync($"/api/v4/me/teams/{teamId}/flag-rules")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await persona.GetAsync(
            $"/api/v4/me/flag-rules/preview?dataset=glucose_statistics&field=timeBelow&days=14&comparison=Above&value=4&teamId={teamId}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await persona.PostAsJsonAsync($"/api/v4/me/teams/{teamId}/flag-rules", StaleReading)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await persona.DeleteAsync($"/api/v4/me/teams/{teamId}/flag-rules/{ruleId}")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await persona.PutAsJsonAsync($"/api/v4/me/teams/{teamId}/name", new { name = "Renamed" })).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await persona.PostAsJsonAsync($"/api/v4/me/teams/{teamId}/access-links", new { })).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await PermissionsAsync(persona)).GetProperty("refusedStaffWritesAsDemoSubject").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_personal_visitor_is_in_no_team_and_writes_nothing()
    {
        await ProvisionAsync();
        var session = await SessionAsync(HostSlug, persona: null);
        session.StatusCode.Should().Be(HttpStatusCode.OK, await session.Content.ReadAsStringAsync());
        var token = (await session.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        using var visitor = AuthTestHelpers.CreateTenantBearerClient(Fixture, HostSlug, BaseDomain, token!);

        var teams = await visitor.GetFromJsonAsync<JsonElement>("/api/v4/me/teams");
        teams.GetProperty("items").GetArrayLength().Should().Be(0);
        teams.GetProperty("canCreate").GetBoolean().Should().BeFalse();
        (await visitor.PostAsJsonAsync("/api/v4/me/people-views", OwnView)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await visitor.PostAsJsonAsync("/api/v4/me/flag-rules", StaleReading)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await visitor.PostAsJsonAsync("/api/v4/me/teams", new { name = "Visitor team" })).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await PermissionsAsync(visitor)).GetProperty("refusedStaffWritesAsDemoSubject").GetBoolean().Should().BeTrue();
    }

    private static async Task<Guid> OnlyTeamIdAsync(HttpClient client)
    {
        var teams = await client.GetFromJsonAsync<JsonElement>("/api/v4/me/teams");
        return teams.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> FirstTeamRuleIdAsync(HttpClient client, Guid teamId)
    {
        var rules = await client.GetFromJsonAsync<JsonElement>($"/api/v4/me/teams/{teamId}/flag-rules");
        return rules.GetProperty("rules").EnumerateArray().First().GetProperty("rule").GetProperty("id").GetGuid();
    }

    private static Task<JsonElement> PermissionsAsync(HttpClient client) =>
        client.GetFromJsonAsync<JsonElement>("/api/v4/me/permissions");

    private const string Tom = "tom";
    private const string Rory = "rory";
    private const string Lena = "lena";
    private const string Katie = "katie";

    /// <summary>
    /// The people the flagged test seeds and asserts on. The other people are seeded by
    /// <see cref="Every_other_person_of_the_clinic_seeds_through_the_seed_extras_endpoint"/>: seeding all ten for
    /// <see cref="DemoClinic.PersonBackfillDays"/> in one test takes about three times as long.
    /// </summary>
    private static readonly string[] AssertedPeople = [Tom, Rory, Lena, Katie];

    /// <summary>
    /// The days the smoke seed covers: one full sensor cycle. Device changes are scheduled a cycle further back than the
    /// seed, so every kind is written whatever the length.
    /// </summary>
    private const int SmokeSeedDays = 10;

    [Fact]
    public async Task After_provision_and_seed_Tom_and_Rory_are_flagged_Lena_is_low_in_the_last_day_and_Katie_is_stale()
    {
        await ProvisionAsync();
        await InDemoModeAsync(AssertSeededPeopleAreFlaggedAsync);
    }

    [Fact]
    public async Task Every_other_person_of_the_clinic_seeds_through_the_seed_extras_endpoint()
    {
        await ProvisionAsync();
        await InDemoModeAsync(async () =>
        {
            var seeded = await SeedPeopleAsync(DemoClinic.People.Select(p => p.Key).Except(AssertedPeople), SmokeSeedDays);
            seeded.Should().HaveCount(DemoClinic.People.Count - AssertedPeople.Length);
            foreach (var (key, holdsGlucose) in seeded)
                holdsGlucose.Should().BeTrue($"{key} is seeded with glucose");
        });
    }

    [Fact]
    public async Task The_host_seed_runs_as_a_job_and_a_run_replaces_what_an_earlier_one_left()
    {
        await ProvisionAsync();
        await InDemoModeAsync(async () =>
        {
            using var admin = AdminClient();
            var tenants = Fixture.Services.GetRequiredService<ITenantRepository>();
            async Task<TenantContext> RequestAsync(int days)
            {
                var seed = await admin.PostAsJsonAsync("/api/v4/admin/demo/seed-extras", new { days });
                seed.StatusCode.Should().Be(HttpStatusCode.Accepted, await seed.Content.ReadAsStringAsync());
                var status = await admin.GetFromJsonAsync<JsonElement>("/api/v4/admin/demo/seed-status");
                status.GetProperty("pending").GetBoolean().Should().BeTrue("the seed waits for the scheduler");
                var host = (await tenants.FindDemoTenantAsync(CancellationToken.None))!;
                host.DemoConfig!.BackfillDays.Should().Be(days, "the request sets the days the job seeds");
                return new TenantContext(host.Id, host.Slug, host.DisplayName, host.IsActive, host.IsDemo);
            }

            var longer = await RunSeedAsync(await RequestAsync(3));
            var shorter = await RunSeedAsync(await RequestAsync(2));

            shorter.Select(r => r.Id).Should().NotIntersectWith(longer.Select(r => r.Id), "the second run purges every record the first left");

            var begins = shorter.Where(r => r.Table == Readings).Min(r => r.At);
            longer.Where(r => r.Table == Readings && r.At < begins)
                .Should().NotBeEmpty("the first run seeds readings on a third day");
            longer.Where(r => r.Table is not (Readings or DeviceChanges) && r.At < begins)
                .Should().NotBeEmpty("the first run seeds treatments on a third day");
        });
    }

    private const string Readings = "sensor_glucose";

    /// <summary>Scheduled a cycle further back than the seed, so these alone are older than its first day.</summary>
    private const string DeviceChanges = "device_events";

    /// <summary>
    /// Runs the seed job for <paramref name="tenant"/> as the scheduler does, then reads the demo rows it holds. Each
    /// row a run writes gets a new id. The number of treatments does not tell the days seeded: a run draws its days at
    /// random from its first one on, so a run of fewer days can hold more.
    /// </summary>
    private async Task<IReadOnlyList<(string Table, Guid Id, DateTime At)>> RunSeedAsync(TenantContext tenant)
    {
        var job = Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == DemoSampleSeedJob.JobName);
        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(DemoSampleSeedJob.JobName)))
        {
            (await job.RunAsync(new JobRun(tenant, null, 1, scope.ServiceProvider, DateTimeOffset.UtcNow), CancellationToken.None))
                .Should().Be(JobOutcome.Done);
        }

        (string Table, string Time)[] tables =
        [
            (Readings, "timestamp"), (DeviceChanges, "timestamp"), ("boluses", "timestamp"), ("carb_intakes", "timestamp"),
            ("temp_basals", "start_timestamp"), ("bg_checks", "timestamp"), ("notes", "timestamp"),
        ];
        await using var conn = await OpenPostgresAsync();
        var rows = await conn.QueryAsync(
            string.Join(" UNION ALL ", tables.Select(t =>
                $"""SELECT '{t.Table}', id, "{t.Time}" FROM {t.Table} WHERE tenant_id = @tenant AND data_source = @source""")),
            r => (Table: r.GetString(0), Id: r.GetGuid(1), At: r.GetDateTime(2)),
            ("tenant", tenant.TenantId), ("source", Nocturne.Core.Constants.DataSources.DemoService));
        foreach (var day in rows.GroupBy(r => r.At.Date).OrderBy(d => d.Key))
            Output.WriteLine($"{day.Key:yyyy-MM-dd}: {string.Join(", ", day.GroupBy(r => r.Table).Select(t => $"{t.Key} {t.Count()}"))}");
        return rows;
    }

    private async Task InDemoModeAsync(Func<Task> act)
    {
        var originalDemoMode = Fixture.DemoModeService.IsEnabled;
        Fixture.DemoModeService.IsEnabled = true;
        try
        {
            await act();
        }
        finally
        {
            Fixture.DemoModeService.IsEnabled = originalDemoMode;
        }
    }

    /// <summary>
    /// Seeds each of <paramref name="keys"/> as the demo service does, side by side: each is its own tenant's. The
    /// endpoint requests the seed job, which runs here as the scheduler runs it.
    /// </summary>
    /// <returns>Each person's key and whether their tenant then holds glucose.</returns>
    private async Task<IReadOnlyList<(string Key, bool HoldsGlucose)>> SeedPeopleAsync(
        IEnumerable<string> keys, int days = DemoClinic.PersonBackfillDays)
    {
        using var admin = AdminClient();
        var tenants = Fixture.Services.GetRequiredService<ITenantRepository>();
        var host = (await tenants.FindDemoTenantAsync(CancellationToken.None))!;
        var job = Fixture.Services.GetServices<IScheduledJob>().Single(j => j.Name == DemoSampleSeedJob.JobName);
        return await Task.WhenAll(keys.Select(async key =>
        {
            var seed = await admin.PostAsJsonAsync("/api/v4/admin/demo/seed-extras", new { days, person = key });
            seed.StatusCode.Should().Be(HttpStatusCode.Accepted, $"{key}: {await seed.Content.ReadAsStringAsync()}");
            (await seed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pending").GetBoolean()
                .Should().BeTrue($"{key}'s seed waits for the scheduler");

            var person = DemoClinic.People.Single(p => p.Key == key);
            var tenant = (await tenants.FindBySlugAsync(DemoClinic.SlugOf(host.Slug, person), CancellationToken.None))!;
            tenant.DemoConfig!.BackfillDays.Should().Be(days, "the request sets the days the job seeds");
            var context = new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo);
            await using var scope = TenantJobScope.Open(Fixture.Services, context, JobScheduler.AuditEndpointOf(DemoSampleSeedJob.JobName));
            (await job.RunAsync(new JobRun(context, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), CancellationToken.None))
                .Should().Be(JobOutcome.Done);
            var glucose = await scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>()
                .GetAsync(from: null, to: null, device: null, source: null, limit: 1);
            return (key, glucose.Any());
        }));
    }

    [Fact]
    public async Task Rory_is_flagged_by_the_rising_rule_while_he_climbs_and_Tom_is_not()
    {
        await ProvisionAsync();
        await InDemoModeAsync(async () =>
        {
            await SeedPeopleAsync([Tom, Rory], SmokeSeedDays);
            await EndWithAReadingRisingAsync(Rory, mgdlPerMinute: 4);
            await EndWithAReadingRisingAsync(Tom, mgdlPerMinute: 0);

            using var persona = await PersonaClientAsync();
            var overview = await JudgedOverviewAsync(persona, new { rules = "All" });

            IEnumerable<JsonElement> RulesOf(string key) => overview.GetProperty("tenants").EnumerateArray()
                .Single(t => t.GetProperty("slug").GetString() == DemoClinic.SlugOf(HostSlug, DemoClinic.People.Single(p => p.Key == key)))
                .GetProperty("attention").EnumerateArray()
                .Where(a => a.GetProperty("kind").GetString() == "FlagRule")
                .Select(a => a.GetProperty("rule"));
            bool Rising(string key) => RulesOf(key).Any(r => r.GetProperty("field").GetString() == CurrentStatusDataset.GlucoseRate);

            Rising(Rory).Should().BeTrue("his latest reading says 4 mg/dL per minute, over the rule's rate");
            RulesOf(Rory).Single(r => r.GetProperty("field").GetString() == CurrentStatusDataset.GlucoseRate)
                .GetProperty("value").GetDouble().Should().Be(4);
            Rising(Tom).Should().BeFalse("his latest reading says flat");
        });
    }

    /// <summary>
    /// How far ahead the reading is dated. The demo clinic's people are fed once a minute (<c>SampleDataFeedScope</c>), and a
    /// feed reading written after the test's would be the latest and carry no stored rate. A feed reading is dated before the
    /// time it is written, so none written during the test is dated this far on; it stays inside
    /// <see cref="DeviceClockSkew.Tolerance"/>, or the overview would not believe it.
    /// </summary>
    private static readonly TimeSpan NewestAhead = DeviceClockSkew.Tolerance / 2;

    /// <summary>Gives the person the newest reading, which carries <paramref name="mgdlPerMinute"/> as the rate its device stored.</summary>
    private async Task EndWithAReadingRisingAsync(string key, double mgdlPerMinute)
    {
        var host = (await Fixture.Services.GetRequiredService<ITenantRepository>().FindDemoTenantAsync(CancellationToken.None))!;
        var person = DemoClinic.People.Single(p => p.Key == key);
        var tenant = (await Fixture.Services.GetRequiredService<ITenantRepository>()
            .FindBySlugAsync(DemoClinic.SlugOf(host.Slug, person), CancellationToken.None))!;
        var context = new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo);
        await using var scope = TenantJobScope.Open(Fixture.Services, context, "test:demo-rate");

        var readings = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
        var seeded = (await readings.GetAsync(from: null, to: null, device: null, source: null, limit: 1)).Single();
        await readings.CreateAsync(
            new SensorGlucose
            {
                Id = Guid.CreateVersion7(),
                Timestamp = DateTime.UtcNow + NewestAhead,
                Mgdl = seeded.Mgdl,
                TrendRate = mgdlPerMinute,
                DataSource = seeded.DataSource,
                Device = seeded.Device,
                PatientDeviceId = seeded.PatientDeviceId,
            },
            WriteOrigin.Live);
    }

    private async Task AssertSeededPeopleAreFlaggedAsync()
    {
        // The people not seeded here stay empty, and an empty site is judged at once.
        await SeedPeopleAsync(AssertedPeople);

        using var persona = await PersonaClientAsync();
        var overview = await JudgedOverviewAsync(persona, new { rules = "All" });

        JsonElement ItemOf(string key) => overview.GetProperty("tenants").EnumerateArray()
            .Single(t => t.GetProperty("slug").GetString() == DemoClinic.SlugOf(HostSlug, DemoClinic.People.Single(p => p.Key == key)));
        IEnumerable<string?> ReasonsOf(string key) => ItemOf(key).GetProperty("attention").EnumerateArray()
            .Select(a => a.GetProperty("kind").GetString());

        foreach (var flagged in new[] { Tom, Rory })
        {
            ItemOf(flagged).GetProperty("latest").ValueKind.Should().NotBe(JsonValueKind.Null, $"{flagged} has readings: {ItemOf(flagged)}");
            ReasonsOf(flagged).Should().Contain("FlagRule", $"{flagged} meets a flag rule").And.NotContain("NoRecentReading");
        }

        ReasonsOf(Lena).Should().NotContain("FlagRule", "a short low each night is under every two-week rule");
        var lowView = DemoClinicSeeds.Views.Single(v => v.Name == "Low in the last day").Query.Filters!.Single();
        var low = await JudgedOverviewAsync(persona, new
        {
            query = new
            {
                filters = new[]
                {
                    new
                    {
                        kind = "Fact", dataset = lowView.Dataset, field = lowView.Field, days = lowView.Days,
                        comparison = lowView.Comparison.ToString(), value = lowView.Value,
                    },
                },
            },
        });
        low.GetProperty("tenants").EnumerateArray().Select(t => t.GetProperty("slug").GetString())
            .Should().Contain(DemoClinic.SlugOf(HostSlug, DemoClinic.People.Single(p => p.Key == Lena)));

        ItemOf(Katie).GetProperty("latest").ValueKind.Should().NotBe(JsonValueKind.Null, "Katie has readings, but old ones");
        ItemOf(Katie).GetProperty("status").GetString().Should().Be("Stale");
        var quiet = ItemOf(Katie).GetProperty("attention").EnumerateArray()
            .Single(a => a.GetProperty("kind").GetString() == "NoRecentReading");
        quiet.GetProperty("minutesSinceReading").GetInt32().Should().BeGreaterThan(120);
    }

    /// <summary>
    /// The longest the flag fact reads one overview read starts may take. Only a hang guard: the wait ends when the
    /// reads do.
    /// </summary>
    private static readonly TimeSpan ReadsPatience = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The overview <paramref name="body"/> asks for, read once the flag fact reads its first read starts have finished,
    /// so every person is judged on a kept read (<see cref="FlagFactReads"/>).
    /// </summary>
    private async Task<JsonElement> JudgedOverviewAsync(HttpClient persona, object body)
    {
        var reads = Fixture.Services.GetRequiredService<FlagFactReads>();
        (await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", body)).StatusCode.Should().Be(HttpStatusCode.OK);
        try
        {
            await reads.WhenIdleAsync().WaitAsync(ReadsPatience);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The flag fact reads were still running after {ReadsPatience}: {reads.Counts}");
        }

        var response = await persona.PostAsJsonAsync("/api/v4/me/tenants/overview", body);
        var overview = await response.Content.ReadFromJsonAsync<JsonElement>();
        overview.GetProperty("peopleWithRulesPending").GetInt32()
            .Should().Be(0, "every read the first overview started has finished: {0}, {1}", reads.Counts, overview);
        return overview;
    }

    private static Task<long> PersonaCountAsync(NpgsqlConnection conn) =>
        conn.ScalarAsync<long>("SELECT count(*) FROM subjects WHERE is_demo_subject AND name = @name", ("name", DemoClinic.PersonaName));

    private async Task ProvisionClinicInScopeAsync()
    {
        await Task.Yield();
        using var scope = Fixture.Services.CreateScope();
        var host = await scope.ServiceProvider.GetRequiredService<ITenantRepository>().FindDemoTenantAsync(default);
        await scope.ServiceProvider.GetRequiredService<DemoTenantService>().ProvisionAsync(host!.Id);
    }

    private async Task ProvisionAsync()
    {
        using var client = AdminClient();
        var response = await client.PostAsync("/api/v4/admin/demo/provision", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private HttpClient AdminClient()
    {
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Add("X-Instance-Key", HashUtils.Sha256Hex(ApiIntegrationTestFixture.InstanceKey));
        client.DefaultRequestHeaders.Add("X-Instance-Service", "nocturne-demo");
        return client;
    }

    private async Task<HttpResponseMessage> SessionAsync(string slug, string? persona)
    {
        using var client = AuthTestHelpers.CreateTenantClient(Fixture, slug, BaseDomain);
        var query = persona is null ? "" : $"&as={Uri.EscapeDataString(persona)}";
        return await client.GetAsync($"/api/v4/demo/session?format=json{query}");
    }

    /// <summary>The persona's session, on the host's host, where the sign-in lands.</summary>
    private async Task<HttpClient> PersonaClientAsync()
    {
        var response = await SessionAsync(HostSlug, DemoClinic.SessionPersona);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        return AuthTestHelpers.CreateTenantBearerClient(Fixture, HostSlug, BaseDomain, token!);
    }

    /// <summary>Each person's goals as <c>key:field:state:proposer:accepter</c>, by the names their record gives.</summary>
    private async Task<List<string>> GoalRowsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var rows = new List<string>();
        foreach (var person in DemoClinic.People)
        {
            rows.AddRange(await conn.QueryAsync(
                """
                SELECT g.field || ':' || g.state || ':' || coalesce(p.name, '') || ':' || coalesce(a.name, '')
                FROM goals g JOIN tenants t ON t.id = g.tenant_id
                LEFT JOIN subjects p ON p.id = g.proposed_by
                LEFT JOIN subjects a ON a.id = g.agreed_by
                WHERE t.slug = @slug
                """,
                r => $"{person.Key}:{r.GetString(0)}",
                ("slug", DemoClinic.SlugOf(HostSlug, person))));
        }

        return rows;
    }

    private async Task<List<Guid>> PersonOwnerIdsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT m.subject_id FROM tenant_members m
            JOIN tenant_demo_config c ON c.tenant_id = m.tenant_id
            JOIN subjects s ON s.id = m.subject_id
            WHERE c.kind = 'person' AND m.username = @owner AND s.is_demo_subject
            """,
            r => r.GetGuid(0),
            ("owner", DemoTenantService.PersonOwnerUsername));
    }

    private async Task<Guid> PersonaIdAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>(
            """
            SELECT m.subject_id FROM tenant_demo_config c
            JOIN tenants t ON t.id = c.tenant_id
            JOIN team_members m ON m.team_id = c.clinic_team_id
            WHERE t.slug = @host AND c.kind = 'host'
            """,
            ("host", HostSlug));
    }

    private static async Task<(string Slug, string Name, bool IsDemo, bool IsActive)> TenantRowAsync(NpgsqlConnection conn, Guid id) =>
        (await conn.QueryAsync(
            "SELECT slug, display_name, is_demo, is_active FROM tenants WHERE id = @id",
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3)),
            ("id", id))).Single();

    /// <summary>The ids of every row the clinic is made of, by table, with the persona's 24-hour limits.</summary>
    private async Task<Dictionary<string, List<string>>> ClinicRowsAsync(Guid personaId)
    {
        await using var conn = await OpenPostgresAsync();
        var queries = new Dictionary<string, string>
        {
            ["tenants"] = "SELECT t.id::text || ':' || c.kind || ':' || coalesce(c.clinic_team_id::text, '') FROM tenants t JOIN tenant_demo_config c ON c.tenant_id = t.id",
            ["teams"] = "SELECT id::text FROM teams",
            ["team_members"] = "SELECT id::text FROM team_members",
            ["team_tenant_access"] = "SELECT id::text || ':' || limit_to_24_hours FROM team_tenant_access",
            ["team_tenant_access_roles"] = "SELECT team_tenant_access_id::text || ':' || tenant_role_id::text FROM team_tenant_access_roles",
            ["team_site_staff"] = "SELECT id::text || ':' || status FROM team_site_staff",
            ["team_groups"] = "SELECT id::text || ':' || name FROM team_groups",
            ["team_group_people"] = "SELECT team_group_id::text || ':' || tenant_id::text FROM team_group_people",
            ["team_group_staff"] = "SELECT team_group_id::text || ':' || team_member_id::text FROM team_group_staff",
            ["tenant_members"] = "SELECT id::text || ':' || limit_to_24_hours FROM tenant_members WHERE subject_id = @p",
            ["tenant_member_reasons"] = "SELECT r.id::text FROM tenant_member_reasons r JOIN tenant_members m ON m.id = r.tenant_member_id WHERE m.subject_id = @p",
            ["tenant_member_roles"] = "SELECT r.tenant_member_id::text || ':' || r.tenant_role_id::text FROM tenant_member_roles r JOIN tenant_members m ON m.id = r.tenant_member_id WHERE m.subject_id = @p",
            ["people_views"] = "SELECT id::text FROM people_views WHERE subject_id = @p",
            ["flag_rules"] = "SELECT r.id::text FROM flag_rules r JOIN tenant_demo_config c ON c.clinic_team_id = r.team_id",
        };

        var rows = new Dictionary<string, List<string>>();
        foreach (var (table, sql) in queries)
        {
            var ids = await conn.QueryAsync(sql, r => r.GetString(0), ("p", personaId));
            rows[table] = [.. ids.Order(StringComparer.Ordinal)];
        }

        rows.Values.Should().OnlyContain(ids => ids.Count > 0, "each table holds a part of the clinic");
        return rows;
    }

    private async Task<Guid> DemoMemberIdAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>(
            "SELECT m.subject_id FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id WHERE t.slug = @host AND m.username = 'demo'",
            ("host", HostSlug));
    }

    private async Task<Guid> TenantIdAsync(string slug)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>("SELECT id FROM tenants WHERE slug = @s", ("s", slug));
    }

    private async Task SeedReadingsAsync(Guid tenantId, int count)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenantId);
        await conn.ExecuteAsync(
            """
            INSERT INTO sensor_glucose (id, tenant_id, timestamp, mgdl, sys_created_at, sys_updated_at)
            SELECT gen_random_uuid(), @tenant, now() - n * interval '5 minutes', 100, now(), now()
            FROM generate_series(1, @count) n
            """,
            ("tenant", tenantId), ("count", count));
    }

    private async Task<long> ReadingsOfAsync(Guid tenantId)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenantId);
        return await conn.ScalarAsync<long>("SELECT count(*) FROM sensor_glucose WHERE tenant_id = @t", ("t", tenantId));
    }

    /// <summary>The roles of the site and its members, the clinic's persona aside: the clinic leaves with its team.</summary>
    private static Task<List<string>> SiteAccessAsync(NpgsqlConnection conn, Guid tenantId) =>
        conn.QueryAsync(
            """
            SELECT 'role ' || id FROM tenant_roles WHERE tenant_id = @t
            UNION ALL
            SELECT 'member ' || m.id || ' ' || m.subject_id FROM tenant_members m JOIN subjects s ON s.id = m.subject_id
            WHERE m.tenant_id = @t AND s.name <> @persona
            """,
            r => r.GetString(0),
            ("t", tenantId), ("persona", DemoClinic.PersonaName));

    private static Task<List<Guid>> RoleIdsAsync(NpgsqlConnection conn, Guid tenantId) =>
        conn.QueryAsync("SELECT id FROM tenant_roles WHERE tenant_id = @t", r => r.GetGuid(0), ("t", tenantId));

    /// <summary>An account that is no demo subject, with the membership a person's demo owner holds.</summary>
    private async Task<Guid> AddPersonOwnerAsync(Guid tenantId)
    {
        var subjectId = Guid.CreateVersion7();
        using var scope = Fixture.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "A Real Owner", IsActive = true });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            SubjectId = subjectId,
            Username = DemoTenantService.PersonOwnerUsername,
        });
        await db.SaveChangesAsync();
        return subjectId;
    }

    private async Task<long> MembershipsAsync(Guid subjectId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>(
            "SELECT count(*) FROM tenant_members m JOIN subjects s ON s.id = m.subject_id WHERE s.id = @s", ("s", subjectId));
    }

    /// <summary>Runs <paramref name="create"/>, and <paramref name="drop"/> when the result is disposed.</summary>
    private async Task<IAsyncDisposable> InstallAsync(string create, string drop)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("DROP FUNCTION IF EXISTS demo_reset_probe() CASCADE; DROP TABLE IF EXISTS demo_reset_steps");
        await conn.ExecuteAsync(create);
        return new Installed(async () =>
        {
            await using var later = await OpenPostgresAsync();
            await later.ExecuteAsync(drop);
        });
    }

    private sealed class Installed(Func<Task> drop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await drop();
    }

    private async Task<Guid> ClinicTeamIdAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>(
            "SELECT c.clinic_team_id FROM tenant_demo_config c JOIN tenants t ON t.id = c.tenant_id WHERE t.slug = @host",
            ("host", HostSlug));
    }

    private async Task<Guid> AddTeamMemberAsync(Guid teamId)
    {
        var subjectId = Guid.CreateVersion7();
        using var scope = Fixture.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreatePlatformAsync();
        db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Another Staff Member", IsActive = true });
        db.TeamMembers.Add(new TeamMemberEntity { Id = Guid.CreateVersion7(), TeamId = teamId, SubjectId = subjectId, Kind = TeamMemberKind.Staff });
        await db.SaveChangesAsync();
        return subjectId;
    }

    /// <summary>A rule of the team's own, written past the policies on <c>flag_rules</c>, which let only a manager write one.</summary>
    private async Task<Guid> SeedTeamRuleAsync(Guid teamId)
    {
        var seed = DemoClinicSeeds.TeamRules[0];
        var ruleId = Guid.CreateVersion7();
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO flag_rules (id, team_id, dataset, field, days, comparison, value, level, created_at, updated_at)
            VALUES (@id, @team, @dataset, @field, @days, @comparison, 5, @level, now(), now())
            """,
            ("id", ruleId), ("team", teamId), ("dataset", seed.Dataset), ("field", seed.Field), ("days", seed.Days!.Value),
            ("comparison", FlagRuleEntity.Above), ("level", FlagRuleEntity.Warn));
        return ruleId;
    }

    private async Task<long> SessionCountAsync(Guid subjectId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>("SELECT count(*) FROM refresh_tokens WHERE subject_id = @s", ("s", subjectId));
    }

    private async Task<List<Guid>> PersonRoleIdsAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT r.id FROM tenant_roles r JOIN tenant_demo_config c ON c.tenant_id = r.tenant_id WHERE c.kind = 'person'",
            r => r.GetGuid(0));
    }

    /// <summary>
    /// The clinic as a provision leaves it, by name and slug rather than id, with the demo's subjects, so two
    /// provisions that made it afresh read the same.
    /// </summary>
    private async Task<Dictionary<string, List<string>>> ClinicShapeAsync()
    {
        var personaId = await PersonaIdAsync();
        await using var conn = await OpenPostgresAsync();
        var queries = new Dictionary<string, string>
        {
            ["tenants"] = "SELECT t.slug || ':' || c.kind || ':' || (c.clinic_team_id IS NOT NULL) || ':' || t.allow_public_docs FROM tenants t JOIN tenant_demo_config c ON c.tenant_id = t.id",
            ["teams"] = "SELECT name FROM teams",
            ["team_members"] = "SELECT kind FROM team_members",
            ["team_tenant_access"] = "SELECT t.slug || ':' || a.limit_to_24_hours FROM team_tenant_access a JOIN tenants t ON t.id = a.tenant_id",
            ["team_tenant_access_roles"] = "SELECT t.slug || ':' || r.slug FROM team_tenant_access_roles ar JOIN team_tenant_access a ON a.id = ar.team_tenant_access_id JOIN tenants t ON t.id = a.tenant_id JOIN tenant_roles r ON r.id = ar.tenant_role_id",
            ["team_site_staff"] = "SELECT status FROM team_site_staff",
            ["team_groups"] = "SELECT name FROM team_groups",
            ["team_group_people"] = "SELECT g.name || ':' || t.slug FROM team_group_people p JOIN team_groups g ON g.id = p.team_group_id JOIN tenants t ON t.id = p.tenant_id",
            ["team_group_staff"] = "SELECT g.name FROM team_group_staff s JOIN team_groups g ON g.id = s.team_group_id",
            ["tenant_members"] = "SELECT t.slug || ':' || m.limit_to_24_hours FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id WHERE m.subject_id = @p",
            ["tenant_member_roles"] = "SELECT t.slug || ':' || r.slug FROM tenant_member_roles mr JOIN tenant_members m ON m.id = mr.tenant_member_id JOIN tenants t ON t.id = m.tenant_id JOIN tenant_roles r ON r.id = mr.tenant_role_id WHERE m.subject_id = @p",
            ["people_views"] = "SELECT name FROM people_views WHERE subject_id = @p",
            ["flag_rules"] = "SELECT field || ':' || value FROM flag_rules WHERE subject_id = @p",
            ["tenant_roles"] = "SELECT t.slug || ':' || r.slug FROM tenant_roles r JOIN tenants t ON t.id = r.tenant_id JOIN tenant_demo_config c ON c.tenant_id = t.id",
            ["demo_members"] = "SELECT t.slug || ':' || s.is_demo_subject FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id JOIN subjects s ON s.id = m.subject_id WHERE m.username = 'demo'",
            ["public_members"] = "SELECT t.slug FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id JOIN tenant_demo_config c ON c.tenant_id = t.id JOIN subjects s ON s.id = m.subject_id WHERE s.is_system_subject",
            ["demo_subjects"] = "SELECT name FROM subjects WHERE is_demo_subject",
        };

        var rows = new Dictionary<string, List<string>>();
        foreach (var (table, sql) in queries)
        {
            var values = await conn.QueryAsync(sql, r => r.GetString(0), ("p", personaId));
            rows[table] = [.. values.Order(StringComparer.Ordinal)];
        }

        return rows;
    }
}
