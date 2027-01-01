using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Helpers;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An uploader on a credential limited to 24 hours re-sends a record stored before its window. The
/// stored rows it reaches stay in their correlation group, so the re-send adds no second row to the
/// group and the parts of the group with no legacy id of their own are written under the group's id.
/// </summary>
[Collection(ApiIntegrationShards.Thirteen)]
[Trait("Category", "Integration")]
public class HistoryClampedResendIntegrationTests : ApiIntegrationTestBase
{
    public HistoryClampedResendIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact]
    public async Task A_resent_status_stored_before_the_window_keeps_its_group_and_adds_no_extras()
    {
        var at = ThreeDaysAgo();
        var status = Status(at, withExtras: true);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", status);
        var group = (await ColumnAsync<Guid>(SnapshotGroup, Id(status))).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", status);

        (await ColumnAsync<Guid>(SnapshotGroup, Id(status))).Should().Equal([group]);
        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().Equal([group], "the stored extras row holds the re-send off");
        (await ColumnAsync<Guid>(ReportsAt, at)).Should().Equal([group]);
    }

    [Fact]
    public async Task A_resent_status_stored_before_the_window_without_extras_gains_them_in_its_group()
    {
        var at = ThreeDaysAgo();
        var stored = Status(at, withExtras: false);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", stored);
        var group = (await ColumnAsync<Guid>(SnapshotGroup, Id(stored))).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", Status(at, withExtras: true, id: Id(stored)));

        (await ColumnAsync<Guid>(SnapshotGroup, Id(stored))).Should().Equal([group]);
        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().Equal([group]);
        (await ColumnAsync<Guid>(ReportsAt, at)).Should().Equal([group]);
    }

    [Fact]
    public async Task A_resent_status_that_adds_an_aps_part_writes_it_in_its_group_and_a_delete_takes_the_group()
    {
        var at = ThreeDaysAgo();
        var stored = Status(at, withExtras: true);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", stored);
        var group = (await ColumnAsync<Guid>(SnapshotGroup, Id(stored))).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var resent = Status(at, withExtras: true, id: Id(stored));
        resent["loop"] = new { timestamp = Iso(at), iob = new { iob = 1.2, timestamp = Iso(at) } };
        var answer = await PostAsync(clamped, "/api/v1/devicestatus", resent);

        answer.Should().NotContain(group.ToString(), "the group's id is a hidden row's stored value");
        (await ColumnAsync<Guid>(ApsGroup, Id(stored))).Should().Equal([group]);
        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().Equal([group]);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{Id(stored)}")).EnsureSuccessStatusCode();

        (await ColumnAsync<Guid>(ApsGroup, Id(stored))).Should().BeEmpty();
        (await ColumnAsync<Guid>(SnapshotGroup, Id(stored))).Should().BeEmpty();
        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().BeEmpty();
        (await ColumnAsync<Guid>(ReportsAt, at)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_resent_extras_only_status_stored_before_the_window_adds_no_second_extras_row()
    {
        var at = ThreeDaysAgo();
        var status = new Dictionary<string, object>
        {
            ["_id"] = NewLegacyId(),
            ["created_at"] = Iso(at),
            ["mills"] = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            ["device"] = "xdripjs://rig",
            ["xdripjs"] = new { state = 6, stateString = "OK" },
        };
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", status);
        var group = (await ColumnAsync<Guid>(ExtrasAt, at)).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", status);

        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().Equal([group]);
    }

    [Fact]
    public async Task A_resent_meal_bolus_stored_before_the_window_with_no_carbs_invalidates_its_carbs()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object Treatment(double carbs) => new
        {
            _id = id,
            eventType = "Meal Bolus",
            insulin = 2.0,
            carbs,
            created_at = Iso(at),
            enteredBy = "loop",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Treatment(20.0) });
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Treatment(0.0) });

        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().BeEmpty();
        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([2.0]);
    }

    [Fact]
    public async Task A_resent_meal_bolus_with_no_carbs_leaves_the_hidden_carbs_of_another_meal_at_its_time()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var other = NewLegacyId();
        object Treatment(string key, double carbs) => new
        {
            _id = key,
            eventType = "Meal Bolus",
            insulin = 2.0,
            carbs,
            created_at = Iso(at),
            enteredBy = "loop",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Treatment(id, 20.0), Treatment(other, 30.0) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Treatment(id, 0.0) });

        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().BeEmpty();
        (await ColumnAsync<Guid>(LiveCarbs, other)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_meal_whose_bolus_alone_is_stored_before_the_window_gains_its_carbs_in_the_group_unanswered()
    {
        var at = ThreeDaysAgo();
        var syncIdentifier = Guid.NewGuid().ToString();
        var group = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, data_source, sync_identifier, correlation_id, insulin, automatic, "timestamp")
            VALUES (@id, @tenant, 'aaps', @key, @group, 3, false, @at)
            """,
            syncIdentifier, ("id", Guid.CreateVersion7()), ("group", group), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var response = await clamped.PostAsJsonAsync("/api/v4/nutrition/meals", new
        {
            timestamp = new DateTimeOffset(at),
            insulin = 3.0,
            carbs = 30.0,
            dataSource = "aaps",
            syncIdentifier,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await ColumnAsync<Guid>("SELECT correlation_id FROM carb_intakes WHERE sync_identifier = @key", syncIdentifier))
            .Should().Equal([group]);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(group.ToString());
    }

    [Fact]
    public async Task A_resent_treatment_stored_before_the_window_keeps_its_group()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object Treatment(double insulin) => new
        {
            _id = id,
            eventType = "Meal Bolus",
            insulin,
            carbs = 20.0,
            created_at = Iso(at),
            enteredBy = "loop",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Treatment(2.0) });
        var group = (await ColumnAsync<Guid>("SELECT correlation_id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().ContainSingle().Subject;
        (await ColumnAsync<Guid>("SELECT correlation_id FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([group]);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Treatment(2.5) });

        (await ColumnAsync<Guid>("SELECT correlation_id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([group]);
        (await ColumnAsync<Guid>("SELECT correlation_id FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([group]);
        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([2.5]);
    }

    [Fact]
    public async Task A_meal_whose_carbs_the_user_deleted_before_the_window_is_refused_whole()
    {
        var at = ThreeDaysAgo();
        var syncIdentifier = Guid.NewGuid().ToString();
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, data_source, sync_identifier, carbs, "timestamp", deleted_at, deleted_by_user)
            VALUES (@id, @tenant, 'aaps', @key, 30, @at, @at, true)
            """,
            syncIdentifier, ("id", Guid.CreateVersion7()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var response = await clamped.PostAsJsonAsync("/api/v4/nutrition/meals", new
        {
            timestamp = new DateTimeOffset(at),
            insulin = 3.0,
            carbs = 30.0,
            dataSource = "aaps",
            syncIdentifier,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE sync_identifier = @key", syncIdentifier))
            .Should().BeEmpty("the refusal comes before either half is written");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_resent_profile_switch_stored_before_the_window_stays_as_stored_and_is_answered(bool movedIntoTheWindow)
    {
        var at = ThreeDaysAgo();
        var resentAt = movedIntoTheWindow ? DateTime.UtcNow.AddHours(-1) : at;
        var id = NewLegacyId();
        object Treatment(double percentage, DateTime time) => new
        {
            _id = id,
            eventType = "Profile Switch",
            profile = "Day",
            percentage,
            duration = 60,
            created_at = Iso(time),
            enteredBy = "loop",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Treatment(110, at) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var posted = await PostAsync(clamped, "/api/v1/treatments", new[] { Treatment(120, resentAt) });
        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", Treatment(130, resentAt));

        JsonNode.Parse(posted)!.AsArray().Should().ContainSingle()
            .Which!.AsObject().ContainsKey(TreatmentEcho.RefusalMember).Should().BeFalse();
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await put.Content.ReadAsStringAsync()).Should().BeOfType<JsonObject>(
            "a v1 save answers an empty array only for a treatment the user deleted");
        (await ColumnAsync<int>(LiveActivationPercentage, id)).Should().Equal(
            [110], "a hidden activation's neighbours need a settle a clamped write cannot read");
        (await ColumnAsync<DateTime?>(LiveActivationEnd, id)).Should().Equal([at.AddHours(1)]);
    }

    /// <summary>
    /// A switch that ended before the window, sent again through the V4 API under its key. Sent an hour long inside a
    /// temporary switch the credential reads, it would end that one too.
    /// </summary>
    [Theory]
    [InlineData(-50, null, HttpStatusCode.OK)]
    [InlineData(-48, 60, HttpStatusCode.OK)]
    [InlineData(-27, 60, HttpStatusCode.OK)]
    [InlineData(-2, 60, HttpStatusCode.Conflict)]
    [InlineData(-27, 600, HttpStatusCode.Conflict)]
    [InlineData(-27, null, HttpStatusCode.Conflict)]
    public async Task An_uploaded_profile_switch_stored_before_the_window_stays_as_stored_with_its_neighbours(
        int resentAtHours, int? resentMinutes, HttpStatusCode expected)
    {
        var now = DateTime.UtcNow;
        now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var source = $"uploader-{NewLegacyId()}";
        object Switch(string key, int atHours, int? minutes, string? notes = null) => new
        {
            timestamp = Iso(now.AddHours(atHours)),
            dataSource = source,
            syncIdentifier = key,
            baseProfileName = key,
            durationMinutes = minutes,
            notes,
        };
        const string uploads = "/api/v4/profile/activations/uploads";
        foreach (var made in new[]
        {
            Switch("Weekday", -80, null),
            Switch("Weekend", -50, null, "the stored note"),
            Switch("Night", -30, null),
            Switch("Sport", -28, 600),
        })
            (await AuthenticatedClient.PostAsJsonAsync(uploads, made)).StatusCode.Should().Be(HttpStatusCode.Created);

        const string stored = """
            SELECT concat_ws(' ', base_profile_name, round(extract(epoch FROM start_timestamp - @now) / 3600),
                round(extract(epoch FROM end_timestamp - @now) / 3600), requested_duration_ms, additional_properties, sys_updated_at)
            FROM profile_activations WHERE data_source = @key AND deleted_at IS NULL ORDER BY start_timestamp
            """;
        async Task<List<string>> StoredAsync()
        {
            await using var conn = await TenantConnectionAsync();
            return await conn.QueryAsync(stored, reader => reader.GetString(0), ("key", source), ("now", now));
        }
        var before = await StoredAsync();
        before.Should().HaveCount(4);
        before[0].Should().StartWith("Weekday -80 -50");
        before[1].Should().StartWith("Weekend -50 -30");
        before[3].Should().StartWith("Sport -28 -18");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var response = await clamped.PostAsJsonAsync(uploads, Switch("Weekend", resentAtHours, resentMinutes));

        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, answer);
        (await StoredAsync()).Should().Equal(before);
        answer.Should().NotContain("the stored note");
        if (expected != HttpStatusCode.OK)
            return;

        long Mills(double hours) => new DateTimeOffset(now.AddHours(hours)).ToUnixTimeMilliseconds();
        var answered = JsonNode.Parse(answer)!;
        answered["startMills"]!.GetValue<long>().Should().Be(Mills(resentAtHours));
        answered["endMills"]!.GetValue<long>().Should().Be(
            Mills(resentMinutes is { } minutes ? resentAtHours + minutes / 60.0 : -30), "the next switch the credential reads starts there");
    }

    private const string LinkedByServer = "a pump the server links the resend to, and not the stored switch";

    public static TheoryData<string, object?, HttpStatusCode> ChangesToAConfirmedSwitch => new()
    {
        { "", null, HttpStatusCode.OK },
        { LinkedByServer, null, HttpStatusCode.OK },
        { "timestamp", -70, HttpStatusCode.Conflict },
        { "timestamp", -2, HttpStatusCode.Conflict },
        { "baseProfileName", "Weekend", HttpStatusCode.Conflict },
        { "percentage", 120, HttpStatusCode.Conflict },
        { "timeshiftHours", 1, HttpStatusCode.Conflict },
        { "durationMinutes", 6000, HttpStatusCode.Conflict },
        { "notes", "another note", HttpStatusCode.Conflict },
        { "notes", null, HttpStatusCode.Conflict },
        { "enteredBy", "another", HttpStatusCode.Conflict },
        { "device", "another", HttpStatusCode.Conflict },
    };

    /// <summary>
    /// A requested switch that ended before the window where its effective one confirmed it. The credential reads only a
    /// later effective switch, which does not end a requested one, so the switch it sends has no end that it can see.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChangesToAConfirmedSwitch))]
    public async Task A_requested_switch_a_hidden_one_confirmed_is_taken_again_only_when_nothing_in_it_changed(
        string field, object? changed, HttpStatusCode expected)
    {
        var now = DateTime.UtcNow;
        var source = $"uploader-{NewLegacyId()}";
        JsonObject Switch(string key, string phase, int atHours, string profile) => new()
        {
            ["timestamp"] = Iso(now.AddHours(atHours)),
            ["dataSource"] = source,
            ["syncIdentifier"] = key,
            ["phase"] = phase,
            ["baseProfileName"] = profile,
            ["percentage"] = 90,
            ["enteredBy"] = "the uploader",
            ["device"] = "a pump \0 with a character no column stores",
        };
        var requested = Switch("requested", "Requested", -60, "Weekday");
        const string note = "a note \0 with a character no column stores";
        requested["notes"] = note;
        const string uploads = "/api/v4/profile/activations/uploads";
        foreach (var made in new[]
        {
            requested,
            Switch("confirming", "Effective", -59, "Weekday"),
            Switch("running", "Effective", -30, "Night"),
        })
            (await AuthenticatedClient.PostAsJsonAsync(uploads, made)).StatusCode.Should().Be(HttpStatusCode.Created);

        async Task<List<string>> StoredAsync()
        {
            await using var conn = await TenantConnectionAsync();
            return await conn.QueryAsync(
                "SELECT to_jsonb(a)::text FROM profile_activations a WHERE data_source = @key ORDER BY start_timestamp",
                reader => reader.GetString(0), ("key", source));
        }
        if (field == LinkedByServer)
        {
            var pump = new { deviceCategory = "InsulinPump", manufacturer = "Insulet", model = "Omnipod DASH", isCurrent = true };
            (await AuthenticatedClient.PostAsJsonAsync("/api/v4/patient-record/devices", pump)).EnsureSuccessStatusCode();
            await ExecuteAsync("UPDATE profile_activations SET patient_device_id = NULL WHERE data_source = @key", source);
        }
        var before = await StoredAsync();
        before.Should().HaveCount(3);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var resent = requested.DeepClone().AsObject();
        if (field == "timestamp")
            resent[field] = Iso(now.AddHours((int)changed!));
        else if (field is not "" and not LinkedByServer)
            resent[field] = JsonSerializer.SerializeToNode(changed);

        var response = await clamped.PostAsJsonAsync(uploads, resent);

        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, answer);
        (await StoredAsync()).Should().Equal(before);
        if (expected != HttpStatusCode.OK)
        {
            answer.Should().NotContain("a note").And.NotContain("Weekday");
            return;
        }

        var answered = JsonNode.Parse(answer)!;
        answered["startMills"]!.GetValue<long>().Should().Be(new DateTimeOffset(now.AddHours(-60)).ToUnixTimeMilliseconds());
        answered["notes"]!.GetValue<string>().Should().Be(note, "the credential sent it");
        answered["endMills"].Should().BeNull("the credential cannot read the switch that ended this one");
    }

    [Fact]
    public async Task A_profile_switch_stored_before_the_window_resent_as_a_note_is_dropped_and_the_switch_it_ended_runs_on()
    {
        var at = ThreeDaysAgo();
        var earlier = NewLegacyId();
        var id = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = earlier, eventType = "Profile Switch", profile = "Night", percentage = 90, created_at = Iso(at.AddHours(-6)) },
            new { _id = id, eventType = "Profile Switch", profile = "Day", percentage = 110, created_at = Iso(at) },
        });
        (await ColumnAsync<DateTime?>(LiveActivationEnd, earlier)).Should().Equal([at]);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Note", notes = "a note", created_at = Iso(at) },
        });

        (await ColumnAsync<int>(LiveActivationPercentage, id)).Should().BeEmpty();
        (await ColumnAsync<DateTime?>(LiveActivationEnd, earlier)).Should().Equal([(DateTime?)null]);
        NeitherHolds(answer, broadcasts, Key(earlier));
    }

    /// <summary>
    /// The switch the credential takes away had ended a hidden one. That one is in force again for everybody, as it would be
    /// had the owner taken the switch away, and the credential reads it without its source.
    /// </summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("retyped")]
    [InlineData("moved")]
    [InlineData("deleted by its owner")]
    public async Task A_profile_switch_that_ended_a_hidden_one_and_goes_leaves_that_one_running_with_its_source_withheld(string how)
    {
        var at = DateTime.UtcNow.AddHours(-26);
        at = new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var movedTo = at.AddHours(25);
        var (earlier, id, source) = (NewLegacyId(), NewLegacyId(), $"stored-{NewLegacyId()}");
        object Switch(string key, string profile, DateTime start) =>
            Sourced(new { _id = key, eventType = "Profile Switch", profile, percentage = 100, created_at = Iso(start) }, source);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Switch(earlier, "Night", at.AddHours(-6)), Switch(id, "Day", at),
        });
        (await ColumnAsync<DateTime?>(LiveActivationEnd, earlier)).Should().Equal([at], "the control: the hidden switch has ended");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await ActivationSourcesAsync(clamped)).Should().Equal(("Day", source));

        switch (how)
        {
            case "retyped":
                await PostAsync(clamped, "/api/v1/treatments", new[]
                {
                    Sourced(new { _id = id, eventType = "Note", notes = "a note", created_at = Iso(at) }, source),
                });
                break;
            case "moved":
                await PostAsync(clamped, "/api/v1/treatments", new[] { Switch(id, "Day", movedTo) });
                break;
            default:
                var client = how == "deleted" ? clamped : AuthenticatedClient;
                (await client.DeleteAsync($"/api/v1/treatments/{id}")).EnsureSuccessStatusCode();
                break;
        }

        var limited = how != "deleted by its owner";
        (await ColumnAsync<DateTime?>(LiveActivationEnd, earlier)).Should().Equal([how == "moved" ? movedTo : null]);
        (await ColumnAsync<bool>(
            "SELECT reopened_into_window FROM profile_activations WHERE legacy_id = @key AND deleted_at IS NULL", earlier))
            .Should().Equal(limited);
        (await ActivationSourcesAsync(clamped)).Should().Contain(("Night", limited ? null : source));
        (await ActivationSourcesAsync(AuthenticatedClient)).Should().Contain(("Night", source));
        var active = await clamped.GetFromJsonAsync<JsonNode>("/api/v4/profile/activations/active");
        active!["activation"]!["baseProfileName"]!.GetValue<string>().Should().Be(how == "moved" ? "Day" : "Night");
    }

    /// <summary>A note written under the id of a switch whose source is withheld takes no source, since the note is served with it.</summary>
    [Fact]
    public async Task A_reopened_profile_switch_resent_as_a_note_gives_the_note_no_hidden_source()
    {
        var at = DateTime.UtcNow.AddHours(-26);
        var (earlier, id, source) = (NewLegacyId(), NewLegacyId(), $"stored-{NewLegacyId()}");
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = earlier, eventType = "Profile Switch", profile = "Night", percentage = 100, created_at = Iso(at.AddHours(-6)) }, source),
            Sourced(new { _id = id, eventType = "Profile Switch", profile = "Day", percentage = 100, created_at = Iso(at) }, source),
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await clamped.DeleteAsync($"/api/v1/treatments/{id}")).EnsureSuccessStatusCode();

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = earlier, eventType = "Note", notes = "a note", created_at = Iso(DateTime.UtcNow.AddHours(-1)) },
        });

        (await ColumnAsync<string>("SELECT COALESCE(data_source, 'none') FROM notes WHERE legacy_id = @key AND deleted_at IS NULL", earlier))
            .Should().Equal("none");
        (await clamped.GetStringAsync("/api/v4/observations/notes?limit=1000")).Should().NotContain(source);
    }

    /// <summary>The rate of a percent temp basal follows the hidden switch that is in force again at its time.</summary>
    [Fact]
    public async Task A_profile_switch_a_clamped_credential_moves_leaves_the_rates_before_it_to_the_hidden_one()
    {
        var at = DateTime.UtcNow.AddHours(-26);
        var (night, day) = ($"night-{NewLegacyId()}", $"day-{NewLegacyId()}");
        var (id, temp) = (NewLegacyId(), NewLegacyId());
        object Store(double basal) => new
        {
            dia = 4, units = "mg/dl", timezone = "UTC", basal = new[] { new { time = "00:00", value = basal } },
            carbratio = new[] { new { time = "00:00", value = 10 } }, sens = new[] { new { time = "00:00", value = 50 } },
            target_low = new[] { new { time = "00:00", value = 80 } }, target_high = new[] { new { time = "00:00", value = 120 } },
        };
        await PostAsync(AuthenticatedClient, "/api/v1/profile", new
        {
            defaultProfile = day, startDate = Iso(at.AddDays(-5)),
            store = new Dictionary<string, object> { [night] = Store(0.4), [day] = Store(0.8) },
        });
        object Switch(string key, string profile, DateTime start) =>
            Sourced(new { _id = key, eventType = "Profile Switch", profile, percentage = 100, created_at = Iso(start) }, "loop");
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Switch(NewLegacyId(), night, at.AddHours(-6)), Switch(id, day, at),
            new { _id = temp, eventType = "Temp Basal", duration = 30, percent = -50, created_at = Iso(at.AddHours(10)) },
        });
        const string rates = "SELECT scheduled_rate FROM temp_basals WHERE legacy_id = @key AND deleted_at IS NULL";
        (await ColumnAsync<double>(rates, temp)).Should().Equal([0.8], "the control: the later switch is in force");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Switch(id, day, at.AddHours(25)) });

        (await ColumnAsync<double>(rates, temp)).Should().Equal(0.4);
    }

    private static async Task<List<(string Profile, string? Source)>> ActivationSourcesAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonNode>("/api/v4/profile/activations"))!.AsArray()
            .Select(a => (a!["baseProfileName"]!.GetValue<string>(), a["dataSource"]?.GetValue<string>()))];

    [Fact]
    public async Task A_profile_switch_that_ended_before_the_window_resent_as_a_note_is_dropped()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Profile Switch", profile = "Day", percentage = 110, duration = 60, created_at = Iso(at) },
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Note", notes = "a note", created_at = Iso(at) },
        });

        (await ColumnAsync<int>(LiveActivationPercentage, id)).Should().BeEmpty();
        broadcasts.Sent.Should().Contain(s => s.Contains(Announced("ProfileActivation")));
    }

    [Fact]
    public async Task A_note_stored_before_the_window_resent_unchanged_announces_only_notes()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object Note() => new { _id = id, eventType = "Note", notes = "a note", created_at = Iso(at) };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Note() });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        await PostAsync(clamped, "/api/v1/treatments", new[] { Note() });

        (await ColumnAsync<Guid>("SELECT id FROM notes WHERE legacy_id = @key AND deleted_at IS NULL", id)).Should().ContainSingle();
        broadcasts.Sent.Where(s => s.Contains(AnnouncedType)).Should().OnlyContain(
            s => s.Contains(Announced("Note")), "a re-send that drops nothing announces only what it writes");
    }

    [Fact]
    public async Task A_device_event_stored_before_the_window_resent_as_a_meal_bolus_is_dropped_as_announced()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object Treatment(string eventType) => new
        {
            _id = id,
            eventType,
            insulin = 1.5,
            carbs = 12.0,
            notes = "hidden site change",
            created_at = Iso(at),
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Treatment("Site Change") });
        (await ColumnAsync<Guid>(LiveDeviceEvents, id)).Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        await PostAsync(clamped, "/api/v1/treatments", new[] { Treatment("Meal Bolus") });

        (await ColumnAsync<Guid>(LiveDeviceEvents, id)).Should().BeEmpty(
            "the re-send is announced as dropping the device event, so the drop has to happen");
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().ContainSingle();
        broadcasts.Sent.Should().NotContain(s => s.Contains("SiteChange") || s.Contains("Site Change"));
        broadcasts.Sent.Should().Contain(s => s.Contains(Announced("DeviceEvent")));
    }

    [Fact]
    public async Task A_resent_meal_bolus_with_no_carbs_drops_its_hidden_carbs_keyed_apart()
    {
        var at = ThreeDaysAgo();
        var (bolusKey, carbsKey) = (NewLegacyId(), NewLegacyId());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey, Guid.CreateVersion7(), carbs: 63.17);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 0) });

        (await ColumnAsync<Guid>(LiveCarbs, carbsKey)).Should().BeEmpty();
        (await ColumnAsync<Guid>(LiveCarbs, bolusKey)).Should().BeEmpty();
        NeitherHolds(answer, broadcasts, Key(carbsKey), Amount("63.17"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_keyed_apart_that_a_clamped_writer_takes_out_of_a_meal_are_deleted_as_the_writers_own(bool hidden)
    {
        var at = hidden ? ThreeDaysAgo() : ThreeDaysAgo().AddDays(3).AddHours(-2);
        var (bolusKey, carbsKey, retyped) = (NewLegacyId(), NewLegacyId(), NewLegacyId());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey, Guid.CreateVersion7(), carbs: 41.29);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = retyped, eventType = "Carb Correction", carbs = 17.0, created_at = Iso(at.AddMinutes(-20)) },
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new object[]
        {
            MealBolus(bolusKey, at, carbs: 0),
            new { _id = retyped, eventType = "Note", notes = "re-typed", created_at = Iso(at.AddMinutes(-20)) },
        });

        (await ColumnAsync<bool>(DeletedCarbsByUser, carbsKey)).Should().Equal([true], "the connector must not store them again");
        (await ColumnAsync<bool>(DeletedCarbsByUser, retyped)).Should().Equal([false], "an upload that writes carbs again re-creates them");
    }

    /// <summary>The writer reads only the carbs, whose record it names, and their legacy id is the hidden bolus's too.</summary>
    [Theory]
    [InlineData("PUT")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task Carbs_named_by_their_record_leave_the_hidden_bolus_they_share_a_legacy_id_with(string write)
    {
        var (key, group) = (NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(ThreeDaysAgo(), key, key, group, carbs: 24);
        var at = DateTime.UtcNow.AddHours(-2);
        await ExecuteAsync("UPDATE carb_intakes SET \"timestamp\" = @at WHERE legacy_id = @key", key, ("at", at));
        var id = (await ColumnAsync<Guid>(LiveCarbs, key)).Should().ContainSingle().Subject.ToString("N")[..24];
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var carbs = new { _id = id, eventType = "Carb Correction", carbs = 20.0, created_at = Iso(at) };

        var response = write switch
        {
            "PUT" => await clamped.PutAsJsonAsync("/api/v1/treatments", carbs),
            "POST" => await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { carbs }),
            _ => await clamped.DeleteAsync($"/api/v1/treatments/{id}"),
        };

        response.IsSuccessStatusCode.Should().BeTrue();
        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", key)).Should().Equal(2);
        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().Equal(write == "DELETE" ? [] : [20.0]);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("insulin\":2");
    }

    [Fact]
    public async Task A_resent_meal_bolus_updates_its_hidden_carbs_keyed_apart_rather_than_adding_a_second()
    {
        var at = ThreeDaysAgo();
        var (bolusKey, carbsKey, group) = (NewLegacyId(), NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey, group, carbs: 20);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 30) });

        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().Equal([30.0], "the meal's carbs are counted once");
        (await ColumnAsync<Guid>(LiveCarbs, carbsKey)).Should().ContainSingle();
        NeitherHolds(answer, broadcasts, Key(carbsKey));
    }

    [Fact]
    public async Task A_resent_meal_bolus_updates_its_hidden_carbs_stored_without_a_key()
    {
        var at = ThreeDaysAgo();
        var (bolusKey, group) = (NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey: "", group, carbs: 67.25);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 30) });

        NeitherHolds(answer, broadcasts, Amount("67.25"));
        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().Equal([30.0], "the meal's carbs are counted once");
        (await ColumnAsync<Guid>(LiveCarbs, bolusKey)).Should().ContainSingle("unkeyed carbs take the meal's key, as an unclamped re-send gives them");
    }

    /// <summary>The bolus is sent as it is stored, so only the delete of its carbs changes the meal.</summary>
    [Theory]
    [InlineData("/api/v1/treatments", false, false)]
    [InlineData("/api/v1/treatments", true, false)]
    [InlineData("/api/v1/treatments", true, true)]
    [InlineData("/api/v3/treatments/bulk", false, false)]
    [InlineData("/api/v3/treatments/bulk", true, false)]
    [InlineData("/api/v3/treatments/bulk", true, true)]
    public async Task A_meal_resent_without_carbs_loses_those_stored_without_a_key(string path, bool clamped, bool hidden)
    {
        var at = hidden ? ThreeDaysAgo() : ThreeDaysAgo().AddDays(3).AddHours(-2);
        var (bolusKey, group) = (NewLegacyId(), Guid.CreateVersion7());
        using var limited = clamped ? await CreateHistoryClampedClientAsync("Clamped Uploader") : null;
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey: "", group, carbs: 58.43, writer: await GrantAsync(clamped));
        var broadcasts = Broadcasts();

        var response = await (limited ?? AuthenticatedClient).PostAsJsonAsync(path, new[]
        {
            new { _id = bolusKey, eventType = "Meal Bolus", insulin = 2.0, created_at = Iso(at), enteredBy = "loop" },
        });

        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(answer);
        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().BeEmpty();
        (await ColumnAsync<bool>(DeletedGroupCarbsByUser, group)).Should().Equal([true], "the delete is the writer's own");
        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", bolusKey))
            .Should().Equal([2.0]);
        NeitherAnswersNorAnnounces(answer, broadcasts, Amount("58.43"));
    }

    [Theory]
    [InlineData(false, "another grant")]
    [InlineData(false, "no grant")]
    [InlineData(true, "another grant")]
    [InlineData(true, "no grant")]
    public async Task Carbs_stored_without_a_key_that_another_credential_wrote_stay_however_often_the_meal_is_resent(
        bool clamped, string writer)
    {
        var at = ThreeDaysAgo();
        var (bolusKey, group) = (NewLegacyId(), Guid.CreateVersion7());
        using var limited = await CreateHistoryClampedClientAsync("Clamped Uploader");
        Guid? grant = writer == "no grant" ? null : await GrantAsync(!clamped);
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey: "", group, carbs: 40, writer: grant);

        await PostAsync(clamped ? limited : AuthenticatedClient, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 0) });
        await PostAsync(clamped ? limited : AuthenticatedClient, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 0) });

        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().Equal([40.0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_stored_without_a_key_beside_others_stay_however_often_the_meal_is_resent(bool clamped)
    {
        var at = ThreeDaysAgo();
        var (bolusKey, group) = (NewLegacyId(), Guid.CreateVersion7());
        using var limited = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var grant = await GrantAsync(clamped);
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey: "", group, carbs: 40, writer: grant);
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, data_source, correlation_id, carbs, writer_grant_id, "timestamp")
            VALUES (@id, @tenant, 'loop', @key, 20, @writer, @at)
            """,
            group, ("id", Guid.CreateVersion7()), ("writer", grant), ("at", at));

        await PostAsync(clamped ? limited : AuthenticatedClient, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 0) });
        await PostAsync(clamped ? limited : AuthenticatedClient, "/api/v1/treatments", new[] { MealBolus(bolusKey, at, carbs: 0) });

        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().BeEquivalentTo([40.0, 20.0]);
    }

    /// <summary>
    /// The re-typed copy's own drop is the system's and takes every linked copy, which would leave a connector free to
    /// store the meal's carbs again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Meal_carbs_resent_without_beside_a_retyped_copy_of_them_are_deleted_as_the_writers_own(bool keyed)
    {
        var at = ThreeDaysAgo();
        var (bolusKey, retyped, group) = (NewLegacyId(), NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(
            at, bolusKey, carbsKey: keyed ? NewLegacyId() : "", group, carbs: 40, writer: await GrantAsync(clamped: false));
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = retyped, eventType = "Carb Correction", carbs = 40.0, created_at = Iso(at.AddMinutes(-20)) },
        });
        var copy = (await ColumnAsync<Guid>(LiveCarbs, retyped)).Should().ContainSingle().Subject;
        await ExecuteAsync(
            """
            DELETE FROM linked_records WHERE record_type = 'carbintake'
                AND record_id IN (SELECT id FROM carb_intakes WHERE correlation_id = @key OR id = @copy);
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT gen_random_uuid(), @tenant, @canonical, 'carbintake', id, 0, coalesce(data_source, 'other'), id <> @copy, now()
            FROM carb_intakes WHERE correlation_id = @key OR id = @copy;
            UPDATE carb_intakes SET is_duplicate = (id = @copy) WHERE correlation_id = @key OR id = @copy;
            """,
            group, ("copy", copy), ("canonical", Guid.CreateVersion7()));

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new object[]
        {
            MealBolus(bolusKey, at, carbs: 0),
            new { _id = retyped, eventType = "Note", notes = "re-typed", created_at = Iso(at.AddMinutes(-20)) },
        });

        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().BeEmpty();
        (await ColumnAsync<bool>(DeletedGroupCarbsByUser, group)).Should().Equal([true]);
        (await ColumnAsync<Guid>(LiveCarbs, retyped)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Hidden_meal_carbs_stay_when_another_bolus_of_their_group_is_resent(bool keyed, bool besideTheirRefusedMeal)
    {
        var at = ThreeDaysAgo();
        var (bolusKey, correction, group) = (NewLegacyId(), NewLegacyId(), Guid.CreateVersion7());
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        await SeedKeyedApartMealAsync(
            at, bolusKey, carbsKey: keyed ? NewLegacyId() : "", group, carbs: 40, writer: await GrantAsync(clamped: true));
        // Beside the refused meal its id is the older one, so the order of the ids does not name the bolus of the carbs.
        var correctionRow = besideTheirRefusedMeal ? Guid.CreateVersion7(DateTimeOffset.UtcNow.AddHours(-1)) : Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, correlation_id, insulin, automatic, "timestamp")
            VALUES (@id, @tenant, @key, 'loop', @group, 0.5, false, @at)
            """,
            correction, ("id", correctionRow), ("group", group), ("at", at));
        object Dose(string id, double insulin, DateTime time) =>
            new { _id = id, eventType = "Correction Bolus", insulin, created_at = Iso(time), enteredBy = "loop" };
        var resent = Dose(correction, 0.5, at);

        await PostAsync(clamped, "/api/v1/treatments", besideTheirRefusedMeal
            ? new[] { Dose(bolusKey, 2, DateTime.UtcNow.AddHours(-1)), resent }
            : [resent]);

        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().Equal([40.0]);
    }

    [Fact]
    public async Task Control_a_v3_patch_that_takes_the_carbs_out_of_a_meal_deletes_those_stored_without_a_key()
    {
        var at = ThreeDaysAgo();
        var (bolusKey, group) = (NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey: "", group, carbs: 40);

        var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{bolusKey}", new { carbs = 0 });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await ColumnAsync<double>(LiveGroupCarbs, group)).Should().BeEmpty();
    }

    [Fact]
    public async Task Hidden_meal_carbs_the_store_refuses_reject_only_their_own_treatment()
    {
        var at = ThreeDaysAgo();
        var (refused, refusedCarbs, refusedGroup) = (NewLegacyId(), NewLegacyId(), Guid.CreateVersion7());
        var (accepted, acceptedCarbs, acceptedGroup) = (NewLegacyId(), NewLegacyId(), Guid.CreateVersion7());
        await SeedKeyedApartMealAsync(at, refused, refusedCarbs, refusedGroup, carbs: 20);
        await SeedKeyedApartMealAsync(at.AddHours(-2), accepted, acceptedCarbs, acceptedGroup, carbs: 25);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();
        object Meal(string id, DateTime time, double insulin, double carbs) =>
            new { _id = id, eventType = "Meal Bolus", insulin, carbs, created_at = Iso(time), enteredBy = "loop" };

        string answer;
        await using (await RefusedCarbUpdates.WhereAsync("NEW.carbs = 77.5", OpenPostgresAsync))
        {
            answer = await PostAsync(clamped, "/api/v1/treatments", new[]
            {
                Meal(refused, at, insulin: 3.25, carbs: 77.5),
                Meal(accepted, at.AddHours(-2), insulin: 4.25, carbs: 30),
            });
        }

        JsonNode.Parse(answer)!.AsArray().Select(t => t!.AsObject().ContainsKey(TreatmentEcho.RefusalMember))
            .Should().Equal(true, false);
        (await ColumnAsync<double>(LiveGroupCarbs, refusedGroup)).Should().Equal([20.0]);
        (await ColumnAsync<Guid>(LiveBolusesOfInsulin, 3.25)).Should().BeEmpty("nothing more of a rejected treatment is written");
        (await ColumnAsync<double>(LiveGroupCarbs, acceptedGroup)).Should().Equal([30.0]);
        var stored = (await ColumnAsync<Guid>(LiveBolusesOfInsulin, 4.25)).Should().ContainSingle().Subject;
        TreatmentAnnouncements(broadcasts).Should().Contain(s => s.Contains(MongoObjectId.FromGuid(stored)));
        NeitherHolds("[]", broadcasts, Amount("3.25"), Amount("77.5"));
    }

    [Fact]
    public async Task A_hidden_row_dropped_by_a_resend_takes_its_duplicate_copies()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { MealBolus(id, at, carbs: 61.5) });
        var stored = (await ColumnAsync<Guid>(LiveCarbs, id)).Should().ContainSingle().Subject;
        var copy = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, carbs, "timestamp")
            VALUES (@copy, @tenant, @key, 'xdrip', 61.5, @at);
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT @link, @tenant, canonical_id, record_type, @copy, 0, 'xdrip', false, now()
            FROM linked_records WHERE record_type = 'carbintake' AND record_id = @stored;
            """,
            NewLegacyId(),
            ("copy", copy), ("stored", stored), ("at", at), ("link", Guid.CreateVersion7()));
        (await ColumnAsync<Guid>("SELECT record_id FROM linked_records WHERE record_id = @key", copy))
            .Should().ContainSingle("the copy is linked into the stored carbs' group");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Correction Bolus", insulin = 2.0, created_at = Iso(at), enteredBy = "loop" },
        });

        NeitherHolds(answer, broadcasts, Key(copy.ToString()), Amount("61.5"));
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().BeEmpty();
        (await ColumnAsync<Guid>("SELECT id FROM carb_intakes WHERE id = @key AND deleted_at IS NULL", copy))
            .Should().BeEmpty("a person's re-send drops every copy of what it no longer writes");
    }

    [Fact]
    public async Task A_temporary_target_that_ended_before_the_window_resent_as_a_note_is_dropped()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Temporary Target", duration = 60, targetTop = 151.5, targetBottom = 113.5, created_at = Iso(at) },
        });
        (await ColumnAsync<Guid>(LiveSpans, id)).Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Note", notes = "a note", created_at = Iso(at) },
        });

        (await ColumnAsync<Guid>(LiveSpans, id)).Should().BeEmpty();
        NeitherHolds(answer, broadcasts, Amount("151.5"), Amount("113.5"));
    }

    [Fact]
    public async Task A_prebolus_meal_stored_before_the_window_and_resent_with_its_syncIdentifier_alone_is_stored_once()
    {
        var at = ThreeDaysAgo();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        var meal = JsonSerializer.SerializeToNode(PreBolusMeal(at, insulin, carbs))!.AsObject();
        meal["syncIdentifier"] = $"sync-{NewLegacyId()}";
        meal["_id"] = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { meal });
        var storedKey = (await ColumnAsync<string>(LiveCarbKeys, carbs)).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        meal.Remove("_id");

        await PostAsync(clamped, "/api/v1/treatments", new[] { meal });

        (await ColumnAsync<string>(LiveCarbKeys, carbs)).Should().Equal([storedKey]);
    }

    [Theory]
    [InlineData("Correction Bolus", "insulin", false)]
    [InlineData("Correction Bolus", "insulin", true)]
    [InlineData("Carb Correction", "carbs", false)]
    [InlineData("Carb Correction", "carbs", true)]
    [InlineData("Temp Basal", "absolute", false)]
    [InlineData("Temp Basal", "absolute", true)]
    [InlineData("Temporary Override", "insulinNeedsScaleFactor", false)]
    [InlineData("Temporary Override", "insulinNeedsScaleFactor", true)]
    public async Task A_treatment_stored_before_the_window_and_resent_with_its_syncIdentifier_alone_is_stored_once(
        string eventType, string amount, bool put)
    {
        var at = ThreeDaysAgo();
        var sync = $"sync-{NewLegacyId()}";
        var treatment = new JsonObject
        {
            ["_id"] = NewLegacyId(),
            ["eventType"] = eventType,
            ["created_at"] = Iso(at),
            [amount] = 1.5,
            ["duration"] = 30,
            ["syncIdentifier"] = sync,
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { treatment });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        treatment.Remove("_id");
        treatment[amount] = 1.75;

        if (put)
            (await clamped.PutAsJsonAsync("/api/v1/treatments", treatment)).StatusCode.Should().Be(HttpStatusCode.OK);
        else
            await PostAsync(clamped, "/api/v1/treatments", new[] { treatment });

        var served = await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v1/treatments?count=100&find[created_at][$eq]={Uri.EscapeDataString(Iso(at))}");
        served!.Where(t => t!["syncIdentifier"]?.GetValue<string>() == sync).Should().ContainSingle()
            .Which![amount]!.GetValue<double>().Should().Be(1.75);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(15, false)]
    [InlineData(15, true)]
    public async Task A_resend_by_syncIdentifier_keeps_the_client_id_of_a_hidden_treatment_and_answers_it_to_no_clamped_writer(
        int? preBolus, bool put)
    {
        var at = ThreeDaysAgo();
        var (sync, clientId) = ($"sync-{NewLegacyId()}", $"client-{NewLegacyId()}");
        var treatment = new JsonObject
        {
            ["_id"] = NewLegacyId(),
            ["eventType"] = "Meal Bolus",
            ["created_at"] = Iso(at),
            ["insulin"] = 1.5,
            ["carbs"] = 20,
            ["syncIdentifier"] = sync,
            ["uuid"] = clientId,
        };
        if (preBolus is not null)
            treatment["preBolus"] = preBolus;
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { treatment });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        treatment.Remove("_id");
        treatment.Remove("uuid");
        treatment["insulin"] = 2.5;

        var answer = put
            ? await (await clamped.PutAsJsonAsync("/api/v1/treatments", treatment)).Content.ReadAsStringAsync()
            : await PostAsync(clamped, "/api/v1/treatments", new[] { treatment });

        Unescaped(answer).Should().NotContain(clientId);
        var served = await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v1/treatments?count=100&find[created_at][$eq]={Uri.EscapeDataString(Iso(at))}");
        var stored = served!.Where(t => t!["syncIdentifier"]?.GetValue<string>() == sync).Should().ContainSingle().Subject!;
        stored["insulin"]!.GetValue<double>().Should().Be(2.5);
        stored["uuid"]!.GetValue<string>().Should().Be(clientId);
    }

    [Fact]
    public async Task A_resent_prebolus_meal_without_an_id_stored_before_the_window_is_stored_once()
    {
        var at = ThreeDaysAgo();
        var carbs = 30 + Random.Shared.Next(1, 999) / 1000.0;
        var insulin = 2 + Random.Shared.Next(1, 999) / 1000.0;
        object Meal(string notes) => new
        {
            eventType = "Meal Bolus",
            insulin,
            carbs,
            preBolus = 15,
            notes,
            created_at = Iso(at),
            enteredBy = "careportal",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Meal("as eaten") });
        var storedKey = (await ColumnAsync<string>(LiveCarbKeys, carbs)).Should().ContainSingle().Subject;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { Meal("edited") });

        (await ColumnAsync<string>(LiveCarbKeys, carbs)).Should().Equal([storedKey], "the fallback key matches a meal by time and amounts, not its notes");
        (await ColumnAsync<Guid>(LiveBolusesOfInsulin, insulin)).Should().ContainSingle();
        NeitherHolds(answer, broadcasts, Key("as eaten"));
        var unclamped = await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Meal("edited again") });
        Ids(answer).Should().Equal(Ids(unclamped), "a matched meal is answered with its stored id, as Nightscout answers it");
    }

    [Theory]
    [InlineData("loop")]
    [InlineData(null)]
    public async Task A_resend_that_adds_carbs_to_a_bolus_stored_before_the_window_writes_them_under_the_bolus_key(string? uploaded)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(at, id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { Sourced(MealBolus(id, at, carbs: 20), uploaded) });

        (await KeysAsync("boluses", id)).Should().Equal([$"{source}|{syncIdentifier}"]);
        (await KeysAsync("carb_intakes", id)).Should().Equal(
            [$"{source}|{syncIdentifier}"], "a part added to a stored treatment takes its parts' key, whether or not the clamp shows them");
        NeitherAnswersNorAnnounces(answer, broadcasts, Key(source), Key(syncIdentifier));
    }

    [Theory]
    [InlineData("loop")]
    [InlineData(null)]
    public async Task A_resend_that_adds_a_bolus_to_carbs_stored_before_the_window_answers_and_announces_its_own_source(string? uploaded)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, carbs, "timestamp")
            VALUES (@id, @tenant, @key, @source, @sync, @group, 20, @at)
            """,
            id, ("id", Guid.CreateVersion7()), ("source", source), ("sync", syncIdentifier), ("group", Guid.CreateVersion7()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[] { Sourced(MealBolus(id, at, carbs: 20), uploaded) });

        (await KeysAsync("boluses", id)).Should().Equal(
            [$"{source}|{syncIdentifier}"], "the bolus is the part a treatment is announced by, and it takes the hidden carbs' key");
        NeitherAnswersNorAnnounces(answer, broadcasts, Key(source), Key(syncIdentifier));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task A_resend_that_adds_carbs_to_a_bolus_stored_before_the_window_under_no_uploader_claims_both(string? stored)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await SeedBolusAsync(at, id, stored, syncIdentifier: null);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Sourced(MealBolus(id, at, carbs: 20), "loop") });

        (await KeysAsync("boluses", id)).Should().Equal(["loop|-"]);
        (await KeysAsync("carb_intakes", id)).Should().Equal(["loop|-"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    [InlineData(UploaderSource)]
    public async Task A_put_without_an_id_over_a_prebolus_meal_stored_before_the_window_claims_none_of_it(string? stored)
    {
        var at = ThreeDaysAgo();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        stored = stored == UploaderSource ? $"stored-{NewLegacyId()}" : stored;
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Sourced(PreBolusMeal(at, insulin, carbs), stored) });
        var storedKey = Keyed(stored);
        (await BolusKeysOfInsulinAsync(insulin)).Should().Equal([storedKey]);
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal([storedKey]);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", Sourced(PreBolusMeal(at, insulin, carbs), "loop"));

        var answer = await put.Content.ReadAsStringAsync();
        put.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        (await BolusKeysOfInsulinAsync(insulin)).Should().Equal([storedKey], "a PUT is an edit, and an edit claims no stored part");
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal([storedKey]);
        if (stored is { } named && named.StartsWith("stored-", StringComparison.Ordinal))
            NeitherAnswersNorAnnounces(answer, broadcasts, Key(named));
    }

    [Theory]
    [InlineData(false, "-|-")]
    [InlineData(true, "loop|-")]
    public async Task A_resend_without_an_id_over_a_meal_stored_whole_before_the_window_keys_its_bolus_as_its_own_row(
        bool post, string bolusKey)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        var source = $"stored-{NewLegacyId()}";
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, NULL, @group, @insulin, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, @source, @group, @carbs, @at);
            """,
            id,
            ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("group", Guid.CreateVersion7()),
            ("insulin", insulin), ("carbs", carbs), ("source", source), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();
        var meal = Sourced(PreBolusMeal(at, insulin, carbs), "loop");

        var response = post
            ? await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { meal })
            : await clamped.PutAsJsonAsync("/api/v1/treatments", meal);

        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        (await KeysAsync("boluses", id)).Should().Equal(
            [bolusKey], "the stored bolus keeps its key in an edit, and an upload claims it, as an unclamped write does, whatever key its carbs hold");
        NeitherAnswersNorAnnounces(answer, broadcasts, Key(source));
    }

    /// <summary>Stands for a source that names one uploader, made unique per run so a test can look for it.</summary>
    private const string UploaderSource = "a named uploader";

    /// <summary>Reads show the pump's bolus under the id of the meal's, and the clamp hides both.</summary>
    [Fact]
    public async Task A_post_without_an_id_of_a_prebolus_meal_stored_before_the_window_leaves_the_copy_shown_for_its_bolus()
    {
        var at = ThreeDaysAgo();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Meal("before") });
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Sourced(
                new { _id = NewLegacyId(), eventType = "Meal Bolus", insulin, created_at = Iso(at), enteredBy = "pump" }, DataSources.MyLifeConnector),
        });
        (await StoredAsync()).Should().Equal("mylife-connector|-|False", "tidepool-connector|before|True");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Meal("after") });

        (await StoredAsync()).Should().Equal("mylife-connector|-|False", "tidepool-connector|after|True");

        JsonObject Meal(string insulinType)
        {
            var meal = Sourced(PreBolusMeal(at, insulin, carbs), DataSources.TidepoolConnector);
            meal["insulinType"] = insulinType;
            return meal;
        }

        Task<List<string>> StoredAsync() => ColumnAsync<string>(
            """
            SELECT data_source || '|' || coalesce(insulin_type, '-') || '|' || CASE WHEN is_duplicate THEN 'True' ELSE 'False' END
            FROM boluses WHERE insulin = @key AND deleted_at IS NULL ORDER BY data_source
            """, insulin);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task A_post_without_an_id_over_a_prebolus_meal_stored_before_the_window_claims_it(string? stored)
    {
        var at = ThreeDaysAgo();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Sourced(PreBolusMeal(at, insulin, carbs), stored) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Sourced(PreBolusMeal(at, insulin, carbs), "loop") });

        (await BolusKeysOfInsulinAsync(insulin)).Should().Equal(["loop|-"], "a POST is an upload, which claims a treatment no uploader holds");
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal(["loop|-"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mongodb-import")]
    public async Task A_put_by_id_that_adds_carbs_to_a_bolus_stored_before_the_window_claims_none_of_it(string? stored)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await SeedBolusAsync(at, id, stored, syncIdentifier: null);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", Sourced(MealBolus(id, at, carbs: 20), "loop"));

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await KeysAsync("boluses", id)).Should().Equal([Keyed(stored)], "a PUT is an edit, which claims no stored part");
        (await KeysAsync("carb_intakes", id)).Should().Equal([Keyed(stored)], "a part an edit adds takes its stored parts' key");
    }

    [Fact]
    public async Task A_put_by_an_id_that_names_nothing_stored_writes_under_the_uploaders_source()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", Sourced(MealBolus(id, at, carbs: 20), "loop"));

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await KeysAsync("boluses", id)).Should().Equal(["loop|-"], "an edit of nothing stored is written as the create was");
        (await KeysAsync("carb_intakes", id)).Should().Equal(["loop|-"]);
    }

    [Fact]
    public async Task A_bolus_calculation_added_beside_a_note_stored_before_the_window_answers_and_announces_its_own_source()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await ExecuteAsync(
            """
            INSERT INTO notes (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, text, is_announcement, "timestamp")
            VALUES (@id, @tenant, @key, @source, @sync, @group, 'n', false, @at)
            """,
            id, ("id", Guid.CreateVersion7()), ("source", source), ("sync", syncIdentifier), ("group", Guid.CreateVersion7()), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Bolus Wizard", insulin = 0, notes = "n", data_source = "loop", created_at = Iso(at) },
        });

        (await ColumnAsync<string>("SELECT data_source FROM bolus_calculations WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal([source], "a calculation keeps no sync identifier, and takes the hidden note's source alone");
        NeitherAnswersNorAnnounces(answer, broadcasts, Key(source), Key(syncIdentifier));
    }

    [Fact]
    public async Task A_put_that_splits_a_meal_stored_before_the_window_keys_the_half_inside_it_apart_from_the_meal()
    {
        var at = DateTime.UtcNow.AddHours(-24).AddMinutes(-5);
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedMealAsync(at, id, source, syncIdentifier, insulin, carbs);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();
        var meal = Sourced(PreBolusMeal(at, insulin, carbs), "loop");
        meal["_id"] = id;

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", meal);

        var answer = await put.Content.ReadAsStringAsync();
        put.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        (await KeysAsync("boluses", id)).Should().Equal([$"{source}|{syncIdentifier}"], "an edit keeps a stored part's key");
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal(
            ["loop|-"], "the carbs half lies inside the window, so it takes no key of a meal row the clamp hides");
        NeitherAnswersNorAnnounces(answer, broadcasts, Key(source), Key(syncIdentifier));
        var read = await clamped.GetStringAsync("/api/v1/treatments?count=1000");
        read.Should().Contain(carbs.ToString(CultureInfo.InvariantCulture), "the clamp shows the carbs half");
        read.Should().NotContain(syncIdentifier).And.NotContain(source);
    }

    [Fact]
    public async Task A_put_that_splits_a_meal_the_clamp_shows_keys_the_new_half_under_the_meal()
    {
        var at = DateTime.UtcNow.AddHours(-2);
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedMealAsync(at, id, source, syncIdentifier, insulin, carbs);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var meal = Sourced(PreBolusMeal(at, insulin, carbs), "loop");
        meal["_id"] = id;

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", meal);

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal([$"{source}|{syncIdentifier}"], "the half of a meal the clamp shows takes the meal's key");
    }

    /// <summary>The carbs half lies before its bolus, so the clamp hides it while it shows the meal it is split from.</summary>
    [Fact]
    public async Task A_put_that_splits_a_meal_onto_a_half_before_the_window_keys_the_half_under_the_shown_meal()
    {
        var at = DateTime.UtcNow.AddHours(-24).AddMinutes(10);
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        // An upload may claim this source, so a half whose key the edit did not keep would read as the uploader's.
        var (source, syncIdentifier) = ("mongodb-import", $"sync-{NewLegacyId()}");
        await SeedMealAsync(at, id, source, syncIdentifier, insulin, carbs);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PutSplitAsync(clamped, id, at, insulin, carbs);
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal([$"{source}|{syncIdentifier}"], "the clamp shows the meal the half is split from");

        await PutSplitAsync(clamped, id, at, insulin, carbs);
        (await CarbKeysOfAmountAsync(carbs)).Should().Equal([$"{source}|{syncIdentifier}"], "an edit keeps the key of the stored half");
    }

    [Fact]
    public async Task A_put_that_splits_a_meal_stored_before_the_window_onto_an_earlier_half_takes_no_hidden_key()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        await SeedMealAsync(at, id, $"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}", insulin, carbs);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PutSplitAsync(clamped, id, at, insulin, carbs);

        (await CarbKeysOfAmountAsync(carbs)).Should().Equal(["loop|-"], "a split half takes the key of a meal row the clamp shows only");
    }

    /// <summary>Puts the meal back with its carbs 15 minutes before its bolus.</summary>
    private static async Task PutSplitAsync(HttpClient client, string id, DateTime at, double insulin, double carbs)
    {
        var meal = Sourced(PreBolusMeal(at, insulin, carbs), "loop");
        meal["_id"] = id;
        meal["preBolus"] = -15;
        var put = await client.PutAsJsonAsync("/api/v1/treatments", meal);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    /// <summary>A meal stored whole: its bolus and carbs under one legacy id, sync key and group.</summary>
    private Task SeedMealAsync(DateTime at, string id, string source, string syncIdentifier, double insulin, double carbs) =>
        ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, @source, @sync, @group, @insulin, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, @source, @sync, @group, @carbs, @at);
            """,
            id,
            ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("group", Guid.CreateVersion7()),
            ("insulin", insulin), ("carbs", carbs), ("source", source), ("sync", syncIdentifier), ("at", at));

    [Fact]
    public async Task A_put_that_splits_a_meal_stored_whole_before_the_window_leaves_one_carb_intake()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, 'loop', @sync, @group, @insulin, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, 'loop', @sync, @group, @carbs, @at);
            """,
            id,
            ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("group", Guid.CreateVersion7()),
            ("insulin", insulin), ("carbs", carbs), ("sync", $"sync-{NewLegacyId()}"), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var meal = Sourced(PreBolusMeal(at, insulin, carbs), "loop");
        meal["_id"] = id;

        var put = await clamped.PutAsJsonAsync("/api/v1/treatments", meal);

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await CarbKeysOfAmountAsync(carbs)).Should().ContainSingle("the split moves the carbs and adds none");
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().BeEmpty("the carbs left the meal's own record");
    }

    /// <summary>
    /// The new carbs hold the sync key of the hidden carbs the batch re-types. Were those left for the drop, the
    /// new carbs would be written onto them, under their legacy id, and be deleted with them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_carbs_with_the_sync_key_of_carbs_retyped_before_the_window_are_stored_under_their_own_id(bool inTheWindow)
    {
        var at = ThreeDaysAgo();
        var (retyped, added) = (NewLegacyId(), NewLegacyId());
        var carbs = 30 + Random.Shared.Next(1, 999) / 1000.0;
        var syncIdentifier = $"sync-{NewLegacyId()}";
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, 'loop', @sync, @group, @carbs, @at);
            """,
            retyped,
            ("carb", Guid.CreateVersion7()), ("group", Guid.CreateVersion7()), ("carbs", carbs), ("sync", syncIdentifier), ("at", at));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = retyped, eventType = "Note", notes = "re-typed", created_at = Iso(at) }, "loop"),
            Sourced(
                new
                {
                    _id = added, eventType = "Carb Correction", carbs, syncIdentifier,
                    created_at = Iso(inTheWindow ? DateTime.UtcNow.AddHours(-1) : at),
                },
                "loop"),
        });

        (await ColumnAsync<string>(LiveCarbKeys, carbs)).Should().Equal([added]);
        (await ColumnAsync<Guid>(LiveCarbs, retyped)).Should().BeEmpty();
    }

    /// <summary>The window hides the span, and its dose is still one sent with it.</summary>
    [Fact]
    public async Task A_dose_sent_with_an_exercise_before_the_window_keeps_the_half_that_is_sent_again()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object Upload(double? carbs) =>
            Sourced(new { _id = id, eventType = "Exercise", duration = 30, insulin = 2.0, carbs, created_at = Iso(at) }, "loop");
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Upload(24) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Upload(null) });

        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id)).Should().Equal([2.0]);
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().BeEmpty();
        (await ColumnAsync<Guid>("SELECT id FROM state_spans WHERE original_id = @key AND deleted_at IS NULL", id)).Should().ContainSingle();
    }

    /// <param name="uploaded">Whether the calculation is an uploaded wizard's, and not a pump connector's.</param>
    /// <param name="typed">Whether the wizard was stored with its type, as those before it was kept are not.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_meal_changed_before_the_window_keeps_only_a_pumps_calculation(bool uploaded, bool typed)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await SeedMealAsync(at, id, "mylife-connector", $"sync-{NewLegacyId()}", 2, 30);
        await ExecuteAsync(
            """
            INSERT INTO bolus_calculations (id, tenant_id, legacy_id, data_source, correlation_id, carb_ratio, additional_properties, "timestamp")
            SELECT @calculation, @tenant, @key, data_source, correlation_id, 12, @properties::jsonb, @at FROM boluses WHERE legacy_id = @key;
            UPDATE boluses SET bolus_calculation_id = @calculation WHERE legacy_id = @key AND @uploaded;
            """,
            id,
            ("calculation", Guid.CreateVersion7()), ("at", at),
            ("properties", typed ? """{"eventType":"Bolus Wizard"}""" : DBNull.Value), ("uploaded", uploaded));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = id, eventType = "Meal Bolus", insulin = 3.0, carbs = 30.0, created_at = Iso(at) }, "loop"),
        });

        (await ColumnAsync<double>("SELECT insulin FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id)).Should().Equal([3.0]);
        (await ColumnAsync<Guid>("SELECT id FROM bolus_calculations WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().HaveCount(uploaded ? 0 : 1);
    }

    private static object PreBolusMeal(DateTime at, double insulin, double carbs) => new
    {
        eventType = "Meal Bolus",
        insulin,
        carbs,
        preBolus = 15,
        created_at = Iso(at),
        enteredBy = "careportal",
    };

    /// <summary><paramref name="treatment"/> with <c>data_source</c> set to <paramref name="source"/>, or as it is when that is null.</summary>
    private static JsonObject Sourced(object treatment, string? source)
    {
        var sourced = JsonSerializer.SerializeToNode(treatment)!.AsObject();
        if (source is not null)
            sourced["data_source"] = source;
        return sourced;
    }

    private static string Keyed(string? source) => $"{source ?? "-"}|-";

    private Task SeedBolusAsync(DateTime at, string id, string? source, string? syncIdentifier) =>
        ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, sync_identifier, correlation_id, insulin, automatic, "timestamp")
            VALUES (@id, @tenant, @key, @source, @sync, @group, 2, false, @at)
            """,
            id,
            ("id", Guid.CreateVersion7()), ("source", (object?)source ?? DBNull.Value),
            ("sync", (object?)syncIdentifier ?? DBNull.Value), ("group", Guid.CreateVersion7()), ("at", at));

    /// <summary>The <c>data_source|sync_identifier</c> of each live row of <paramref name="table"/> under <paramref name="id"/>, <c>-</c> for null.</summary>
    private Task<List<string>> KeysAsync(string table, string id) =>
        ColumnAsync<string>($"SELECT {SyncKey} FROM {table} WHERE legacy_id = @key AND deleted_at IS NULL", id);

    private Task<List<string>> BolusKeysOfInsulinAsync(double insulin) =>
        ColumnAsync<string>($"SELECT {SyncKey} FROM boluses WHERE insulin = @key AND deleted_at IS NULL", insulin);

    private Task<List<string>> CarbKeysOfAmountAsync(double carbs) =>
        ColumnAsync<string>($"SELECT {SyncKey} FROM carb_intakes WHERE carbs = @key AND deleted_at IS NULL", carbs);

    private const string SyncKey = "coalesce(data_source, '-') || '|' || coalesce(sync_identifier, '-')";

    private static List<string?> Ids(string answer) =>
        [.. JsonNode.Parse(answer)!.AsArray().Select(t => (string?)t!["_id"])];

    [Fact]
    public Task A_bolus_resent_under_the_id_of_a_temp_basal_stored_before_the_window_writes_nothing() =>
        BolusResentUnderTheIdOfATempBasalWritesNothingAsync(ThreeDaysAgo());

    [Fact]
    public Task A_resent_bolus_echoing_a_time_that_spells_a_hidden_amount_leaks_nothing() =>
        BolusResentUnderTheIdOfATempBasalWritesNothingAsync(AtSecondsAndMillis(ThreeDaysAgo(), 12, 375));

    [Fact]
    public void A_hidden_value_anywhere_in_an_answer_is_a_leak()
    {
        var broadcasts = new BroadcastLog();
        foreach (var leak in new[]
                 {
                     """[{"insulin":1,"rate":2.375}]""",
                     """[{"notes":"2.375"}]""",
                     """[{"notes":"Temp basal 2.375 U/h"}]""",
                     """[{"profileJson":"{\"v\":2.375}"}]""",
                     """[{"rate":2.3750}]""",
                     JsonSerializer.Serialize(new[] { new { profileJson = """{"v":"2.375"}""" } }),
                     JsonSerializer.Serialize(new[] { new { notes = "≈2.375 U/h" } }),
                 })
        {
            var check = () => NeitherHolds(leak, broadcasts, Amount("2.375"));
            check.Should().Throw<Xunit.Sdk.XunitException>(leak);
        }

        var key = () => NeitherHolds("""[{"notes":"copy of 0a1b2c3d"}]""", broadcasts, Key("0a1b2c3d"));
        key.Should().Throw<Xunit.Sdk.XunitException>();
        NeitherHolds("""[{"created_at":"2026-12-10T01:02:12.375Z","srvCreated":1760112375,"rate":12.375}]""", broadcasts, Amount("2.375"));
    }

    [Theory]
    [InlineData("""{"created_at":"2026-12-21T23:50:58.430Z","carbs":null}""", false)]
    [InlineData("""{"created_at":"2026-12-21T23:50:58.43+01:00","carbs":null}""", false)]
    [InlineData("""{"carbs":58.43}""", true)]
    [InlineData("""{"carbs":58.430}""", true)]
    [InlineData("""{"notes":"58.430"}""", true)]
    [InlineData("""{"notes":"23:50 58.43 g"}""", true)]
    [InlineData("""{"notes":"dinner 2:58.43"}""", true)]
    [InlineData("""{"created_at":"2026-12-21T23:50:58.430Z","carbs":58.43}""", true)]
    public void A_hidden_amount_that_can_be_the_seconds_of_a_time_is_found_only_outside_one(string body, bool found) =>
        Amount("58.43").Pattern.IsMatch(body).Should().Be(found);

    private async Task BolusResentUnderTheIdOfATempBasalWritesNothingAsync(DateTime at)
    {
        var id = NewLegacyId();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Temp Basal", absolute = 2.375, duration = 30, created_at = Iso(at), enteredBy = "loop" },
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Correction Bolus", insulin = 1.0, created_at = Iso(at), enteredBy = "loop" },
        });

        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().BeEmpty("an unclamped writer's re-send writes no bolus beside the temp basal");
        (await ColumnAsync<Guid>("SELECT id FROM temp_basals WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().ContainSingle();
        NeitherHolds(answer, broadcasts, Amount("2.375"));
    }

    /// <summary>
    /// Asserts that no treatment, bolus, carbs or span the clamped credential reads, in v1, v3 or v4, holds one of
    /// <paramref name="hidden"/>, and that v1 serves the row <paramref name="written"/> when given.
    /// </summary>
    private static async Task ReadsNoneAsync(HttpClient clamped, Guid? written, params string[] hidden)
    {
        string[] reads =
        [
            "/api/v1/treatments?count=1000", "/api/v3/treatments?limit=1000", "/api/v4/insulin/boluses?limit=1000",
            "/api/v4/nutrition/carbs?limit=1000", "/api/v4/state-spans?limit=1000",
        ];
        foreach (var path in reads)
        {
            var response = await clamped.GetAsync(path);
            var read = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} answered {1}", path, read);
            foreach (var value in hidden)
                read.Should().NotContain(value, "{0} must serve no hidden row's key", path);
        }

        if (written is { } row)
            (await clamped.GetStringAsync(reads[0])).Should().Contain(MongoObjectId.FromGuid(row), "the clamp shows what the credential wrote");
    }

    [Theory]
    [InlineData("Exercise", 120)]
    [InlineData("Temporary Override", null)]
    public async Task A_span_that_runs_into_the_window_beside_a_bolus_stored_before_it_takes_no_hidden_source(string eventType, int? duration)
    {
        var at = DateTime.UtcNow.AddHours(-25);
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(at, id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = id, eventType, duration, created_at = Iso(at) }, "loop"),
        });

        (await ColumnAsync<string>("SELECT source FROM state_spans WHERE original_id = @key AND deleted_at IS NULL", id)).Should().Equal("loop");
        await ReadsNoneAsync(clamped, (await ColumnAsync<Guid>("SELECT id FROM state_spans WHERE original_id = @key AND deleted_at IS NULL", id)).Single(), source, syncIdentifier);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_written_inside_the_window_in_place_of_a_bolus_stored_before_it_take_no_hidden_key(bool put)
    {
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(ThreeDaysAgo(), id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var carbs = Sourced(new { _id = id, eventType = "Carb Correction", carbs = 20, created_at = Iso(DateTime.UtcNow.AddHours(-1)) }, "loop");

        if (put)
            (await clamped.PutAsJsonAsync("/api/v1/treatments", carbs)).StatusCode.Should().Be(HttpStatusCode.OK);
        else
            await PostAsync(clamped, "/api/v1/treatments", new[] { carbs });

        (await KeysAsync("boluses", id)).Should().BeEmpty("the treatment no longer writes it");
        (await KeysAsync("carb_intakes", id)).Should().Equal("loop|-");
        await ReadsNoneAsync(clamped, (await ColumnAsync<Guid>("SELECT id FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL", id)).Single(), source, syncIdentifier);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_would_move_a_bolus_stored_before_the_window_into_it_is_refused(bool put)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(at, id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var broadcasts = Broadcasts();
        var meal = Sourced(MealBolus(id, DateTime.UtcNow.AddHours(-1), carbs: 20), "loop");

        var response = put
            ? await clamped.PutAsJsonAsync("/api/v1/treatments", meal)
            : await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { meal });

        var answer = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeLessThan(500, answer);
        (await ColumnAsync<DateTime>("SELECT \"timestamp\" FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().ContainSingle().Which.Should().BeCloseTo(at, TimeSpan.FromMilliseconds(1));
        (await KeysAsync("boluses", id)).Should().Equal($"{source}|{syncIdentifier}");
        (await KeysAsync("carb_intakes", id)).Should().BeEmpty("the treatment is refused whole");
        NeitherHolds(answer, broadcasts, Key(source), Key(syncIdentifier));
        await ReadsNoneAsync(clamped, written: null, source, syncIdentifier);
    }

    [Fact]
    public async Task A_write_that_would_move_carbs_keyed_apart_before_the_window_into_it_is_refused()
    {
        var at = ThreeDaysAgo();
        var (bolusKey, carbsKey) = (NewLegacyId(), NewLegacyId());
        await SeedKeyedApartMealAsync(at, bolusKey, carbsKey, Guid.CreateVersion7(), carbs: 20);
        await ExecuteAsync("UPDATE boluses SET \"timestamp\" = now() - interval '2 hours' WHERE legacy_id = @key", bolusKey);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { MealBolus(bolusKey, DateTime.UtcNow.AddHours(-1), carbs: 25) });

        (await ColumnAsync<DateTime>("SELECT \"timestamp\" FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL", carbsKey))
            .Should().ContainSingle().Which.Should().BeCloseTo(at, TimeSpan.FromMilliseconds(1));
        await ReadsNoneAsync(clamped, written: null, carbsKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_state_span_write_over_a_hidden_span_needs_the_scope_of_that_spans_category(bool deleted)
    {
        var (id, source) = (NewLegacyId(), $"stored-{NewLegacyId()}");
        var at = ThreeDaysAgo();
        object Span(string category, DateTimeOffset start) => new
        {
            category,
            state = category == "Exercise" ? "Active" : "SensorError",
            source,
            originalId = id,
            startMills = start.ToUnixTimeMilliseconds(),
            endMills = start.AddMinutes(30).ToUnixTimeMilliseconds(),
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/state-spans", Span("DataExclusion", at))).EnsureSuccessStatusCode();
        if (deleted)
            (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{id}")).EnsureSuccessStatusCode();
        const string rows = "SELECT category || start_timestamp::text || state FROM state_spans WHERE original_id = @key";
        var stored = await ColumnAsync<string>(rows, id);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        await ExecuteAsync(
            "UPDATE oauth_grants SET scopes = ARRAY[@key] WHERE tenant_id = @tenant AND limit_to_24_hours", Scope.TreatmentsReadWrite);

        var refused = await clamped.PostAsJsonAsync("/api/v4/state-spans", Span("Exercise", at.AddMinutes(5)));

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadAsStringAsync()).Should().Contain(Scope.GlucoseReadWrite).And.NotContain("SensorError");
        (await ColumnAsync<string>(rows, id)).Should().Equal(stored);
    }

    [Fact]
    public async Task A_write_that_would_move_a_span_that_ended_before_the_window_into_it_is_refused()
    {
        var id = NewLegacyId();
        var source = $"stored-{NewLegacyId()}";
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = id, eventType = "Exercise", duration = 60, created_at = Iso(ThreeDaysAgo()) }, source),
        });
        const string ends = "SELECT end_timestamp FROM state_spans WHERE original_id = @key AND deleted_at IS NULL";
        var stored = await ColumnAsync<DateTime>(ends, id);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var start = DateTime.UtcNow.AddHours(-2);

        await clamped.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            Sourced(new { _id = id, eventType = "Exercise", duration = 60, created_at = Iso(start) }, "loop"),
        });
        var direct = await clamped.PostAsJsonAsync("/api/v4/state-spans", new
        {
            category = "Exercise",
            state = "Active",
            startMills = new DateTimeOffset(start).ToUnixTimeMilliseconds(),
            source,
            originalId = id,
        });

        direct.StatusCode.Should().Be(HttpStatusCode.Conflict, await direct.Content.ReadAsStringAsync());
        (await ColumnAsync<DateTime>(ends, id)).Should().Equal(stored);
        await ReadsNoneAsync(clamped, written: null, source);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task A_split_meal_whose_bolus_would_move_into_the_window_stores_neither_half(bool put, bool underItsId)
    {
        var id = NewLegacyId();
        var (insulin, carbs) = (2 + Random.Shared.Next(1, 999) / 1000.0, 30 + Random.Shared.Next(1, 999) / 1000.0);
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(ThreeDaysAgo(), id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var meal = Sourced(PreBolusMeal(DateTime.UtcNow.AddHours(-2), insulin, carbs), underItsId ? "loop" : source);
        meal["_id"] = underItsId ? id : NewLegacyId();
        if (!underItsId)
            meal["syncIdentifier"] = syncIdentifier;

        var response = put
            ? await clamped.PutAsJsonAsync("/api/v1/treatments", meal)
            : await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { meal });

        ((int)response.StatusCode).Should().BeLessThan(500, await response.Content.ReadAsStringAsync());
        (await CarbKeysOfAmountAsync(carbs)).Should().BeEmpty("carbs stored without their insulin would count alone");
        (await BolusKeysOfInsulinAsync(insulin)).Should().BeEmpty();
        (await KeysAsync("boluses", id)).Should().Equal($"{source}|{syncIdentifier}");
        await ReadsNoneAsync(clamped, written: null, source, syncIdentifier);
    }

    [Fact]
    public async Task A_profile_switch_with_no_end_beside_a_bolus_stored_before_the_window_takes_no_hidden_source()
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        var (source, syncIdentifier) = ($"stored-{NewLegacyId()}", $"sync-{NewLegacyId()}");
        await SeedBolusAsync(at, id, source, syncIdentifier);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            Sourced(new { _id = id, eventType = "Profile Switch", profile = "Day", percentage = 110, created_at = Iso(at) }, "loop"),
        });

        (await ColumnAsync<string>("SELECT data_source FROM profile_activations WHERE legacy_id = @key AND deleted_at IS NULL", id))
            .Should().Equal("loop");
        await ReadsNoneAsync(clamped, written: null, source, syncIdentifier);
    }

    [Fact]
    public async Task An_activity_that_would_move_a_hidden_span_into_the_window_is_refused_and_the_rest_of_its_batch_is_stored()
    {
        var (hiddenId, newId) = (NewLegacyId(), NewLegacyId());
        object Exercise(string id, DateTime at) => new { _id = id, type = "Exercise", duration = 30, created_at = Iso(at) };
        await PostAsync(AuthenticatedClient, "/api/v1/activity", new[] { Exercise(hiddenId, ThreeDaysAgo()) });
        const string starts = "SELECT start_timestamp FROM state_spans WHERE original_id = @key AND deleted_at IS NULL";
        var stored = await ColumnAsync<DateTime>(starts, hiddenId);
        stored.Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddHours(-2);

        await PostAsync(clamped, "/api/v1/activity", new[] { Exercise(hiddenId, recent), Exercise(newId, recent.AddHours(-2)) });
        var alone = await clamped.PostAsJsonAsync("/api/v1/activity", new[] { Exercise(hiddenId, recent) });

        alone.StatusCode.Should().Be(HttpStatusCode.Conflict, await alone.Content.ReadAsStringAsync());
        (await ColumnAsync<DateTime>(starts, hiddenId)).Should().Equal(stored);
        (await ColumnAsync<DateTime>(starts, newId)).Should().ContainSingle();
    }

    /// <summary>The refused activity makes the store write each of the others again alone, from what was sent.</summary>
    [Fact]
    public async Task A_hidden_activity_sent_without_a_duration_beside_a_refused_one_keeps_its_length_and_does_not_answer_it()
    {
        var (hiddenId, movedId) = (NewLegacyId(), NewLegacyId());
        var at = ThreeDaysAgo();
        object Exercise(string id, DateTime when, int? duration) => new { _id = id, type = "Exercise", duration, created_at = Iso(when) };
        await PostAsync(AuthenticatedClient, "/api/v1/activity", new[] { Exercise(hiddenId, at, 45), Exercise(movedId, at, 30) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var answer = JsonNode.Parse(await PostAsync(
            clamped, "/api/v1/activity", new[] { Exercise(hiddenId, at, null), Exercise(movedId, DateTime.UtcNow.AddHours(-2), 30) }))!.AsArray();

        var answered = answer.Should().ContainSingle(activity => activity!["_id"]!.GetValue<string>() == hiddenId).Subject!;
        answered["duration"].Should().BeNull();
        (await ColumnAsync<double>(
            "SELECT extract(epoch FROM end_timestamp - start_timestamp)::float8 / 60 FROM state_spans WHERE original_id = @key AND deleted_at IS NULL", hiddenId))
            .Should().Equal(45);
    }

    /// <summary>Heart rates and sleep, which an activity is stored as when its type says so.</summary>
    [Theory]
    [InlineData("hr-bpm", "SELECT EXTRACT(EPOCH FROM \"timestamp\")::bigint FROM heart_rates WHERE original_id = @key AND deleted_at IS NULL")]
    [InlineData("Sleep", "SELECT EXTRACT(EPOCH FROM start_time)::bigint FROM sleep_sessions WHERE original_id = @key AND deleted_at IS NULL")]
    public async Task An_activity_that_would_move_a_hidden_health_record_into_the_window_is_refused_and_the_rest_of_its_batch_is_stored(
        string type, string times)
    {
        var (hiddenId, newId) = (NewLegacyId(), NewLegacyId());
        object Record(string id, DateTime at) => type == "Sleep"
            ? new { _id = id, type, duration = 30, created_at = Iso(at) }
            : new { _id = id, type, bpm = 61, created_at = Iso(at) };
        await PostAsync(AuthenticatedClient, "/api/v1/activity", new[] { Record(hiddenId, ThreeDaysAgo()) });
        var stored = await ColumnAsync<long>(times, hiddenId);
        stored.Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var recent = DateTime.UtcNow.AddHours(-2);

        var batch = await PostAsync(clamped, "/api/v1/activity", new[] { Record(hiddenId, recent), Record(newId, recent.AddHours(-2)) });
        var alone = await clamped.PostAsJsonAsync("/api/v1/activity", new[] { Record(hiddenId, recent) });

        alone.StatusCode.Should().Be(HttpStatusCode.Conflict, await alone.Content.ReadAsStringAsync());
        JsonNode.Parse(batch)!.AsArray().Should().ContainSingle();
        (await ColumnAsync<long>(times, hiddenId)).Should().Equal(stored);
        (await ColumnAsync<long>(times, newId)).Should().ContainSingle();
    }

    /// <summary>
    /// A later suspension, ended before the window too, is the next record the store would end the first one at.
    /// </summary>
    [Fact]
    public async Task A_resent_pump_suspend_whose_suspension_ended_before_the_window_leaves_it_ended()
    {
        var at = ThreeDaysAgo().AddDays(-7);
        var id = NewLegacyId();
        object Event(string type, DateTime when, string key) =>
            Sourced(new { _id = key, eventType = type, created_at = Iso(when) }, "stored-pump");
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Event("Pump Suspend", at, id), Event("Pump Resume", at.AddMinutes(20), NewLegacyId()),
            Event("Pump Suspend", at.AddHours(2), NewLegacyId()), Event("Pump Resume", at.AddMinutes(150), NewLegacyId()),
        });
        const string ends = "SELECT end_timestamp FROM state_spans WHERE original_id = 'pump-suspended-tx:' || @key AND deleted_at IS NULL";
        (await ColumnAsync<DateTime?>(ends, id)).Should().Equal(at.AddMinutes(20));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Event("Pump Suspend", at, id) });

        (await ColumnAsync<long>(
            "SELECT count(*) FROM state_spans WHERE category = 'PumpMode' AND source = @key AND end_timestamp IS NULL AND deleted_at IS NULL", "stored-pump"))
            .Should().Equal([0L], "the suspension stays ended");
        (await ColumnAsync<DateTime?>(ends, id)).Should().Equal([at.AddMinutes(20)], "it still ends at its resume");
        (await KeysAsync("device_events", id)).Should().ContainSingle();
    }

    /// <summary>
    /// A resume first sent now, dated inside a suspension that ended before the window, cuts it. The clamp hides the
    /// suspension before the write and after it.
    /// </summary>
    [Fact]
    public async Task A_late_resume_inside_a_suspension_that_ended_before_the_window_ends_it_there()
    {
        var at = ThreeDaysAgo().AddDays(-8);
        var id = NewLegacyId();
        object Event(string type, DateTime when, string key) =>
            Sourced(new { _id = key, eventType = type, created_at = Iso(when) }, "stored-pump");
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            Event("Pump Suspend", at, id), Event("Pump Resume", at.AddMinutes(40), NewLegacyId()),
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Event("Pump Resume", at.AddMinutes(10), NewLegacyId()) });

        (await ColumnAsync<DateTime?>(
            "SELECT end_timestamp FROM state_spans WHERE original_id = 'pump-suspended-tx:' || @key AND deleted_at IS NULL", id))
            .Should().Equal(at.AddMinutes(10));
    }

    [Fact]
    public async Task A_resent_suspended_status_whose_suspension_ended_before_the_window_is_stored_and_leaves_it_ended()
    {
        var at = ThreeDaysAgo().AddDays(-2);
        var suspended = PumpStatus(at, suspended: true);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", suspended);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", PumpStatus(at.AddMinutes(20), suspended: false));
        var stored = await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended));
        stored.Should().ContainSingle().Which.Should().NotBeNull();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", suspended);

        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended))).Should().Equal(stored);
    }

    /// <summary>
    /// Two statuses of one suspension that ended before the window, then with them a suspension running now, whose
    /// upload does not hold the resume between.
    /// </summary>
    [Fact]
    public async Task Resent_statuses_of_a_suspension_from_before_the_window_open_nothing_and_do_not_cover_one_running_now()
    {
        var at = ThreeDaysAgo().AddDays(-3);
        var first = PumpStatus(at, suspended: true);
        var still = PumpStatus(at.AddMinutes(5), suspended: true);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", first);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", still);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", PumpStatus(at.AddMinutes(20), suspended: false));
        var stored = await ColumnAsync<DateTime?>(SuspensionEnds, Id(first));
        stored.Should().ContainSingle().Which.Should().NotBeNull();
        var running = PumpStatus(DateTime.UtcNow.AddMinutes(-10), suspended: true);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", still);
        await PostAsync(clamped, "/api/v1/devicestatus", new[] { first, still });
        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(still))).Should().BeEmpty();

        await PostAsync(clamped, "/api/v1/devicestatus", new[] { first, still, running });

        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(running))).Should().ContainSingle().Which.Should().BeNull();
        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(still))).Should().BeEmpty();
        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(first))).Should().Equal(stored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspension_and_its_resume_from_before_the_window_sent_for_the_first_time_end_at_the_resume(bool together)
    {
        var at = ThreeDaysAgo().AddDays(together ? -4 : -5);
        var suspend = PumpStatus(at, suspended: true);
        var resume = PumpStatus(at.AddMinutes(20), suspended: false);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        foreach (var body in together ? new object[] { new[] { suspend, resume } } : [suspend, resume])
            await PostAsync(clamped, "/api/v1/devicestatus", body);

        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspend))).Should().ContainSingle()
            .Which.Should().BeCloseTo(at.AddMinutes(20), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// A status that reads the pump as delivering, dated between statuses of a suspension that ended before the
    /// window, makes the next of them a suspend. The suspension that one opens ends at the stored resume.
    /// </summary>
    [Fact]
    public async Task A_late_delivering_status_inside_a_suspension_from_before_the_window_leaves_none_open()
    {
        var at = ThreeDaysAgo().AddDays(-6);
        foreach (var (minute, suspended) in new[] { (0, true), (5, true), (15, true), (20, false) })
            await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", PumpStatus(at.AddMinutes(minute), suspended));
        const string ends = """
            SELECT end_timestamp FROM state_spans
            WHERE state = 'Suspended' AND deleted_at IS NULL AND start_timestamp BETWEEN @key::timestamptz AND @key::timestamptz + interval '1 hour'
            """;
        (await ColumnAsync<DateTime?>(ends, Iso(at))).Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", PumpStatus(at.AddMinutes(10), suspended: false));

        var after = await ColumnAsync<DateTime?>(ends, Iso(at));
        after.Should().HaveCountGreaterThan(1).And.NotContainNulls();
        after.Max().Should().BeCloseTo(at.AddMinutes(20), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The pump last said suspended before the window, and no status since says whether it is. The upload that shows
    /// the suspension expired ends it at the first status after it, which the clamp hides too.
    /// </summary>
    [Fact]
    public async Task A_suspension_from_before_the_window_that_statuses_no_longer_confirm_expires_at_the_first_of_them()
    {
        var at = ThreeDaysAgo().AddDays(-20);
        var suspended = PumpStatus(at, suspended: true);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", suspended);
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", PumpStatus(at.AddMinutes(10), suspended: null));
        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended))).Should().ContainSingle()
            .Which.Should().NotBe(at.AddMinutes(10));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", PumpStatus(at.AddHours(25), suspended: null));

        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended))).Should().ContainSingle()
            .Which.Should().BeCloseTo(at.AddMinutes(10), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// A suspension left open past the statuses that said delivering. Those before the window end it, not
    /// those the clamp shows, at the first of them, which came soon enough to say when the pump resumed.
    /// </summary>
    [Fact]
    public async Task An_open_suspension_from_before_the_window_ends_at_the_first_statuses_that_contradict_it()
    {
        var at = ThreeDaysAgo().AddDays(-25);
        var suspended = PumpStatus(at, suspended: true);
        var shown = PumpStatus(DateTime.UtcNow.AddMinutes(-3), suspended: false);
        var newest = PumpStatus(DateTime.UtcNow.AddMinutes(-1), suspended: false);
        foreach (var status in new[]
        {
            suspended, PumpStatus(at.AddMinutes(5), suspended: false), PumpStatus(at.AddMinutes(10), suspended: false), shown,
        })
            await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", status);
        await ExecuteAsync(
            """
            UPDATE state_spans SET end_timestamp = NULL, superseded_by_id = NULL
            WHERE original_id IN (SELECT 'pump-suspended:' || id FROM pump_snapshots WHERE legacy_id = @key)
            """,
            Id(suspended));
        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended))).Should().Equal([null]);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/devicestatus", newest);

        (await ColumnAsync<DateTime?>(SuspensionEnds, Id(suspended))).Should().ContainSingle()
            .Which.Should().BeCloseTo(at.AddMinutes(5), TimeSpan.FromSeconds(1));
        // Another test's suspension runs from ten minutes ago, and these would end it.
        foreach (var status in new[] { shown, newest })
            await ExecuteAsync("UPDATE pump_snapshots SET deleted_at = now() WHERE legacy_id = @key", Id(status));
    }

    /// <summary>The ends of the suspensions the status stored under <c>@key</c> opened.</summary>
    private const string SuspensionEnds = """
        SELECT s.end_timestamp FROM state_spans s JOIN pump_snapshots p ON s.original_id = 'pump-suspended:' || p.id
        WHERE p.legacy_id = @key AND s.deleted_at IS NULL
        """;

    private static Dictionary<string, object> PumpStatus(DateTime at, bool? suspended)
    {
        var status = Status(at, withExtras: false);
        status["device"] = "openaps://AndroidAPS";
        status["pump"] = new { clock = Iso(at), status = suspended is { } says ? new { status = says ? "suspended" : "normal", suspended = says } : null };
        return status;
    }

    private static object MealBolus(string id, DateTime at, double carbs) => new
    {
        _id = id,
        eventType = "Meal Bolus",
        insulin = 2.0,
        carbs,
        created_at = Iso(at),
        enteredBy = "loop",
    };

    /// <summary>
    /// A meal a connector keyed apart: its bolus and carbs share a group under different legacy ids, or the
    /// carbs under none when <paramref name="carbsKey"/> is empty. <paramref name="writer"/> wrote the carbs.
    /// </summary>
    private Task SeedKeyedApartMealAsync(
        DateTime at, string bolusKey, string carbsKey, Guid group, double carbs, Guid? writer = null) =>
        ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, 'loop', @group, 2, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, correlation_id, carbs, writer_grant_id, "timestamp")
            VALUES (@carb, @tenant, NULLIF(@carbsKey, ''), 'loop', @group, @carbs, @writer, @at);
            """,
            bolusKey, ("writer", (object?)writer ?? DBNull.Value),
            ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("carbsKey", carbsKey),
            ("group", group), ("carbs", carbs), ("at", at));

    /// <summary>
    /// The grant of the client <c>Clamped Uploader</c>, or of the API secret <see cref="ApiIntegrationTestBase.AuthenticatedClient"/> sends.
    /// </summary>
    private async Task<Guid> GrantAsync(bool clamped) =>
        (clamped
            ? await ColumnAsync<Guid>("SELECT id FROM oauth_grants WHERE label = @key", "Clamped Uploader")
            : await ColumnAsync<Guid>("SELECT id FROM oauth_grants WHERE legacy_secret_hash = @key", TestApiSecret.ToLowerInvariant()))
        .Should().ContainSingle().Subject;

    /// <summary>
    /// Asserts that none of <paramref name="hidden"/>, values only rows the clamp hides hold, is in the answer or
    /// a broadcast, as raw text, so a value inside a string field or an encoded document still counts.
    /// </summary>
    private static void NeitherHolds(string answer, BroadcastLog broadcasts, params Hidden[] hidden)
    {
        foreach (var value in hidden)
        {
            value.Pattern.IsMatch(Unescaped(answer)).Should().BeFalse("{0} is a hidden row's stored value, and the answer is {1}", value.Text, answer);
            broadcasts.Sent.Where(body => value.Pattern.IsMatch(Unescaped(body))).Should().BeEmpty("{0} is a hidden row's stored value", value.Text);
        }
    }

    /// <summary>The treatment events of <paramref name="broadcasts"/>, without the record changes the repositories publish.</summary>
    private static List<string> TreatmentAnnouncements(BroadcastLog broadcasts) =>
        [.. broadcasts.Sent.Where(body => !body.StartsWith("{" + AnnouncedType, StringComparison.Ordinal))];

    /// <summary>
    /// Asserts that none of <paramref name="hidden"/> is in the answer or a treatment announcement (what write-back
    /// and the socket are sent), and that the write announced a treatment. The record changes a repository
    /// broadcasts carry a row as it is stored, and no clamped credential receives them.
    /// </summary>
    private static void NeitherAnswersNorAnnounces(string answer, BroadcastLog broadcasts, params Hidden[] hidden)
    {
        var announced = TreatmentAnnouncements(broadcasts);
        announced.Should().NotBeEmpty("the write announces the treatment it stored");
        foreach (var value in hidden)
        {
            value.Pattern.IsMatch(Unescaped(answer)).Should().BeFalse("{0} is a hidden row's stored value, and the answer is {1}", value.Text, answer);
            announced.Where(body => value.Pattern.IsMatch(Unescaped(body))).Should().BeEmpty("{0} is a hidden row's stored value", value.Text);
        }
    }

    /// <summary>
    /// Decodes the <c>\uXXXX</c> escapes the serializer writes for a quote or a symbol, whose last hex digit
    /// would otherwise read as a digit before an amount.
    /// </summary>
    private static string Unescaped(string body) =>
        Regex.Replace(body, @"\x5Cu([0-9A-Fa-f]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    private sealed record Hidden(string Text, Regex Pattern);

    /// <summary>
    /// An amount not bounded by other digits and not the seconds of a time, which follow its hour and minute.
    /// Times and ids hold no other dot, so neither can spell it.
    /// </summary>
    private static Hidden Amount(string value) =>
        new(value, new Regex($@"(?<![0-9.]|[0-9]{{2}}:[0-9]{{2}}:){Regex.Escape(value)}0*(?![0-9])", RegexOptions.CultureInvariant));

    private static Hidden Key(string value) => new(value, new Regex(Regex.Escape(value), RegexOptions.CultureInvariant));

    private const string AnnouncedType = "\"Type\":";

    private static string Announced(string recordType) => $"{AnnouncedType}\"{recordType}\"";

    private BroadcastLog Broadcasts()
    {
        var log = Fixture.Services.GetRequiredService<BroadcastLog>();
        log.Clear();
        return log;
    }

    [Fact]
    public async Task A_resent_status_whose_stored_parts_hold_different_ids_writes_its_extras_in_the_aps_group()
    {
        var at = ThreeDaysAgo();
        var stored = Status(at, withExtras: false);
        stored["loop"] = new { timestamp = Iso(at), iob = new { iob = 1.2, timestamp = Iso(at) } };
        stored["pump"] = new { clock = Iso(at), reservoir = 100 };
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", stored);
        var group = (await ColumnAsync<Guid>(ApsGroup, Id(stored))).Should().ContainSingle().Subject;
        await ExecuteAsync(
            "UPDATE pump_snapshots SET correlation_id = @split WHERE legacy_id = @key",
            Id(stored), ("split", Guid.CreateVersion7()));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var resent = new Dictionary<string, object>(stored) { ["xdripjs"] = new { state = 6, stateString = "OK" } };
        await PostAsync(clamped, "/api/v1/devicestatus", resent);

        (await ColumnAsync<Guid>(ExtrasAt, at)).Should().Equal([group], "a delete of the status is anchored on its APS row");
    }

    public static TheoryData<string, string, string?, bool> ResentWithoutAnId()
    {
        (string First, string Again, string? Hidden)[] cases =
        [
            ("""{"eventType":"Correction Bolus","insulin":1.35,"notes":"before-7731"}""", """{"eventType":"Correction Bolus","insulin":1.35,"notes":"edited"}""", "before-7731"),
            ("""{"eventType":"Correction Bolus","insulin":1.35,"notes":"before-7731"}""", """{"eventType":"Correction Bolus","insulin":1.35}""", "before-7731"),
            ("""{"eventType":"Meal Bolus","insulin":2.45,"carbs":31,"notes":"before-7731"}""", """{"eventType":"Meal Bolus","insulin":2.45,"carbs":31,"notes":"edited"}""", "before-7731"),
            ("""{"eventType":"Meal Bolus","insulin":2.45,"carbs":31,"preBolus":15}""", """{"eventType":"Meal Bolus","insulin":2.45,"notes":"edited"}""", null),
            ("""{"eventType":"Carb Correction","carbs":17,"notes":"before-7731"}""", """{"eventType":"Carb Correction","carbs":17,"notes":"edited"}""", "before-7731"),
            ("""{"eventType":"BG Check","glucose":101,"glucoseType":"Finger","units":"mg/dl"}""", """{"eventType":"BG Check","glucose":109,"glucoseType":"Finger","units":"mg/dl"}""", null),
            ("""{"eventType":"Note","notes":"before-7731"}""", """{"eventType":"Note","notes":"edited"}""", "before-7731"),
            ("""{"eventType":"Site Change","notes":"before-7731"}""", """{"eventType":"Site Change","notes":"edited"}""", "before-7731"),
            ("""{"eventType":"Temp Basal","absolute":0.85,"duration":30}""", """{"eventType":"Temp Basal","absolute":1.15,"duration":30}""", null),
            ("""{"eventType":"Temp Basal","absolute":0.85,"duration":30,"durationInMilliseconds":1800000}""", """{"eventType":"Temp Basal","absolute":0.85,"duration":45,"durationInMilliseconds":1800000}""", null),
            ("""{"eventType":"Temporary Target","targetTop":141,"targetBottom":121,"duration":45}""", """{"eventType":"Temporary Target","targetTop":151,"targetBottom":131,"duration":45}""", null),
            ("""{"eventType":"Exercise","duration":35,"notes":"before-7731"}""", """{"eventType":"Exercise","duration":35,"notes":"edited"}""", "before-7731"),
        ];
        var data = new TheoryData<string, string, string?, bool>();
        foreach (var (first, again, hidden) in cases)
        {
            data.Add(first, again, hidden, false);
            data.Add(first, again, hidden, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ResentWithoutAnId))]
    public async Task A_treatment_stored_before_the_window_and_resent_without_an_id_is_replaced_as_by_a_writer_that_sees_it(
        string first, string again, string? hidden, bool put)
    {
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var (seen, seenIds) = await ResendAsync(AuthenticatedClient, ThreeDaysAgo().AddHours(-3));

        var (unseen, ids) = await ResendAsync(clamped, ThreeDaysAgo());

        unseen.Should().Equal(seen);
        ids.Should().Equal(seenIds, "the re-send is answered with the id of the stored treatment");

        // What is served at the time after the re-send, and which of the ids it was served by before each answered id is.
        async Task<(List<string> Served, List<int> Ids)> ResendAsync(HttpClient writer, DateTime at)
        {
            await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { At(first, at) });
            var before = (await ServedAroundAsync(at)).Select(t => (string)t["_id"]!).ToList();
            var broadcasts = Broadcasts();

            string answer;
            if (put)
            {
                var response = await writer.PutAsJsonAsync("/api/v1/treatments", At(again, at));
                answer = await response.Content.ReadAsStringAsync();
                response.StatusCode.Should().Be(HttpStatusCode.OK, answer);
            }
            else
            {
                answer = await PostAsync(writer, "/api/v1/treatments", new[] { At(again, at) });
            }

            if (writer == clamped && hidden is not null)
                NeitherHolds(answer, broadcasts, Key(hidden));
            var answered = JsonNode.Parse(answer) is JsonArray several ? several.Select(t => t!) : [JsonNode.Parse(answer)!];
            return (
                [.. (await ServedAroundAsync(at)).Select(Content)],
                [.. answered.Select(t => before.IndexOf((string)t["_id"]!))]);
        }
    }

    [Fact]
    public async Task Documents_around_a_resend_of_a_hidden_treatment_in_one_request_are_answered_in_order_and_stored_once()
    {
        var at = ThreeDaysAgo();
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            At("""{"eventType":"Correction Bolus","insulin":1.35,"notes":"stored"}""", at),
        });
        var stored = (string)(await ServedAroundAsync(at)).Single()["_id"]!;
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var answer = await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            At("""{"eventType":"Correction Bolus","insulin":0.55,"notes":"before"}""", at.AddMinutes(5)),
            At("""{"eventType":"Correction Bolus","insulin":1.35,"notes":"again"}""", at),
            At("""{"eventType":"Correction Bolus","insulin":0.75,"notes":"after"}""", at.AddMinutes(10)),
        });

        JsonNode.Parse(answer)!.AsArray().Select(t => (string)t!["notes"]!).Should().Equal("before", "again", "after");
        Ids(answer)[1].Should().Be(stored);
        (await ServedAroundAsync(at)).Select(t => (string)t["notes"]!).Should().Equal("again", "before", "after");
    }

    [Theory]
    [InlineData("""{"eventType":"Correction Bolus","insulin":1.35}""", """{"eventType":"Correction Bolus","insulin":1.85}""", "")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":2.45,"carbs":31}""", """{"eventType":"Meal Bolus","insulin":2.45,"carbs":42}""", "")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":2.45,"carbs":31}""", """{"eventType":"Meal Bolus","insulin":2.45}""", "")]
    [InlineData("""{"eventType":"Carb Correction","carbs":17}""", """{"eventType":"Carb Correction","carbs":19}""", "")]
    [InlineData("""{"eventType":"Temporary Target","targetTop":141,"targetBottom":121,"duration":45}""", """{"eventType":"Temporary Target","targetTop":151,"targetBottom":131,"duration":45}""", "")]
    [InlineData("""{"eventType":"Correction Bolus","insulin":1.35}""", """{"eventType":"Correction Bolus","insulin":1.35,"app":"another-app"}""", "another app's dose is its own")]
    [InlineData("""{"eventType":"Correction Bolus","insulin":1.35,"utcOffset":60}""", """{"eventType":"Correction Bolus","insulin":1.85,"utcOffset":120}""", "a field no client may change refuses the replace")]
    [InlineData("""{"eventType":"Note","notes":"first"}""", """{"eventType":"Note","notes":"edited","isValid":false}""", "a time and a type name nothing to delete")]
    public async Task A_v3_create_that_repeats_a_treatment_stored_before_the_window_answers_and_stores_as_one_that_sees_it(
        string first, string again, string because)
    {
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var seen = await RepeatAsync(AuthenticatedClient, ThreeDaysAgo().AddHours(-3));

        var unseen = await RepeatAsync(clamped, ThreeDaysAgo());

        unseen.Status.Should().Be(seen.Status, because);
        unseen.NamesTheStored.Should().Be(seen.NamesTheStored, because);
        unseen.Served.Should().Equal(seen.Served, because);

        async Task<(HttpStatusCode Status, bool NamesTheStored, List<string> Served)> RepeatAsync(HttpClient writer, DateTime at)
        {
            var stored = await CreateV3Async(AuthenticatedClient, first, at);
            var answer = await CreateV3Async(writer, again, at);
            return (answer.Status, Identifier(answer.Body) == Identifier(stored.Body), [.. (await ServedAroundAsync(at)).Select(Content)]);
        }
    }

    [Fact]
    public async Task A_v3_create_that_repeats_a_treatment_stored_before_the_window_is_answered_no_time_of_it()
    {
        var at = ThreeDaysAgo();
        const string dose = """{"eventType":"Correction Bolus","insulin":1.35}""";
        await CreateV3Async(AuthenticatedClient, dose, at);
        await ExecuteAsync("UPDATE boluses SET sys_updated_at = @key WHERE \"timestamp\" = @key", at);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var (status, body) = await CreateV3Async(clamped, dose, at);

        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!["lastModified"]!.GetValue<long>().Should().BeGreaterThan(new DateTimeOffset(at.AddDays(2)).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_v3_note_at_the_time_of_a_profile_switch_that_reads_as_a_note_leaves_the_switch(bool hidden)
    {
        var at = ThreeDaysAgo();
        await CreateV3Async(AuthenticatedClient, """{"eventType":"Note","originalProfileName":"Day","originalCustomizedName":"Day","notes":"Day","duration":60}""", at);
        var stored = await ColumnAsync<Guid>(LiveActivationsAt, at);
        stored.Should().ContainSingle();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        var (status, body) = await CreateV3Async(
            hidden ? clamped : AuthenticatedClient, """{"eventType":"Note","notes":"a note"}""", at);

        status.Should().Be(HttpStatusCode.Created, body);
        (await ColumnAsync<Guid>(LiveActivationsAt, at)).Should().Equal(stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_resent_without_an_id_leaves_the_hidden_carbs_its_meal_holds_at_another_time(bool put)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, @group, 2.45, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, @group, 31, @later);
            """,
            id, ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("group", Guid.CreateVersion7()),
            ("at", at), ("later", at.AddMinutes(15)));
        var bolus = new { eventType = "Correction Bolus", insulin = 2.45, notes = "again", created_at = Iso(at) };
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        if (put)
            (await clamped.PutAsJsonAsync("/api/v1/treatments", bolus)).StatusCode.Should().Be(HttpStatusCode.OK);
        else
            await PostAsync(clamped, "/api/v1/treatments", new[] { bolus });

        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE insulin = 2.45 AND \"timestamp\" = @key AND deleted_at IS NULL", at)).Should().ContainSingle();
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().ContainSingle();
    }

    /// <summary>A write under the id the two share would take the bolus, which the re-send does not name.</summary>
    [Theory]
    [InlineData("post")]
    [InlineData("put")]
    [InlineData("v3")]
    public async Task Carbs_resent_without_an_id_leave_the_hidden_bolus_they_are_served_apart_from(string route)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, correlation_id, insulin, automatic, "timestamp")
            VALUES (@bolus, @tenant, @key, @bolusGroup, 2.45, false, @at);
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, correlation_id, carbs, "timestamp")
            VALUES (@carb, @tenant, @key, @carbsGroup, 31, @at);
            """,
            id, ("bolus", Guid.CreateVersion7()), ("carb", Guid.CreateVersion7()), ("bolusGroup", Guid.CreateVersion7()),
            ("carbsGroup", Guid.CreateVersion7()), ("at", at));
        var apart = (await ServedAroundAsync(at)).Single(t => t["carbs"] is not null);
        apart["insulin"].Should().BeNull();
        var carbs = new { eventType = (string)apart["eventType"]!, carbs = 31, created_at = Iso(at), date = new DateTimeOffset(at).ToUnixTimeMilliseconds() };
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        using var response = route switch
        {
            "post" => await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { carbs }),
            "put" => await clamped.PutAsJsonAsync("/api/v1/treatments", carbs),
            _ => await clamped.PostAsJsonAsync("/api/v3/treatments", carbs),
        };

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await ColumnAsync<Guid>("SELECT id FROM boluses WHERE legacy_id = @key AND deleted_at IS NULL", id)).Should().ContainSingle();
        (await ColumnAsync<Guid>(LiveCarbs, id)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_profile_switch_resent_without_an_id_with_another_percentage_is_not_answered_as_stored_and_lost()
    {
        var at = ThreeDaysAgo();
        JsonObject Switch(int percentage) =>
            At($$"""{"eventType":"Profile Switch","profile":"Day","duration":60,"percentage":{{percentage}},"notes":"{{percentage}} %"}""", at);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[] { Switch(100) });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[] { Switch(130) });

        (await ColumnAsync<int>("SELECT percentage FROM profile_activations WHERE start_timestamp = @key AND deleted_at IS NULL", at))
            .Should().Contain(130);
    }

    private static string? Identifier(string body) => (string?)JsonNode.Parse(body)!["identifier"];

    private static async Task<(HttpStatusCode Status, string Body)> CreateV3Async(HttpClient client, string document, DateTime at)
    {
        var sent = JsonNode.Parse(document)!.AsObject();
        sent["date"] = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        sent["app"] ??= "AAPS";
        sent["device"] ??= "phone";
        sent["utcOffset"] ??= 0;
        var response = await client.PostAsJsonAsync("/api/v3/treatments", sent);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonObject At(string document, DateTime at)
    {
        var sent = JsonNode.Parse(document)!.AsObject();
        sent["created_at"] = Iso(at);
        sent["enteredBy"] = "careportal";
        return sent;
    }

    private async Task<List<JsonObject>> ServedAroundAsync(DateTime at)
    {
        var served = await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v1/treatments?count=100&find[created_at][$gte]={Uri.EscapeDataString(Iso(at.AddMinutes(-1)))}"
            + $"&find[created_at][$lte]={Uri.EscapeDataString(Iso(at.AddMinutes(20)))}");
        return [.. served!.Select(t => t!.AsObject()).OrderBy(t => (string)t["created_at"]!, StringComparer.Ordinal)];
    }

    /// <summary>What a served treatment holds, without its ids and the fields its time gives.</summary>
    private static string Content(JsonObject treatment)
    {
        string[] own = ["_id", "identifier", "id", "created_at", "date", "mills", "timestamp", "srvCreated", "srvModified", "sysTime", "eventTime", "endmills"];
        return new JsonObject(treatment.Where(f => !own.Contains(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))).ToJsonString();
    }

    [Fact]
    public async Task A_resent_treatment_with_no_id_stored_before_the_window_under_its_content_id_updates_that_row()
    {
        var at = ThreeDaysAgo();
        var text = $"content id {Guid.NewGuid():N}";
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", new[]
        {
            new Dictionary<string, object> { ["eventType"] = "Note", ["notes"] = text, ["created_at"] = Iso(at) },
        });
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", new[]
        {
            new Dictionary<string, object>
            {
                ["eventType"] = "Note", ["notes"] = text, ["created_at"] = Iso(at), ["NSCLIENT_ID"] = "client-1",
            },
        });

        (await ColumnAsync<string>(LiveNoteIds, text)).Should().ContainSingle(
            "a row stored before client ids were hashed holds the re-send's content id whether or not the clamp shows it");
    }

    [Theory]
    [InlineData("Note", "notes", "legacy_id")]
    [InlineData("Profile Switch", "profile_activations", "legacy_id")]
    [InlineData("Temporary Target", "state_spans", "original_id")]
    public async Task A_treatment_the_user_deleted_before_the_window_is_not_brought_back_by_a_clamped_resend(
        string eventType, string table, string keyColumn)
    {
        var at = ThreeDaysAgo();
        var id = NewLegacyId();
        object[] treatment =
        [
            new
            {
                _id = id,
                eventType,
                notes = "a note",
                profile = "Day",
                duration = 60,
                targetTop = 140,
                targetBottom = 120,
                created_at = Iso(at),
            },
        ];
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", treatment);
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).EnsureSuccessStatusCode();
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await PostAsync(clamped, "/api/v1/treatments", treatment);

        (await ColumnAsync<Guid>($"SELECT id FROM {table} WHERE {keyColumn} = @key AND deleted_at IS NULL", id))
            .Should().BeEmpty();
    }

    private const string LiveNoteIds =
        "SELECT legacy_id FROM notes WHERE text = @key AND deleted_at IS NULL";

    private const string LiveActivationsAt =
        "SELECT id FROM profile_activations WHERE start_timestamp = @key AND deleted_at IS NULL";

    private const string LiveActivationEnd =
        "SELECT end_timestamp FROM profile_activations WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string LiveDeviceEvents =
        "SELECT id FROM device_events WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string LiveGroupCarbs =
        "SELECT carbs FROM carb_intakes WHERE correlation_id = @key AND deleted_at IS NULL";

    private const string LiveSpans =
        "SELECT id FROM state_spans WHERE original_id = @key AND deleted_at IS NULL";

    private const string LiveBolusesOfInsulin =
        "SELECT id FROM boluses WHERE insulin = @key AND deleted_at IS NULL";

    private const string LiveCarbKeys =
        "SELECT legacy_id FROM carb_intakes WHERE carbs = @key AND deleted_at IS NULL";

    private const string LiveActivationPercentage =
        "SELECT percentage FROM profile_activations WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string SnapshotGroup =
        "SELECT correlation_id FROM uploader_snapshots WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string ApsGroup =
        "SELECT correlation_id FROM aps_snapshots WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string LiveCarbs =
        "SELECT id FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL";

    private const string DeletedCarbsByUser =
        "SELECT deleted_by_user FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NOT NULL";

    private const string DeletedGroupCarbsByUser =
        "SELECT deleted_by_user FROM carb_intakes WHERE correlation_id = @key AND deleted_at IS NOT NULL";

    private const string ExtrasAt =
        "SELECT correlation_id FROM device_status_extras WHERE \"timestamp\" = @key AND deleted_at IS NULL";

    private const string ReportsAt =
        "SELECT correlation_id FROM sensor_state_reports WHERE \"timestamp\" = @key AND deleted_at IS NULL";

    private static Dictionary<string, object> Status(DateTime at, bool withExtras, string? id = null)
    {
        var status = new Dictionary<string, object>
        {
            ["_id"] = id ?? NewLegacyId(),
            ["created_at"] = Iso(at),
            ["mills"] = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            ["device"] = "xdripjs://rig",
            ["uploader"] = new { battery = 80 },
        };
        if (withExtras)
            status["xdripjs"] = new { state = 6, stateString = "OK" };
        return status;
    }

    private static string Id(Dictionary<string, object> status) => (string)status["_id"];

    private static string NewLegacyId() => Guid.NewGuid().ToString("N")[..24];

    private static DateTime ThreeDaysAgo()
    {
        var now = DateTime.UtcNow.AddDays(-3);
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private static DateTime AtSecondsAndMillis(DateTime at, int seconds, int milliseconds) =>
        new(at.Year, at.Month, at.Day, at.Hour, at.Minute, seconds, milliseconds, DateTimeKind.Utc);

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static async Task<string> PostAsync(HttpClient client, string path, object body)
    {
        var response = await client.PostAsJsonAsync(path, body);
        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        return answer;
    }

    private async Task<List<T>> ColumnAsync<T>(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync(sql, reader => reader.GetFieldValue<T>(0), ("key", key));
    }

    private async Task ExecuteAsync(string sql, object key, params (string Name, object Value)[] parameters)
    {
        await using var conn = await TenantConnectionAsync();
        await conn.ExecuteAsync(sql, [("key", key), ("tenant", Fixture.TenantId), .. parameters]);
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
