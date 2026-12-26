using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A food log is one meal whichever form it is stored in (<see cref="FoodLogCarbs"/>): it never counts twice, and an
/// edit never leaves it without the carbs that were there.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class FoodLogCarbsRestoreIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Carbs = "/api/v4/nutrition/carbs";

    private readonly DateTime _at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds()).UtcDateTime;
    private readonly Guid _log = Guid.CreateVersion7();
    private readonly Guid _served = Guid.CreateVersion7();

    [Fact]
    public async Task A_restore_of_the_served_entry_beside_its_edited_copy_is_refused()
    {
        await StoreServedAsync();
        var held = await EditAsync(45);

        (await RestoreAsync(_served)).Should().Be(HttpStatusCode.Conflict);
        var bulk = await AuthenticatedClient.PostAsJsonAsync($"{Carbs}/restore", new[] { _served });

        JsonNode.Parse(await bulk.Content.ReadAsStringAsync())!["conflicts"]!.AsArray()
            .Select(id => id!.GetValue<Guid>()).Should().Equal(_served);
        (await LiveAsync()).Should().Equal((held, 45d));
    }

    /// <summary>What a v1 PUT answers for an entry it takes out of what v1 serves is not pinned here.</summary>
    [Theory]
    [InlineData("v4")]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task An_edit_of_a_restored_served_entry_is_stored_though_its_edited_copy_was_deleted(string api)
    {
        await StoreServedAsync();
        await RestoredAsync(await EditAsync(45));

        if (api == "v4")
        {
            await EditAsync(50);
        }
        else
        {
            var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray()
                .Should().ContainSingle().Subject!.DeepClone();
            served["carbs"] = 50;
            using var edit = api == "v1"
                ? await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", served)
                : await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{served["_id"]}", new { carbs = 50 });
            if (api == "v3")
                edit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var live = (await LiveAsync()).Should().ContainSingle().Subject;
        live.Carbs.Should().Be(50);
        live.Id.Should().NotBe(_served);
        (await KeyOfAsync(live.Id)).Should().Be(FoodLogCarbs.Held(_log));
    }

    [Fact]
    public async Task An_edit_hands_the_food_lines_to_the_held_copy()
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();

        var held = await EditAsync(45);

        (await FoodLinesOfAsync()).Should().Equal(held);
    }

    [Fact]
    public async Task An_edit_that_dates_the_entry_before_a_clamped_writers_window_is_stored()
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();
        using var clamped = await CreateHistoryClampedClientAsync("Uploader");

        using var edit = await clamped.PutAsJsonAsync($"{Carbs}/{_served}", new { timestamp = _at.AddDays(-2), carbs = 45 });

        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        var held = (await LiveAsync()).Should().ContainSingle().Subject;
        held.Carbs.Should().Be(45);
        (await FoodLinesOfAsync()).Should().Equal(held.Id);
    }

    [Theory]
    [InlineData("INSERT", "carb_intakes", "NEW.sync_identifier LIKE '%:held'")]
    [InlineData("UPDATE", "treatment_foods", "NEW.carbs = 40")]
    public async Task An_edit_that_fails_part_way_leaves_the_served_entry_with_its_food_line(string write, string table, string refused)
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();
        await using (await RowRefusal.OfAsync(
            Fixture.MigratorConnectionString, write, table, refused, PostgresErrorCodes.StringDataRightTruncation))
        {
            (await PutAsync(45)).IsSuccessStatusCode.Should().BeFalse();
        }

        (await LiveAsync()).Should().Equal((_served, 40d));
        (await FoodLinesOfAsync()).Should().Equal(_served);
    }

    /// <summary>
    /// No index spans the two forms. The first restore is stopped at its save by a lock on its row, past the check
    /// that no other form is live, and the second runs into it there.
    /// </summary>
    [Fact]
    public async Task Restores_of_both_forms_at_once_bring_back_one()
    {
        await StoreServedAsync();
        var held = await EditAsync(45);
        (await AuthenticatedClient.DeleteAsync($"{Carbs}/{held}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await using var blocker = await TenantConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await blocker.QueryAsync("SELECT id FROM carb_intakes WHERE id = @served FOR UPDATE", r => r.GetGuid(0), ("served", _served));

        var first = RestoreAsync(_served);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 1, first);
        var second = RestoreAsync(held);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 2, first, second);
        await transaction.RollbackAsync();

        (await first).Should().Be(HttpStatusCode.OK);
        (await second).Should().Be(HttpStatusCode.Conflict);
        (await LiveAsync()).Should().Equal((_served, 40d));
    }

    /// <summary>The lock on the served row stops the first edit; the second read the row as live before it is replaced.</summary>
    [Fact]
    public async Task Of_two_edits_at_once_one_is_stored_and_the_other_is_refused()
    {
        await StoreServedAsync();
        await using var blocker = await TenantConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await blocker.QueryAsync("SELECT id FROM carb_intakes WHERE id = @served FOR UPDATE", r => r.GetGuid(0), ("served", _served));

        var first = PutAsync(45);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 1, first);
        var second = PutAsync(50);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 2, first, second);
        await transaction.RollbackAsync();

        HttpStatusCode[] answers = [(await first).StatusCode, (await second).StatusCode];
        answers.Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        (await LiveAsync()).Should().ContainSingle().Which.Carbs.Should().Be(answers[0] == HttpStatusCode.OK ? 45 : 50);
    }

    private Task StoreServedAsync() => ExecuteAsync(
        """
        INSERT INTO carb_intakes (id, tenant_id, data_source, sync_identifier, carbs, "timestamp")
        VALUES (@served, @tenant, @source, @live, 40, @at)
        """,
        ("source", DataSources.GoogleHealthConnector), ("live", FoodLogCarbs.Live(_log)), ("at", _at));

    private Task StoreFoodLineAsync() => ExecuteAsync(
        """
        INSERT INTO treatment_foods (id, tenant_id, carb_intake_id, portions, carbs, time_offset_minutes, sys_created_at, sys_updated_at)
        VALUES (gen_random_uuid(), @tenant, @served, 1, 40, 0, now(), now())
        """);

    /// <summary>The carb entries that have a food line.</summary>
    private async Task<List<Guid>> FoodLinesOfAsync()
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync("SELECT carb_intake_id FROM treatment_foods", r => r.GetGuid(0));
    }

    private async Task RestoredAsync(Guid held)
    {
        (await AuthenticatedClient.DeleteAsync($"{Carbs}/{held}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RestoreAsync(_served)).Should().Be(HttpStatusCode.OK);
        (await LiveAsync()).Should().Equal((_served, 40d));
    }

    private async Task<HttpStatusCode> RestoreAsync(Guid id) =>
        (await AuthenticatedClient.PostAsync($"{Carbs}/{id}/restore", null)).StatusCode;

    private Task<HttpResponseMessage> PutAsync(double carbs) =>
        AuthenticatedClient.PutAsJsonAsync($"{Carbs}/{_served}", new { timestamp = _at, carbs });

    private async Task<Guid> EditAsync(double carbs)
    {
        var response = await PutAsync(carbs);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["id"]!.GetValue<Guid>();
    }

    private async Task<List<(Guid Id, double Carbs)>> LiveAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"{Carbs}?limit=10"))!["data"]!.AsArray()
            .Select(c => (c!["id"]!.GetValue<Guid>(), c["carbs"]!.GetValue<double>()))];

    private async Task<string> KeyOfAsync(Guid id)
    {
        await using var conn = await TenantConnectionAsync();
        return (await conn.QueryAsync("SELECT sync_identifier FROM carb_intakes WHERE id = @id", r => r.GetString(0), ("id", id))).Single();
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await TenantConnectionAsync();
        (string, object)[] all = [("tenant", Fixture.TenantId), ("served", _served), .. parameters];
        await conn.ExecuteAsync(sql, [.. all.Where(p => sql.Contains("@" + p.Item1))]);
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
