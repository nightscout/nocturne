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
/// Which upload may take out the carbs served with a bolus. Carbs under the bolus's legacy id are the bolus's; any
/// others are their writer's, whatever is done to the bolus. The bolus here is uploaded by one credential, and the
/// carbs are stored in its group by the writer each test names.
/// </summary>
[Collection(ApiIntegrationShards.Twelve)]
[Trait("Category", "Integration")]
public class MealCarbsOwnerIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Sender = "the sender";
    private const string AnotherGrant = "another grant";
    private const string NoGrant = "no grant";
    private const string Uploader = "Uploader";

    private readonly DateTime _at = DateTime.UtcNow.AddHours(-2);

    [Theory]
    [InlineData(AnotherGrant, "", 1)]
    [InlineData(AnotherGrant, "own", 1)]
    [InlineData(NoGrant, "", 1)]
    [InlineData(NoGrant, "own", 1)]
    [InlineData(Sender, "", 0)]
    [InlineData(Sender, "own", 0)]
    public async Task A_bolus_taken_back_takes_only_the_carbs_its_sender_wrote(string writer, string key, int left)
    {
        foreach (var path in new[] { "/api/v1/treatments", "/api/v3/treatments/bulk", "PUT" })
        {
            var bolus = await UploadBolusAsync(AuthenticatedClient);
            await StoreCarbsAsync(bolus, writer, key.Length == 0 ? null : NewLegacyId());

            if (path == "PUT")
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Bolus(bolus, isValid: false));
            else
                await PostAsync(AuthenticatedClient, path, Bolus(bolus, isValid: false));

            (await LiveBolusesAsync(bolus)).Should().Be(0, path);
            (await GroupCarbsAsync(bolus)).Should().HaveCount(left, path);
        }
    }

    [Theory]
    [InlineData(AnotherGrant, null)]
    [InlineData(AnotherGrant, "one app")]
    [InlineData(NoGrant, null)]
    public async Task A_meal_taken_back_and_sent_again_counts_the_carbs_that_stayed_once(string writer, string? source)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient, source: source);
        await StoreCarbsAsync(bolus, writer, source: source);
        var stayed = (await GroupCarbsAsync(bolus)).Should().ContainSingle().Subject;
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false, source: source));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30, source: source));

        (await ShownCarbsAsync()).Should().Equal([stayed], "the other writer's record is neither copied nor changed");
        var served = (await ServedAsync()).Should().ContainSingle().Subject!;
        served["eventType"]!.GetValue<string>().Should().Be("Meal Bolus");
        served["carbs"]!.GetValue<double>().Should().Be(30);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30, source: source));

        (await ShownCarbsAsync()).Should().Equal(stayed);
    }

    [Fact]
    public async Task A_wizard_sent_again_onto_the_carbs_that_stayed_loses_them_when_a_person_deletes_both()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));
        var wizard = Bolus(bolus, carbs: 30);
        wizard["eventType"] = "Bolus Wizard";
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", wizard);
        (await ServedAsync()).Should().ContainSingle().Which!["carbs"]!.GetValue<double>().Should().Be(30);

        foreach (var route in new[] { "insulin/boluses", "nutrition/carbs" })
        {
            var rows = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray();
            (await AuthenticatedClient.DeleteAsync($"/api/v4/{route}/{rows.Single()!["id"]}")).IsSuccessStatusCode.Should().BeTrue();
        }

        (await ServedAsync()).Should().ContainSingle().Which!["carbs"].Should().BeNull();
    }

    [Fact]
    public async Task A_meal_taken_back_and_sent_again_by_its_served_id_counts_the_carbs_that_stayed_once()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        var served = await ServedIdAsync();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(served, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(served, carbs: 30));

        (await ShownCarbsAsync()).Should().ContainSingle();
        (await ServedAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_meal_that_had_carbs_of_its_own_beside_those_that_stayed_gets_them_back()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient, carbs: 30);
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));
        (await ShownCarbsAsync()).Should().ContainSingle();

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30));

        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(30, 30);
    }

    [Theory]
    [InlineData(45, 0)]
    [InlineData(30, 10)]
    public async Task A_meal_sent_again_with_other_carbs_than_those_that_stayed_stores_its_own(double carbs, int minutesLater)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        var stayed = (await GroupCarbsAsync(bolus)).Should().ContainSingle().Subject;
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: carbs, at: _at.AddMinutes(minutesLater)));

        (await ShownCarbsAsync()).Should().HaveCount(2).And.Contain(stayed);
    }

    [Fact]
    public async Task Equal_carbs_a_few_seconds_apart_that_were_never_in_one_meal_are_counted_as_two()
    {
        var other = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(other, AnotherGrant);
        var bolus = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, at: _at.AddSeconds(5)));
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false, at: _at.AddSeconds(5)));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30, at: _at.AddSeconds(5)));

        (await ShownCarbsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Equal_carbs_under_the_id_of_another_bolus_of_the_group_are_not_those_of_the_one_sent_again()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        var other = await UploadBolusAsync(AuthenticatedClient);
        await ExecuteAsync(
            "UPDATE boluses SET correlation_id = (SELECT correlation_id FROM boluses WHERE legacy_id = @key) WHERE legacy_id = @other",
            bolus, ("other", other));
        await StoreCarbsAsync(bolus, AnotherGrant, key: other);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30));

        (await ShownCarbsAsync()).Should().HaveCount(2);
    }

    /// <summary>A held food log is served to no client, so carbs that are left out for it would count nowhere they are read.</summary>
    [Fact]
    public async Task Carbs_equal_to_a_held_food_log_are_stored_when_their_bolus_is_sent_again()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, NoGrant);
        await ExecuteAsync(
            "UPDATE carb_intakes SET data_source = 'food-log', sync_identifier = @held WHERE tenant_id = @key",
            Fixture.TenantId, ("held", FoodLogCarbs.Held(Guid.CreateVersion7())));
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30));

        (await ServedAsync()).Should().ContainSingle().Subject!["carbs"]!.GetValue<double>().Should().Be(30);
    }

    /// <summary>A connector and a person both leave no writer, so only the source tells their records apart.</summary>
    [Theory]
    [InlineData("a connector", 0)]
    [InlineData("a person", 1)]
    public async Task A_connectors_bolus_taken_back_takes_only_the_carbs_of_its_source(string carbsSource, int left)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, NoGrant);
        await ExecuteAsync(
            """
            UPDATE boluses SET data_source = 'a connector', writer_grant_id = NULL WHERE legacy_id = @key;
            UPDATE carb_intakes SET data_source = @source;
            """,
            bolus, ("source", carbsSource));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        (await LiveBolusesAsync(bolus)).Should().Be(0);
        (await ShownCarbsAsync()).Should().HaveCount(left);
    }

    /// <summary>Loops dose from a served food log, so an edit of it takes it out of what they read (<c>FoodLogCarbHolds</c>).</summary>
    [Theory]
    [InlineData("post", false)]
    [InlineData("put", false)]
    [InlineData("put", true)]
    public async Task An_edit_of_a_meal_whose_carbs_are_a_served_food_log_holds_the_food_log(string edit, bool byLegacyId)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, NoGrant);
        var log = Guid.CreateVersion7();
        await ExecuteAsync(
            "UPDATE carb_intakes SET data_source = @source, sync_identifier = @live, fat_grams = 10 WHERE tenant_id = @key",
            Fixture.TenantId, ("source", DataSources.GoogleHealthConnector), ("live", FoodLogCarbs.Live(log)));
        var treatment = Bolus(byLegacyId ? bolus : await ServedIdAsync(), carbs: 55);

        await SendAsync(
            AuthenticatedClient, edit == "put" ? HttpMethod.Put : HttpMethod.Post, "/api/v1/treatments",
            edit == "put" ? treatment : new JsonArray(treatment));

        (await ColumnAsync<string>(
                "SELECT sync_identifier || '|' || carbs || '|' || fat_grams FROM carb_intakes WHERE tenant_id = @key AND deleted_at IS NULL",
                Fixture.TenantId))
            .Should().Equal($"{FoodLogCarbs.Held(log)}|55|10");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_put_that_leaves_only_the_carbs_of_a_meal_answers_them(bool byCarbsId)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        var carbsKey = NewLegacyId();
        await StoreCarbsAsync(bolus, AnotherGrant, carbsKey);
        await ExecuteAsync("UPDATE boluses SET legacy_id = NULL WHERE legacy_id = @key", bolus);
        var edited = Bolus(byCarbsId ? carbsKey : await ServedIdAsync(), carbs: 40);
        edited["eventType"] = "Carb Correction";
        edited.Remove("insulin");

        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", edited);

        (await ShownCarbsAsync()).Select(c => (c.Carbs, c.LegacyId)).Should().Equal((40.0, carbsKey));
    }

    /// <summary>An edit names the meal as it is served, carbs included, so what it leaves out is removed.</summary>
    [Theory]
    [InlineData("put", "")]
    [InlineData("put", "own")]
    [InlineData("patch", "")]
    [InlineData("patch", "own")]
    public async Task An_edit_that_leaves_out_the_carbs_of_another_writer_removes_them(string edit, string key)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant, key.Length == 0 ? null : NewLegacyId());
        var served = await ServedIdAsync();

        if (edit == "put")
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Bolus(served));
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{served}", new JsonObject { ["carbs"] = 0 });

        (await ShownCarbsAsync()).Should().BeEmpty();
        (await LiveBolusesAsync(bolus)).Should().Be(1);
    }

    [Fact]
    public async Task Carbs_the_meal_lost_before_it_was_taken_back_are_not_its_own_beside_those_that_stayed()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient, carbs: 30);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus));
        (await ShownCarbsAsync()).Should().BeEmpty();
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30));

        (await ShownCarbsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_meal_taken_back_twice_takes_the_carbs_that_stayed_with_it_last()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));
        var later = _at.AddMinutes(60);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, at: later));
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false, at: later));
        var stayed = await ShownCarbsAsync();
        stayed.Should().HaveCount(2);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 30, at: later));

        (await ShownCarbsAsync()).Should().BeEquivalentTo(stayed);
    }

    /// <summary>Reads serve a meal at the time of its bolus, so a bolus that moved is not served with the carbs that stayed.</summary>
    [Fact]
    public async Task A_bolus_sent_again_at_another_time_leaves_the_carbs_that_stayed_at_theirs()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, at: _at.AddMinutes(60)));

        var carbs = (await ServedAsync()).Where(t => t!["carbs"] is JsonValue v && v.GetValue<double>() > 0)
            .Should().ContainSingle().Subject!;
        carbs["created_at"]!.GetValue<string>().Should().StartWith(Iso(_at)[..16]);
    }

    /// <summary>A client that posted the carbs keeps the id it was answered, which names them and not the meal they joined.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("own", false)]
    [InlineData("", true)]
    [InlineData("own", true)]
    public async Task Carbs_taken_back_by_the_id_of_their_record_leave_the_bolus(string key, bool besideTheMeal)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant, key.Length == 0 ? null : NewLegacyId());
        var carbsId = (await ShownCarbsAsync()).Should().ContainSingle().Subject.Id.ToString("N")[..24];
        var invalid = new JsonObject
        {
            ["_id"] = carbsId,
            ["eventType"] = "Carb Correction",
            ["carbs"] = 30,
            ["created_at"] = Iso(_at),
            ["isValid"] = false,
        };

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", besideTheMeal ? [Bolus(bolus, carbs: 30), invalid] : [invalid]);

        (await LiveBolusesAsync(bolus)).Should().Be(1);
        (await ShownCarbsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("own")]
    public async Task Carbs_sent_and_taken_back_in_one_batch_by_the_id_of_their_record_leave_the_bolus(string key)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant, key.Length == 0 ? null : NewLegacyId());
        var carbsId = (await ShownCarbsAsync()).Should().ContainSingle().Subject.Id.ToString("N")[..24];
        JsonObject Carbs(bool isValid) => new()
        {
            ["_id"] = carbsId, ["eventType"] = "Carb Correction", ["carbs"] = 25, ["created_at"] = Iso(_at), ["isValid"] = isValid,
        };

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Carbs(isValid: true), Carbs(isValid: false));

        (await LiveBolusesAsync(bolus)).Should().Be(1);
        (await ShownCarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_bolus_taken_back_leaves_the_carbs_under_the_id_of_another_bolus_of_its_group()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        var other = await UploadBolusAsync(AuthenticatedClient);
        await ExecuteAsync(
            "UPDATE boluses SET correlation_id = (SELECT correlation_id FROM boluses WHERE legacy_id = @key) WHERE legacy_id = @other",
            bolus, ("other", other));
        await StoreCarbsAsync(bolus, Sender, key: other);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        (await ShownCarbsAsync()).Should().ContainSingle();
        (await LiveBolusesAsync(other)).Should().Be(1);
    }

    [Fact]
    public async Task A_meal_edited_to_carbs_alone_is_served_under_the_id_it_was_edited_by()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        var edited = Bolus(await ServedIdAsync(), carbs: 25);
        edited["eventType"] = "Carb Correction";
        edited.Remove("insulin");

        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", edited);

        (await ServedAsync()).Should().ContainSingle().Subject!["carbs"]!.GetValue<double>().Should().Be(25);
        (await ShownCarbsAsync()).Should().ContainSingle();
        (await LiveBolusesAsync(bolus)).Should().Be(0);
    }

    [Theory]
    [InlineData("post", AnotherGrant, 1)]
    [InlineData("put", AnotherGrant, 1)]
    [InlineData("patch", AnotherGrant, 1)]
    [InlineData("post", NoGrant, 1)]
    [InlineData("put", NoGrant, 1)]
    [InlineData("patch", NoGrant, 1)]
    [InlineData("post", Sender, 0)]
    [InlineData("put", Sender, 0)]
    [InlineData("patch", Sender, 0)]
    public async Task An_edit_of_a_bolus_leaves_the_carbs_of_another_writer_theirs(string edit, string writer, int left)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, writer);
        var served = await ServedIdAsync();

        switch (edit)
        {
            case "post":
                await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(served, carbs: 35));
                break;
            case "put":
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Bolus(served, carbs: 35));
                break;
            default:
                await SendAsync(
                    AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{served}", new JsonObject { ["carbs"] = 35 });
                break;
        }

        var meal = (await ServedAsync()).Should().ContainSingle().Subject!;
        meal["_id"]!.GetValue<string>().Should().Be(served, "the meal keeps its id");
        meal["carbs"]!.GetValue<double>().Should().Be(35);
        (await ShownCarbsAsync()).Should().ContainSingle("the edit stores no second carbs");

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));

        (await LiveBolusesAsync(bolus)).Should().Be(0);
        (await ShownCarbsAsync()).Should().HaveCount(left);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task A_batch_that_names_a_meal_by_two_ids_leaves_the_carbs_of_another_writer(bool invalidLast, int boluses)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, AnotherGrant);
        var valid = Bolus(await ServedIdAsync(), carbs: 30);
        var invalid = Bolus(bolus, isValid: false);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", invalidLast ? [valid, invalid] : [invalid, valid]);

        (await LiveBolusesAsync(bolus)).Should().Be(boluses);
        (await ShownCarbsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_taken_back_by_their_own_id_leave_the_bolus_they_were_served_with(bool inOneBatch)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        var carbsKey = NewLegacyId();
        await StoreCarbsAsync(bolus, AnotherGrant, carbsKey);
        await ExecuteAsync("UPDATE boluses SET legacy_id = NULL WHERE legacy_id = @key", bolus);
        var valid = Bolus(await ServedIdAsync(), carbs: 30);
        var invalid = new JsonObject
        {
            ["_id"] = carbsKey,
            ["eventType"] = "Carb Correction",
            ["carbs"] = 30,
            ["created_at"] = Iso(_at),
            ["isValid"] = false,
        };

        if (inOneBatch)
        {
            await PostAsync(AuthenticatedClient, "/api/v1/treatments", valid, invalid);
        }
        else
        {
            await PostAsync(AuthenticatedClient, "/api/v1/treatments", valid);
            await PostAsync(AuthenticatedClient, "/api/v1/treatments", invalid);
        }

        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE tenant_id = @key AND deleted_at IS NULL", Fixture.TenantId))
            .Should().Equal(2);
        (await ShownCarbsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, AnotherGrant, 1)]
    [InlineData(true, AnotherGrant, 1)]
    [InlineData(false, NoGrant, 1)]
    [InlineData(true, NoGrant, 1)]
    [InlineData(false, Sender, 0)]
    [InlineData(true, Sender, 0)]
    public async Task A_bolus_sent_again_without_carbs_leaves_those_another_writer_keyed(bool clamped, string writer, int left)
    {
        using var limited = await CreateHistoryClampedClientAsync(Uploader);
        var client = clamped ? limited : AuthenticatedClient;
        var bolus = await UploadBolusAsync(client);
        await StoreCarbsAsync(bolus, writer, NewLegacyId());

        await PostAsync(client, "/api/v1/treatments", Bolus(bolus));
        await PostAsync(client, "/api/v1/treatments", Bolus(bolus));

        (await GroupCarbsAsync(bolus)).Should().HaveCount(left);
    }

    /// <summary>Its sender wrote the carbs too, so only the time they are stored at keeps them.</summary>
    [Theory]
    [InlineData("v1 post", false)]
    [InlineData("v1 post", true)]
    [InlineData("v1 put", false)]
    [InlineData("v3 post", false)]
    [InlineData("v3 post", true)]
    public async Task A_bolus_sent_again_without_an_id_leaves_the_carbs_of_its_meal_at_another_time(string route, bool keyed)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, Sender, keyed ? bolus : null);
        await ExecuteAsync(
            """UPDATE carb_intakes SET "timestamp" = "timestamp" + interval '10 minutes' WHERE tenant_id = @key""", Fixture.TenantId);
        var carbs = await ShownCarbsAsync();
        var again = Bolus(bolus);
        again.Remove("_id");

        await (route switch
        {
            "v1 post" => PostAsync(AuthenticatedClient, "/api/v1/treatments", again),
            "v1 put" => SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", again),
            _ => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", again),
        });

        (await ShownCarbsAsync()).Select(c => (c.Id, c.Carbs, c.Timestamp)).Should().Equal(carbs.Select(c => (c.Id, c.Carbs, c.Timestamp)));
        (await InsulinAsync()).Should().Equal(2);
    }

    [Theory]
    [InlineData(AnotherGrant, 1)]
    [InlineData(NoGrant, 1)]
    [InlineData(Sender, 0)]
    public async Task A_meal_with_no_legacy_id_sent_again_by_its_served_id_without_carbs_leaves_those_of_another_writer(
        string writer, int left)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, writer);
        await ExecuteAsync("UPDATE boluses SET legacy_id = NULL WHERE legacy_id = @key", bolus);
        var served = await ServedIdAsync();

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(served));
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(served));

        (await ShownCarbsAsync()).Should().HaveCount(left);
    }

    /// <summary>Deleted as the user's, the old carbs would refuse the new ones their sync key, at each re-send too.</summary>
    [Fact]
    public async Task Carbs_sent_with_the_sync_key_of_those_their_sender_takes_out_of_a_meal_are_stored()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient, source: "loop");
        var (replaced, added, syncIdentifier) = (NewLegacyId(), NewLegacyId(), Guid.NewGuid().ToString());
        await StoreCarbsAsync(bolus, Sender, replaced, source: "loop");
        await ExecuteAsync(
            "UPDATE carb_intakes SET sync_identifier = @sync WHERE legacy_id = @key", replaced, ("sync", syncIdentifier));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, source: "loop"), new JsonObject
        {
            ["_id"] = added, ["eventType"] = "Carb Correction", ["carbs"] = 45, ["created_at"] = Iso(_at),
            ["syncIdentifier"] = syncIdentifier, ["data_source"] = "loop",
        });

        (await ShownCarbsAsync()).Select(c => (c.LegacyId, c.Carbs)).Should().Equal((added, 45.0));
        (await ColumnAsync<bool>("SELECT deleted_by_user FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NOT NULL", replaced))
            .Should().Equal(false);
    }

    /// <summary>
    /// The carbs are a document of their own to the app that sent them, whoever added a bolus to them since, so a write
    /// that names them by an id of theirs never reaches the bolus.
    /// </summary>
    [Theory]
    [InlineData("own", "v1 put")]
    [InlineData("own", "v3 put")]
    [InlineData("own", "v3 patch")]
    [InlineData("own", "v1 post")]
    [InlineData("own", "v3 post")]
    [InlineData("record", "v1 put")]
    [InlineData("record", "v3 put")]
    [InlineData("record", "v3 patch")]
    [InlineData("record", "v1 post")]
    [InlineData("record", "v3 post")]
    [InlineData("unkeyed", "v1 put")]
    [InlineData("unkeyed", "v3 put")]
    [InlineData("unkeyed", "v3 patch")]
    [InlineData("unkeyed", "v1 post")]
    [InlineData("unkeyed", "v3 post")]
    public async Task An_edit_by_an_id_of_the_carbs_leaves_the_bolus(string named, string write)
    {
        var (bolus, id) = await MealNamedByItsCarbsAsync(named);
        var served = await ServedIdAsync();

        await WriteCarbsAsync(write, id, 40);

        (await InsulinAsync()).Should().Equal(2);
        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(40);
        var meal = (await ServedAsync()).Should().ContainSingle().Subject!;
        meal["_id"]!.GetValue<string>().Should().Be(served);
        (meal["insulin"]!.GetValue<double>(), meal["carbs"]!.GetValue<double>()).Should().Be((2, 40));
        (await LiveBolusesAsync(bolus)).Should().Be(1);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, isValid: false));
        (await ShownCarbsAsync()).Should().ContainSingle("the edit did not make the carbs the bolus's");
    }

    /// <summary>A v3 client deletes by the id its write was answered with.</summary>
    [Theory]
    [InlineData("own")]
    [InlineData("record")]
    [InlineData("unkeyed")]
    public async Task A_v3_post_of_the_carbs_answers_an_id_that_leaves_the_bolus(string named)
    {
        var (_, id) = await MealNamedByItsCarbsAsync(named);
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", Carbs(id, 40));
        var answered = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["identifier"]!.GetValue<string>();

        (await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{answered}")).IsSuccessStatusCode.Should().BeTrue();

        (await InsulinAsync()).Should().Equal(2);
        (await ShownCarbsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("own", "delete")]
    [InlineData("own", "invalid put")]
    [InlineData("record", "delete")]
    [InlineData("record", "invalid put")]
    [InlineData("unkeyed", "delete")]
    [InlineData("unkeyed", "invalid put")]
    public async Task A_delete_by_an_id_of_the_carbs_leaves_the_bolus(string named, string delete)
    {
        var (_, id) = await MealNamedByItsCarbsAsync(named);

        if (delete == "delete")
            (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).IsSuccessStatusCode.Should().BeTrue();
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", Carbs(id, 30, isValid: false));

        (await ShownCarbsAsync()).Should().BeEmpty();
        (await InsulinAsync()).Should().Equal(2);
        (await ServedAsync()).Should().ContainSingle().Subject!["insulin"]!.GetValue<double>().Should().Be(2);
    }

    /// <summary>In Nightscout the carbs' document takes the insulin and the other document keeps its own, so both count.</summary>
    [Theory]
    [InlineData("own", "put", 3)]
    [InlineData("own", "put", 1)]
    [InlineData("own", "post", 3)]
    [InlineData("record", "put", 3)]
    [InlineData("record", "post", 1)]
    [InlineData("unkeyed", "put", 3)]
    [InlineData("unkeyed", "post", 3)]
    [InlineData("own", "v3 post", 3)]
    [InlineData("record", "v3 post", 1)]
    [InlineData("unkeyed", "v3 post", 3)]
    public async Task Insulin_sent_with_the_carbs_is_a_dose_beside_the_one_stored(string named, string write, double insulin)
    {
        var (_, id) = await MealNamedByItsCarbsAsync(named);
        var sent = Bolus(id, carbs: 40);
        sent["insulin"] = insulin;
        // A v3 write may not change the type
        if (write == "v3 post")
            sent["eventType"] = "Carb Correction";

        for (var time = 0; time < 2; time++)
        {
            await (write switch
            {
                "put" => SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", sent.DeepClone()),
                "post" => PostAsync(AuthenticatedClient, "/api/v1/treatments", sent.DeepClone().AsObject()),
                _ => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", sent.DeepClone()),
            });

            (await InsulinAsync()).Should().BeEquivalentTo([2, insulin]);
            (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(40);
        }
    }

    /// <summary>A dose the carbs' document took is served apart from its carbs while the other bolus is larger.</summary>
    [Fact]
    public async Task A_patch_of_carbs_that_took_a_smaller_dose_keeps_the_carbs()
    {
        var (_, id) = await MealNamedByItsCarbsAsync("own");
        var sent = Bolus(id, carbs: 40);
        sent["insulin"] = 1;
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", sent);

        await SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { ["notes"] = "synthetic text" });

        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(40);
        (await InsulinAsync()).Should().BeEquivalentTo([2.0, 1.0]);
    }

    /// <summary>A read by the id of the carbs answers the meal, and a client that sends that back sends the meal.</summary>
    [Fact]
    public async Task A_meal_read_by_the_id_of_its_carbs_and_put_back_there_adds_no_dose()
    {
        var (_, id) = await MealNamedByItsCarbsAsync("own");
        var read = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/treatments/{id}"))!["result"]!.AsObject();
        read["carbs"] = 45;

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v3/treatments/{id}", read.DeepClone());

        (await InsulinAsync()).Should().Equal(2);
        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(45);
    }

    [Fact]
    public async Task A_meal_put_back_to_v1_under_the_id_of_its_carbs_adds_no_dose()
    {
        var (_, id) = await MealNamedByItsCarbsAsync("own");
        var read = Bolus(await ServedIdAsync(), carbs: 45);

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v1/treatments/{id}", read);

        (await InsulinAsync()).Should().Equal(2);
        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(45);
    }

    /// <summary>The bolus and the carbs have no legacy id here, so the batch gives each document's records one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_with_the_meal_and_its_carbs_each_by_its_own_id_stores_the_carbs_once(bool mealFirst)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        await StoreCarbsAsync(bolus, Sender);
        await ExecuteAsync("UPDATE boluses SET legacy_id = NULL WHERE legacy_id = @key", bolus);
        var meal = Bolus(await ServedIdAsync(), carbs: 30);
        var carbs = Carbs((await ShownCarbsAsync()).Should().ContainSingle().Subject.Id.ToString("N")[..24], 30);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", mealFirst ? [meal, carbs] : [carbs, meal]);

        (await InsulinAsync()).Should().Equal(2);
        (await ColumnAsync<double>("SELECT carbs FROM carb_intakes WHERE tenant_id = @key AND deleted_at IS NULL", Fixture.TenantId))
            .Should().Equal([30], "no copy of them is stored either");
    }

    /// <summary>Its app sends the meal again at its next sync. Reads serve the other writer's larger carbs with the bolus.</summary>
    [Fact]
    public async Task A_meal_sent_again_after_its_own_carbs_were_deleted_is_not_written_onto_the_others()
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient, carbs: 24);
        var own = (await ShownCarbsAsync()).Should().ContainSingle().Subject.Id.ToString("N")[..24];
        await StoreCarbsAsync(bolus, AnotherGrant, NewLegacyId());
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{own}")).IsSuccessStatusCode.Should().BeTrue();
        (await InsulinAsync()).Should().Equal(2);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Bolus(bolus, carbs: 24));

        (await ShownCarbsAsync()).Select(c => c.Carbs).Should().Equal(30);
        (await InsulinAsync()).Should().Equal(2);
    }

    /// <summary>A meal sent as one document is one document under every id it has.</summary>
    [Fact]
    public async Task Carbs_under_the_id_of_their_bolus_name_the_meal()
    {
        await UploadBolusAsync(AuthenticatedClient, carbs: 30);
        var record = (await ShownCarbsAsync()).Should().ContainSingle().Subject.Id.ToString("N")[..24];

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{record}")).IsSuccessStatusCode.Should().BeTrue();

        (await ShownCarbsAsync()).Should().BeEmpty();
        (await InsulinAsync()).Should().BeEmpty();
    }

    /// <summary>A bolus of 2 U and another writer's 30 g beside it, and the id of the carbs that <paramref name="named"/> says.</summary>
    private async Task<(string Bolus, string CarbsId)> MealNamedByItsCarbsAsync(string named)
    {
        var bolus = await UploadBolusAsync(AuthenticatedClient);
        var key = named == "unkeyed" ? null : NewLegacyId();
        await StoreCarbsAsync(bolus, AnotherGrant, key);
        var row = (await ShownCarbsAsync()).Should().ContainSingle().Subject.Id;
        return (bolus, named == "own" ? key! : row.ToString("N")[..24]);
    }

    private JsonObject Carbs(string id, double carbs, bool? isValid = null)
    {
        var treatment = new JsonObject
        {
            ["_id"] = id,
            ["eventType"] = "Carb Correction",
            ["carbs"] = carbs,
            ["created_at"] = Iso(_at),
        };
        if (isValid is not null)
            treatment["isValid"] = isValid;
        return treatment;
    }

    private Task WriteCarbsAsync(string write, string id, double carbs)
    {
        var sent = Carbs(id, carbs);
        if (write == "v3 put")
            sent.Remove("_id");
        return write switch
        {
            "v1 put" => SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", sent),
            "v1 post" => PostAsync(AuthenticatedClient, "/api/v1/treatments", sent),
            "v3 post" => SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", sent),
            "v3 put" => SendAsync(AuthenticatedClient, HttpMethod.Put, $"/api/v3/treatments/{id}", sent),
            _ => SendAsync(AuthenticatedClient, HttpMethod.Patch, $"/api/v3/treatments/{id}", new JsonObject { ["carbs"] = carbs }),
        };
    }

    private Task<List<double>> InsulinAsync() => ColumnAsync<double>(
        "SELECT insulin FROM boluses WHERE tenant_id = @key AND deleted_at IS NULL AND NOT is_duplicate", Fixture.TenantId);

    private JsonObject Bolus(string id, double? carbs = null, bool? isValid = null, string? source = null, DateTime? at = null)
    {
        var treatment = new JsonObject
        {
            ["_id"] = id,
            ["eventType"] = "Meal Bolus",
            ["insulin"] = 2.0,
            ["created_at"] = Iso(at ?? _at),
            ["enteredBy"] = "loop",
        };
        if (carbs is not null)
            treatment["carbs"] = carbs;
        if (isValid is not null)
            treatment["isValid"] = isValid;
        if (source is not null)
            treatment["data_source"] = source;
        return treatment;
    }

    private async Task<string> UploadBolusAsync(HttpClient client, double? carbs = null, string? source = null)
    {
        var id = NewLegacyId();
        await PostAsync(client, "/api/v1/treatments", Bolus(id, carbs, source: source));
        return id;
    }

    /// <summary>Stores 30 g in the group of <paramref name="bolus"/>, at its time and of its source.</summary>
    private async Task StoreCarbsAsync(
        string bolus, string writer, string? key = null, string? source = null)
    {
        Guid? grant = writer switch
        {
            Sender => await WriterOfAsync(bolus),
            AnotherGrant => await AnotherGrantAsync(),
            _ => null,
        };
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, correlation_id, carbs, writer_grant_id, "timestamp")
            SELECT @id, tenant_id, @carbsKey, data_source, correlation_id, 30, @writer, "timestamp"
            FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL
            """,
            bolus, ("id", Guid.CreateVersion7()), ("carbsKey", (object?)key ?? DBNull.Value),
            ("writer", (object?)grant ?? DBNull.Value));
        (await GroupCarbsAsync(bolus)).Should().NotBeEmpty();
        (await ColumnAsync<string>("SELECT coalesce(data_source, '') FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", bolus))
            .Should().Equal([source ?? ""], "the source of the bolus is the one the test names");
    }

    private async Task<Guid> WriterOfAsync(string bolus) =>
        (await ColumnAsync<Guid>("SELECT writer_grant_id FROM boluses WHERE legacy_id = @key", bolus)).Should().ContainSingle().Subject;

    private async Task<Guid> AnotherGrantAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Another App");
        return (await ColumnAsync<Guid>("SELECT id FROM oauth_grants WHERE subject_id = @key", subject)).Should().ContainSingle().Subject;
    }

    private sealed record StoredCarbs(Guid Id, double Carbs, string? LegacyId, DateTime Timestamp);

    private Task<List<StoredCarbs>> GroupCarbsAsync(string bolus) => CarbsAsync(
        """
        SELECT id, carbs, legacy_id, "timestamp" FROM carb_intakes
        WHERE deleted_at IS NULL AND correlation_id IN (SELECT correlation_id FROM boluses WHERE legacy_id = @key)
        """, bolus);

    /// <summary>Every carb intake that counts: live, and not a copy of another.</summary>
    private Task<List<StoredCarbs>> ShownCarbsAsync() => CarbsAsync(
        """
        SELECT id, carbs, legacy_id, "timestamp" FROM carb_intakes WHERE tenant_id = @key AND deleted_at IS NULL AND NOT is_duplicate
        """, Fixture.TenantId);

    private async Task<List<StoredCarbs>> CarbsAsync(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync(
            sql,
            r => new StoredCarbs(r.GetGuid(0), r.GetDouble(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetDateTime(3)),
            ("key", key));
    }

    private async Task<int> LiveBolusesAsync(string bolus) =>
        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", bolus)).Count;

    private async Task<JsonArray> ServedAsync() =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=100"))!.AsArray();

    private async Task<string> ServedIdAsync() =>
        (await ServedAsync()).Should().ContainSingle().Subject!["_id"]!.GetValue<string>();

    private static string NewLegacyId() => Guid.NewGuid().ToString("N")[..24];

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static Task PostAsync(HttpClient client, string path, params JsonObject[] treatments) =>
        SendAsync(client, HttpMethod.Post, path, new JsonArray([.. treatments]));

    private static async Task SendAsync(HttpClient client, HttpMethod method, string path, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        var response = await client.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue("{0} {1} answered {2}", method, path, await response.Content.ReadAsStringAsync());
    }

    private async Task<List<T>> ColumnAsync<T>(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync(sql, reader => reader.GetFieldValue<T>(0), ("key", key));
    }

    private async Task ExecuteAsync(string sql, object key, params (string Name, object Value)[] parameters)
    {
        await using var conn = await TenantConnectionAsync();
        await conn.ExecuteAsync(sql, [("key", key), .. parameters]);
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
