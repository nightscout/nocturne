using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A pump suspension follows a delete, an edit and a restore of its records: the time suspended is what the records left
/// give when they are all there is.
/// </summary>
/// <remarks>
/// A history is one record after the other: the minute, then <c>s</c>, <c>d</c> or <c>n</c> for a status that says
/// suspended, delivering or nothing of it, and <c>S</c>, <c>R</c> for a Pump Suspend and a Pump Resume.
/// </remarks>
public partial class PumpSuspensionCorrectionIntegrationTests
{
    private sealed record Sent(int Minute, char Kind, string Id)
    {
        public bool IsStatus => char.IsLower(Kind);
    }

    [GeneratedRegex(@"(-?\d+)([sdnSR])")]
    private static partial Regex RecordPattern();

    private static List<Sent> History(string history) =>
        [.. RecordPattern().Matches(history).Select(m => new Sent(int.Parse(m.Groups[1].Value), m.Groups[2].Value[0], NewId()))];

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private JsonObject BodyOf(Sent sent)
    {
        if (!sent.IsStatus)
        {
            var pumpEvent = PumpEvent(sent.Kind == 'S' ? "Pump Suspend" : "Pump Resume", At(sent.Minute));
            pumpEvent["_id"] = sent.Id;
            return pumpEvent;
        }

        var status = JsonSerializer.SerializeToNode(Status(At(sent.Minute), sent.Kind switch { 's' => true, 'd' => false, _ => null }).Body)!.AsObject();
        status["_id"] = sent.Id;
        return status;
    }

    private async Task SendAsync(Sent sent) =>
        await PostAsync(sent.IsStatus ? "/api/v1/devicestatus" : "/api/v1/treatments", new[] { BodyOf(sent) });

    private async Task SendAllAsync(IEnumerable<Sent> history)
    {
        foreach (var sent in history)
            await SendAsync(sent);
    }

    /// <summary>The time suspended, in minutes, however many spans it is split into.</summary>
    private async Task<List<(double Start, double? End)>> SuspendedAsync()
    {
        var merged = new List<(double Start, double? End)>();
        foreach (var (start, end) in await SuspensionsAsync())
        {
            var (from, until) = ((start - _t0).TotalMinutes, (end - _t0)?.TotalMinutes);
            if (from == until)
                continue;
            if (merged.Count > 0)
                merged[^1].End.Should().BeLessThanOrEqualTo(from, "no time is counted in two suspensions");
            if (merged.Count > 0 && !(merged[^1].End < from))
                merged[^1] = (merged[^1].Start, merged[^1].End is { } held && until is { } next ? Math.Max(held, next) : null);
            else
                merged.Add((from, until));
        }

        return merged;
    }

    /// <summary>The time suspended when only <paramref name="history"/> was ever sent. The store is empty after it.</summary>
    private async Task<List<(double Start, double? End)>> SuspendedByAsync(IEnumerable<Sent> history)
    {
        await Fixture.CleanupDatabaseAsync();
        await SendAllAsync(history);
        var suspended = await SuspendedAsync();
        await Fixture.CleanupDatabaseAsync();
        return suspended;
    }

    /// <summary>How one device status goes.</summary>
    public enum StatusDelete
    {
        V1,
        V3,
        Invalid,
        PutWithoutPump,
    }

    private async Task DeleteStatusAsync(Sent status, StatusDelete how)
    {
        switch (how)
        {
            case StatusDelete.V1:
                (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{status.Id}")).EnsureSuccessStatusCode();
                break;
            case StatusDelete.V3:
                (await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{status.Id}")).EnsureSuccessStatusCode();
                break;
            case StatusDelete.Invalid:
                var invalid = BodyOf(status);
                invalid["isValid"] = false;
                await PostAsync("/api/v1/devicestatus", new[] { invalid });
                break;
            case StatusDelete.PutWithoutPump:
                var body = BodyOf(status);
                body.Remove("pump");
                body["uploader"] = new JsonObject { ["battery"] = 50 };
                await PutStatusAsync(status.Id, body);
                break;
        }
    }

    private async Task PutStatusAsync(string id, JsonObject body)
    {
        body["app"] = "AAPS";
        body["date"] = DateTimeOffset.Parse(body["created_at"]!.GetValue<string>()).ToUnixTimeMilliseconds();
        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(StatusDelete.V1)]
    [InlineData(StatusDelete.V3)]
    [InlineData(StatusDelete.Invalid)]
    [InlineData(StatusDelete.PutWithoutPump)]
    public async Task Deleting_the_status_that_opened_a_suspension_starts_it_at_the_next_one_that_says_suspended(StatusDelete how)
    {
        var history = History("-5d 0s 5s 10d 15d");
        await SendAllAsync(history);

        await DeleteStatusAsync(history[1], how);

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)At(10))]);
    }

    /// <summary>Every status of each history is deleted in turn.</summary>
    [Theory]
    [InlineData("-5d 0s 10d 15d")]
    [InlineData("-5d 0s")]
    [InlineData("-5d 0s 5s 10s")]
    [InlineData("-5d 0s 5d 10s 15d")]
    [InlineData("-5d 0s 5s 10s 25d 30d")]
    [InlineData("0s 600n 1500n 1800d")]
    [InlineData("0s 600n 1500n")]
    [InlineData("0s 1200s 2300d")]
    [InlineData("0s 1200s 1500n 1600n")]
    [InlineData("0s 1200s 2300s 2305d")]
    [InlineData("0s 1500s 1505s 1510d")]
    [InlineData("-5d 0S 2s 7s 12d")]
    [InlineData("-5d 0S 60s 90s 110d")]
    [InlineData("-20s -5d 0S 60s 90s 110d")]
    [InlineData("-5d 0S 60s 90s 100R 110d")]
    [InlineData("-5d 0s 60S 90s 100R 110d")]
    [InlineData("-5d 0s 60d 90s 120d 180n 240s 300d")]
    [InlineData("-5d 0s 8R 10d 20s 25d")]
    [InlineData("-5d 0s 5S 10d 15d")]
    [InlineData("-5d 0s 5d 10d 15s 20d")]
    [InlineData("-5d 0s 5s 10s 12d 7R")]
    [InlineData("-5d 0s 5s 10s 12d 7R 20s 25d")]
    [InlineData("10s 12d 7R 0s")]
    public async Task Deleting_a_status_leaves_the_time_suspended_that_the_other_records_give(string history)
    {
        var records = History(history);
        for (var i = 0; i < records.Count; i++)
        {
            if (!records[i].IsStatus)
                continue;
            var expected = await SuspendedByAsync(records.Where((_, index) => index != i));
            await SendAllAsync(records);

            await DeleteStatusAsync(records[i], StatusDelete.V1);

            (await SuspendedAsync()).Should().Equal(expected, "{0} is without {1}{2}", history, records[i].Minute, records[i].Kind);
        }
    }

    [Fact]
    public async Task A_status_that_says_suspended_after_the_one_that_did_was_deleted_opens_a_suspension()
    {
        var history = History("-5d 0s");
        await SendAllAsync(history);
        await DeleteStatusAsync(history[1], StatusDelete.V1);
        (await SuspensionsAsync()).Should().BeEmpty();

        await SendAsync(Status(At(5), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(5), (DateTime?)null)]);
    }

    /// <summary>A cleanup of old statuses does not change the basal totals of their time.</summary>
    [Fact]
    public async Task Deleting_statuses_by_date_keeps_the_suspensions()
    {
        await SendAllAsync(History("-5d 0s 5s 10d"));

        (await AuthenticatedClient.DeleteAsync(
            $"/api/v1/devicestatus?find[created_at][$gte]={Iso(At(-10))}&find[created_at][$lte]={Iso(At(20))}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);
    }

    /// <summary>The status at 0 makes the one at 10 repeat the suspension that the resume ended, unless a person set the end of its own.</summary>
    [Fact]
    public async Task A_status_that_joins_a_suspension_to_one_a_resume_ended_leaves_an_end_a_person_set()
    {
        await SendAllAsync(History("10s 12d 7R"));
        await EditOnlySuspensionAsync(new { endMills = Mills(At(11)) });
        // Back to the time of the delivering status, so only the audit log tells who set it.
        await EditOnlySuspensionAsync(new { endMills = Mills(At(12)) });

        await SendAllAsync(History("0s"));

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(7)), (At(10), (DateTime?)At(12))]);
    }

    /// <summary>A person who ends a suspension where it starts says that there was none.</summary>
    [Fact]
    public async Task A_suspension_a_person_ended_at_its_start_stays_so_when_its_status_is_sent_again()
    {
        var history = History("-5d 0s 5s 10d");
        await SendAllAsync(history);
        await EditOnlySuspensionAsync(new { endMills = Mills(At(0)) });

        await SendAsync(history[1]);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(0))]);
    }

    [Fact]
    public async Task Deleting_a_status_keeps_an_end_a_person_set()
    {
        var history = History("-5d 0s 5s 10d 15d");
        await SendAllAsync(history);
        await EditOnlySuspensionAsync(new { endMills = Mills(At(8)) });

        await DeleteStatusAsync(history[3], StatusDelete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(8))]);
    }

    [Theory]
    [InlineData("-5d 0s 5s 10d 15d", 1, 'd')]
    [InlineData("-5d 0s 5s 10d 15d", 3, 's')]
    [InlineData("-5d 0s 5s 10d 15d", 2, 'd')]
    [InlineData("-5d 0d 5s 10d 15d", 1, 's')]
    public async Task A_status_replaced_by_one_that_says_otherwise_gives_the_time_that_one_gives(string history, int at, char kind)
    {
        var records = History(history);
        var changed = records[at] with { Kind = kind };
        var expected = await SuspendedByAsync(records.Select((r, i) => i == at ? changed : r));
        await SendAllAsync(records);

        await PutStatusAsync(changed.Id, BodyOf(changed));

        (await SuspendedAsync()).Should().Equal(expected);
    }

    /// <summary>
    /// The status after the one sent again is inside a suspension that a pump event opened, and is folded again with it.
    /// </summary>
    [Fact]
    public async Task A_status_sent_again_before_the_suspension_of_an_event_opens_none_inside_it()
    {
        var records = History("-5d 0S 60s 90s 110d");
        await SendAllAsync(records);
        var before = await SuspensionsAsync();

        await SendAsync(records[0]);

        (await SuspensionsAsync()).Should().Equal(before);
    }

    private static DeviceEvent Synced(DeviceEventType type, DateTime at, string id) => new()
    {
        EventType = type,
        Timestamp = at,
        LegacyId = id,
        SyncIdentifier = id,
        DataSource = "glooko-connector",
        Device = "glooko-connector",
    };

    private async Task PublishAsync(params DeviceEvent[] events)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, Tenant, "test:connector");
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Device.PublishDeviceEventsAsync(
            events, "glooko-connector", WriteOrigin.Live)).Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task Deleting_an_event_by_its_sync_identifier_takes_back_what_it_did(int deleted)
    {
        await PublishAsync(Synced(DeviceEventType.PumpSuspend, At(0), "sync-0"), Synced(DeviceEventType.PumpResume, At(10), "sync-10"));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(10))]);

        (await AuthenticatedClient.DeleteAsync(
            $"/api/v4/observations/device-events/by-sync-id?dataSource=glooko-connector&syncIdentifier=sync-{deleted}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal(deleted == 0 ? [] : [(At(0), (DateTime?)null)]);
    }

    private async Task<Guid> RowIdAsync(string legacyId)
    {
        await using var conn = await OpenPostgresAsync();
        return (await conn.QueryAsync(
            "SELECT id FROM device_events WHERE tenant_id = @tenant AND legacy_id = @id", r => r.GetGuid(0),
            ("tenant", Fixture.TenantId), ("id", legacyId))).Should().ContainSingle().Subject;
    }

    /// <summary>How the time or the type of an event is changed under its id.</summary>
    public enum Edit
    {
        V4,
        V1Post,
        V1Put,
    }

    private async Task EditEventAsync(Sent edited, Edit how)
    {
        var body = BodyOf(edited);
        var response = how switch
        {
            Edit.V4 => await AuthenticatedClient.PutAsJsonAsync(
                $"/api/v4/observations/device-events/{await RowIdAsync(edited.Id)}",
                new { timestamp = At(edited.Minute), eventType = edited.Kind == 'S' ? "PumpSuspend" : "PumpResume" }),
            Edit.V1Post => await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { body }),
            _ => await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", body),
        };
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    public static TheoryData<string, int, string, Edit> Edits
    {
        get
        {
            var data = new TheoryData<string, int, string, Edit>();
            foreach (var how in Enum.GetValues<Edit>())
            {
                data.Add("0S 10R", 0, "3S", how);
                data.Add("0S 10R", 0, "-3S", how);
                data.Add("0S 10R", 0, "12S", how);
                data.Add("0S 10R", 1, "7R", how);
                data.Add("0S 10R", 1, "14R", how);
                data.Add("0S 10R 20S 30R", 1, "25R", how);
                data.Add("0S 10R 20S 30R", 2, "5S", how);
                data.Add("0S 10R 20S 30R", 2, "-5S", how);
                data.Add("0S 10R", 0, "0R", how);
                data.Add("0S 10R", 1, "10S", how);
                data.Add("0S 5R 10R", 1, "5S", how);
                data.Add("0S 5S 10R", 0, "0R", how);
                data.Add("0S", 0, "4S", how);
                data.Add("-5d 0S 2s 7s 12d", 1, "4S", how);
                data.Add("0S 50R 40S 80R", 0, "60S", how);
                data.Add("-5d 0s 5s 10s 12d 7R", 5, "3R", how);
                data.Add("-5d 0s 5s 10s 12d 7R", 5, "14R", how);
                data.Add("-5d 0s 5s 10s 12d 14R", 5, "7R", how);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task An_edited_event_gives_the_time_suspended_that_it_would_as_sent_so(string history, int at, string to, Edit how)
    {
        var records = History(history);
        var edited = History(to).Single() with { Id = records[at].Id };
        var expected = await SuspendedByAsync(records.Select((r, i) => i == at ? edited : r).OrderBy(r => r.Minute));
        await SendAllAsync(records);

        await EditEventAsync(edited, how);

        (await SuspendedAsync()).Should().Equal(expected);
    }

    [Theory]
    [InlineData("SiteChange", "0S 10R", 0)]
    [InlineData("SiteChange", "0S 10R 20R", 1)]
    public async Task An_event_edited_to_another_kind_is_taken_back(string kind, string history, int at)
    {
        var records = History(history);
        var expected = await SuspendedByAsync(records.Where((_, i) => i != at));
        await SendAllAsync(records);

        (await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(records[at].Id)}",
            new { timestamp = At(records[at].Minute), eventType = kind })).EnsureSuccessStatusCode();

        (await SuspendedAsync()).Should().Equal(expected);
    }

    /// <summary>The suspension of the suspend at 40 had started at 50, where the deleted one ended.</summary>
    [Fact]
    public async Task Deleting_a_suspend_gives_a_suspend_it_covered_its_own_start()
    {
        var records = History("0S 50R 40S 80R");
        await PostAsync("/api/v1/treatments", records[..2].Select(BodyOf).ToArray());
        await PostAsync("/api/v1/treatments", records[2..].Select(BodyOf).ToArray());
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(50)), (At(50), (DateTime?)At(80))]);

        await DeleteAsync(BodyOf(records[0]), Delete.V1);

        (await SuspensionsAsync()).Should().Equal([(At(40), (DateTime?)At(50))]);
    }

    [Fact]
    public async Task A_connectors_event_sent_again_through_the_v4_api_at_another_time_moves_its_suspension()
    {
        await PublishAsync(Synced(DeviceEventType.PumpSuspend, At(0), "sync-0"), Synced(DeviceEventType.PumpResume, At(10), "sync-10"));

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/observations/device-events/bulk", new[]
        {
            new { timestamp = At(4), eventType = "PumpSuspend", dataSource = "glooko-connector", syncIdentifier = "sync-0" },
        });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        (await SuspensionsAsync()).Should().Equal([(At(4), (DateTime?)At(10))]);
    }

    /// <summary>The records after the late status are stored, so what it opens ends at the first of them that resumes.</summary>
    [Theory]
    [InlineData("-5d 0s 5s 10d 15d", 10)]
    [InlineData("-5d 0s 5s 8R", 8)]
    [InlineData("-5d 0S 2s 7s 12d", 12)]
    public async Task A_late_status_before_a_suspension_a_person_deleted_opens_none_without_an_end(string history, int end)
    {
        await SendAllAsync(History(history));
        await DeleteOnlySuspensionAsync();

        await SendAsync(Status(At(-2), suspended: true));

        (await SuspensionsAsync()).Should().Equal([(At(-2), (DateTime?)At(end))]);
    }

    /// <summary>The records of <paramref name="meanwhile"/> arrive while the event is deleted.</summary>
    [Theory]
    [InlineData("-5d 0S 10R", 2, "15d")]
    [InlineData("-5d 0S 60s 90s 100R", 4, "110d")]
    [InlineData("-5d 0s 90s 100R", 3, "110d 120d")]
    [InlineData("-5d 0S 0R 10R", 2, "")]
    [InlineData("0S 5S 10R", 0, "")]
    [InlineData("0S 5S 10R", 1, "")]
    [InlineData("0S 50R 40S 80R", 0, "")]
    [InlineData("-5d 0S 20d 60R", 3, "100s 160d")]
    [InlineData("-5d 0s 50s 100s 105d 60R", 5, "")]
    public async Task A_deleted_event_restored_gives_the_time_suspended_that_it_would_have(string history, int at, string meanwhile)
    {
        var (records, later) = (History(history), History(meanwhile));
        var expected = await SuspendedByAsync(records.Concat(later));
        await SendAllAsync(records);
        var id = await RowIdAsync(records[at].Id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        await SendAllAsync(later);

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspendedAsync()).Should().Equal(expected);
    }

    /// <summary>The status says when the pump resumed, so nothing marks the end it gave as an estimate.</summary>
    [Theory]
    [InlineData("-5d 0S 60s 90s 95R", 4)]
    [InlineData("-5d 0s 90s 95R", 3)]
    public async Task A_restored_resume_cuts_a_suspension_that_a_status_ended_meanwhile(string history, int at)
    {
        var records = History(history);
        await SendAllAsync(records);
        var id = await RowIdAsync(records[at].Id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        await SendAllAsync(History("100d"));
        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(100))]);

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(95))]);
    }

    /// <summary>The suspend at 97 opened nothing, since the suspension it is after held its time while the resume was deleted.</summary>
    [Theory]
    [InlineData("100d 97S")]
    [InlineData("100d 97S 200R")]
    [InlineData("100d 97S 150S 200R")]
    public async Task A_restored_resume_gives_the_time_after_it_to_a_suspend_that_came_meanwhile(string meanwhile)
    {
        var records = History("-5d 0S 60s 90s 95R");
        await SendAllAsync(records);
        var id = await RowIdAsync(records[4].Id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        await SendAllAsync(History(meanwhile));
        (await SuspensionsAsync())[0].Should().Be((At(0), (DateTime?)At(100)));

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Take(2).Should().Equal([(At(0), (DateTime?)At(95)), (At(97), (DateTime?)At(100))]);
        (await SuspensionsAsync()).Skip(2).Should().Equal(meanwhile.Contains("150S") ? [(At(150), (DateTime?)At(200))] : []);
    }

    [Fact]
    public async Task A_restored_resume_keeps_an_end_a_person_set()
    {
        var records = History("-5d 0S 60s 90s 95R");
        await SendAllAsync(records);
        var id = await RowIdAsync(records[4].Id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        await SendAllAsync(History("100d"));
        await EditOnlySuspensionAsync(new { endMills = Mills(At(98)) });

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(0), (DateTime?)At(98))]);
    }

    [Fact]
    public async Task A_suspend_and_a_resume_of_one_time_uploaded_together_are_the_same_once_the_suspend_is_restored()
    {
        var (suspend, resume) = (History("0S")[0], History("0R")[0]);
        await PostAsync("/api/v1/treatments", new[] { BodyOf(suspend), BodyOf(resume) });
        (await SuspendedAsync()).Should().BeEmpty();
        var id = await RowIdAsync(suspend.Id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspendedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_restored_suspend_brings_back_what_a_person_set_on_its_suspension()
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        await SendAsync(PumpEvent("Pump Resume", At(10)));
        await EditOnlySuspensionAsync(new { startMills = Mills(At(3)), metadata = new { note = "set change" } });
        var id = await RowIdAsync(suspend["_id"]!.GetValue<string>());
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();
        (await SuspensionsAsync()).Should().BeEmpty();

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{id}/restore", null)).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(3), (DateTime?)At(10))]);
        (await MetadataAsync()).Should().Contain("set change");
    }

    /// <summary>A client signed in as the owner, whose edits are a person's, as those of the API secret are not.</summary>
    private async Task<HttpClient> SignedInAsync()
    {
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(
            Fixture.CookieOrigin, new Cookie(".Nocturne.AccessToken", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId)));
        return Fixture.CreateHttpClient(handler);
    }

    /// <summary>A person moves the time of a connector's event, and the connector sends the event again.</summary>
    [Theory]
    [InlineData("sync-0", 4)]
    [InlineData("sync-10", 14)]
    public async Task An_edited_event_of_a_connector_keeps_its_suspension_when_it_is_sent_again(string edited, int to)
    {
        DeviceEvent[] events = [Synced(DeviceEventType.PumpSuspend, At(0), "sync-0"), Synced(DeviceEventType.PumpResume, At(10), "sync-10")];
        await PublishAsync(events);
        using var person = await SignedInAsync();
        (await person.PutAsJsonAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(edited)}",
            new
            {
                timestamp = At(to),
                eventType = edited == "sync-0" ? "PumpSuspend" : "PumpResume",
                dataSource = "glooko-connector",
                syncIdentifier = edited,
            })).EnsureSuccessStatusCode();
        List<(DateTime Start, DateTime? End)> expected = edited == "sync-0" ? [(At(4), At(10))] : [(At(0), At(14))];
        (await SuspensionsAsync()).Should().Equal(expected);

        await PublishAsync(Synced(DeviceEventType.PumpSuspend, At(0), "sync-0"), Synced(DeviceEventType.PumpResume, At(10), "sync-10"));

        (await SuspensionsAsync()).Should().Equal(expected);
    }

    [Fact]
    public async Task A_suspend_that_a_connector_moves_before_a_stored_resume_ends_there()
    {
        await PublishAsync(
            Synced(DeviceEventType.PumpResume, At(-10), "sync-r"), Synced(DeviceEventType.PumpSuspend, At(0), "sync-0"),
            Synced(DeviceEventType.PumpResume, At(10), "sync-10"));

        await PublishAsync(Synced(DeviceEventType.PumpSuspend, At(-20), "sync-0"));

        (await SuspensionsAsync()).Should().Equal([(At(-20), (DateTime?)At(-10))]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_sent_again_under_a_new_id_and_the_same_sync_identifier_moves_its_suspension(bool ended)
    {
        JsonObject Suspend(string id, int minute)
        {
            var body = PumpEvent("Pump Suspend", At(minute));
            (body["_id"], body["syncIdentifier"], body["data_source"]) = (id, "same", "loop");
            return body;
        }

        await SendAsync(Suspend(NewId(), 0));
        if (ended)
            await SendAsync(PumpEvent("Pump Resume", At(10)));

        await SendAsync(Suspend(NewId(), 4));

        (await SuspensionsAsync()).Should().Equal([(At(4), ended ? At(10) : (DateTime?)null)]);
    }

    [Fact]
    public async Task A_pump_snapshot_sent_again_without_a_sync_identifier_does_not_open_a_suspension_a_person_deleted()
    {
        async Task SnapshotAsync(int minute, bool suspended) => await PostAsync(
            "/api/v4/device-status/pump", new[] { new { timestamp = At(minute), clock = Iso(At(minute)), device = "pump", suspended } });
        await SnapshotAsync(-5, false);
        await SnapshotAsync(0, true);
        await DeleteOnlySuspensionAsync();

        await SnapshotAsync(0, true);

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(500)]
    [InlineData(501)]
    public async Task Deleting_many_events_at_once_takes_their_suspensions(int count)
    {
        var suspend = PumpEvent("Pump Suspend", At(0));
        await SendAsync(suspend);
        var id = suspend["_id"]!.GetValue<string>();
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                """
                INSERT INTO device_events (id, tenant_id, legacy_id, event_type, "timestamp", data_source)
                SELECT gen_random_uuid(), @tenant, 'copy-' || n, 'PumpSuspend', @at, 'copy-' || n FROM generate_series(2, @count) n;
                INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
                SELECT gen_random_uuid(), @tenant, l.canonical_id, l.record_type, e.id, l.source_timestamp, e.data_source, false, now()
                FROM device_events e, linked_records l
                WHERE e.tenant_id = @tenant AND e.legacy_id LIKE 'copy-%' AND l.tenant_id = @tenant
                  AND l.record_id = (SELECT id FROM device_events WHERE tenant_id = @tenant AND legacy_id = @id);
                """,
                ("tenant", Fixture.TenantId), ("at", At(0)), ("count", count), ("id", id));

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A credential limited to the last 24 hours deletes a resume it can read, whose pump clock was ahead: the resume ended
    /// the suspension when it arrived, before those hours.
    /// </summary>
    [Fact]
    public async Task A_limited_credential_that_deletes_a_resume_reopens_the_suspension_it_ended_before_the_window()
    {
        var now = AtMillisecond(DateTime.UtcNow);
        var (suspend, resume) = (PumpEvent("Pump Suspend", now.AddHours(-30)), PumpEvent("Pump Resume", now.AddHours(-26)));
        (suspend["app"], suspend["data_source"]) = ("hidden", "hidden");
        await SendAsync(suspend);
        await SendAsync(resume);
        var id = await RowIdAsync(resume["_id"]!.GetValue<string>());
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                """UPDATE device_events SET sys_created_at = "timestamp", "timestamp" = @at WHERE id = @id""",
                ("at", now.AddHours(-2)), ("id", id));
        using var limited = await CreateHistoryClampedClientAsync();
        (await limited.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().NotContain("Suspended");

        (await limited.DeleteAsync($"/api/v4/observations/device-events/{id}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(now.AddHours(-30), (DateTime?)null)]);
        (await limited.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain("Suspended")
            .And.NotContain("hidden", "the limited credential does not learn who reported what it brought into its window");
        (await AuthenticatedClient.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain("hidden");
    }

    /// <summary>
    /// A person moved the start of a suspension before the window. The first suspended status it covered is before the window
    /// too, and gives what is suspended once a limited credential deletes the suspend.
    /// </summary>
    [Fact]
    public async Task A_limited_credential_that_deletes_a_suspend_leaves_what_a_status_before_the_window_says()
    {
        var now = AtMillisecond(DateTime.UtcNow);
        await SendAsync(Status(now.AddHours(-31), suspended: false));
        var suspend = PumpEvent("Pump Suspend", now.AddHours(-2));
        await SendAsync(suspend);
        await EditOnlySuspensionAsync(new { startMills = Mills(now.AddHours(-30)) });
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/device-status/pump", new[]
        {
            new { timestamp = now.AddHours(-28), clock = Iso(now.AddHours(-28)), device = "hidden", suspended = true },
        })).EnsureSuccessStatusCode();
        await SendAsync(Status(now.AddHours(-10), suspended: true));
        await SendAsync(PumpEvent("Pump Resume", now.AddHours(-1)));
        (await SuspensionsAsync()).Should().Equal([(now.AddHours(-30), (DateTime?)now.AddHours(-1))]);
        using var limited = await CreateHistoryClampedClientAsync();

        (await limited.DeleteAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(suspend["_id"]!.GetValue<string>())}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(now.AddHours(-28), (DateTime?)now.AddHours(-1))]);
        (await limited.GetStringAsync("/api/v4/state-spans?limit=1000")).Should().Contain("Suspended").And.NotContain("hidden");
    }

    /// <summary>A person moved both ends of the suspension before the window, which the suspend itself is in.</summary>
    [Fact]
    public async Task A_limited_credential_that_deletes_a_suspend_takes_a_suspension_that_ended_before_the_window()
    {
        var now = AtMillisecond(DateTime.UtcNow);
        var suspend = PumpEvent("Pump Suspend", now.AddHours(-2));
        await SendAsync(suspend);
        await EditOnlySuspensionAsync(new { startMills = Mills(now.AddHours(-30)), endMills = Mills(now.AddHours(-28)) });
        using var limited = await CreateHistoryClampedClientAsync();

        (await limited.DeleteAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(suspend["_id"]!.GetValue<string>())}")).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("-5d 0s 5s 10d 15d", 1, 'd')]
    [InlineData("-5d 0s 5s 10d 15d", 3, 's')]
    public async Task A_status_uploaded_again_that_says_otherwise_gives_the_time_that_one_gives(string history, int at, char kind)
    {
        var records = History(history);
        var changed = records[at] with { Kind = kind };
        var expected = await SuspendedByAsync(records.Select((r, i) => i == at ? changed : r));
        await SendAllAsync(records);

        await SendAsync(changed);

        (await SuspendedAsync()).Should().Equal(expected);
    }

    [Fact]
    public async Task A_suspension_a_person_deleted_stays_deleted_when_its_first_status_is_deleted()
    {
        var records = History("-5d 0s 5s 10d");
        await SendAllAsync(records);
        await DeleteOnlySuspensionAsync();

        await DeleteStatusAsync(records[1], StatusDelete.V1);

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    /// <summary>The instance or source that reported a suspension with a key of its own ends it, not the statuses here.</summary>
    [Fact]
    public async Task Deleting_a_status_keeps_the_end_of_a_suspension_another_source_reported()
    {
        var records = History("-5d 0s 10d 20d");
        await SendAllAsync(records);
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                "UPDATE state_spans SET original_id = 'other:1', source = 'other' WHERE tenant_id = @tenant AND category = 'PumpMode' AND state = 'Suspended'",
                ("tenant", Fixture.TenantId));

        await DeleteStatusAsync(records[2], StatusDelete.V1);

        (await SuspensionsAsync()).Should().Contain((At(0), (DateTime?)At(10)));
    }

    /// <summary>A person's type stays on the event, so the source that sends the old one again reports no suspension.</summary>
    [Fact]
    public async Task An_event_a_person_gave_another_type_opens_nothing_when_its_source_sends_it_again()
    {
        var suspend = History("0S")[0];
        await SendAsync(suspend);
        await SetDataSourceAsync(BodyOf(suspend), "nightscout-connector");
        using var person = await SignedInAsync();
        (await person.PutAsJsonAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(suspend.Id)}",
            new { timestamp = At(0), eventType = "SiteChange", dataSource = "nightscout-connector" })).EnsureSuccessStatusCode();
        (await SuspensionsAsync()).Should().BeEmpty();

        await using (var scope = TenantJobScope.Open(Fixture.Services, Tenant, "test:pull"))
        {
            var sent = JsonSerializer.Deserialize<Treatment>(BodyOf(suspend).ToJsonString())!;
            sent.Mills = Mills(At(0));
            (sent.Notes, sent.DataSource) = ("again", "nightscout-connector");
            await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync([sent], WriteOrigin.Live, default);
        }

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_edited_again_by_another_way_still_takes_its_suspension_along()
    {
        var records = History("0S 60R");
        await SendAllAsync(records);
        await SetDataSourceAsync(BodyOf(records[0]), "nightscout-connector");
        using var person = await SignedInAsync();
        (await person.PutAsJsonAsync(
            $"/api/v4/observations/device-events/{await RowIdAsync(records[0].Id)}",
            new { timestamp = At(10), eventType = "PumpSuspend" })).EnsureSuccessStatusCode();

        (await person.PostAsJsonAsync("/api/v1/treatments", new[] { BodyOf(records[0] with { Minute = 20 }) })).EnsureSuccessStatusCode();

        (await SuspensionsAsync()).Should().Equal([(At(20), (DateTime?)At(60))]);
    }

    /// <summary>The suspension is where the event is, whether or not the write that failed had committed.</summary>
    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 0)]
    public async Task An_edit_that_fails_leaves_the_suspension_with_its_event(bool committed, int start)
    {
        var records = History("0S 10R");
        await SendAllAsync(records);
        await using (var scope = TenantJobScope.Open(Fixture.Services, Tenant, "test:edit"))
        {
            var events = scope.ServiceProvider.GetRequiredService<Core.Contracts.V4.Repositories.IDeviceEventRepository>();
            var stored = (await events.GetByIdAsync(await RowIdAsync(records[0].Id)))!;
            var sent = (await events.GetByIdAsync(stored.Id))!;
            sent.Timestamp = At(4);
            var edit = () => scope.ServiceProvider.GetRequiredService<ITreatmentService>().EditPumpEventsAsync<bool>([(stored, sent)], async () =>
            {
                if (committed)
                    await events.UpdateAsync(sent.Id, sent, WriteOrigin.Live);
                throw new InvalidOperationException("the write failed");
            });
            await edit.Should().ThrowAsync<InvalidOperationException>();
        }

        (await SuspensionsAsync()).Should().Equal([(At(start), (DateTime?)At(10))]);
    }
}
