using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// v1 and v3 serve a duplicate group as its primary, filled from its other copies, under the id of
/// the copy that arrived first, and a by-id read, edit or delete naming that id reaches the group.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class DuplicateGroupServingIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime At = new(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc);
    private static readonly long AtMills = new DateTimeOffset(At).ToUnixTimeMilliseconds();
    private const string RelayLegacyId = "5f00000000000000000000a1";
    private const string DeviceLegacyId = "5f00000000000000000000d1";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reading_group_is_served_by_v1_and_v3_as_the_device_reading_under_the_first_arrivals_id(bool relayFirst)
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst);
        var servedId = relayFirst ? RelayLegacyId : DeviceLegacyId;

        var listed = await InScopeAsync(s => s.GetRequiredService<IEntryService>().QueryEntriesAsync(
            new EntryQuery { Type = "sgv", Count = 10, FromMills = AtMills - 60_000 }));
        var history = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntriesModifiedSinceAsync(0, 100));

        foreach (var served in new[] { listed.Should().ContainSingle().Subject, history.Records.Should().ContainSingle().Subject })
        {
            served.Id.Should().Be(servedId, "a client holds the group under the id it was first served");
            served.Sgv.Should().Be(device.Mgdl, "the device's own reading is the group's primary");
            served.Direction.Should().Be("Flat", "a field the device reading lacks is filled from the relay copy");
        }

        relay.Mgdl.Should().NotBe(device.Mgdl);
    }

    [Theory]
    [InlineData(RelayLegacyId)]
    [InlineData(DeviceLegacyId)]
    public async Task A_by_id_read_and_edit_naming_either_member_reach_the_device_reading(string id)
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst: true);

        var read = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntryByIdAsync(id));
        read!.Sgv.Should().Be(device.Mgdl);

        var edited = await InScopeAsync(s => s.GetRequiredService<IEntryService>().UpdateEntryAsync(
            id, new Entry { Type = "sgv", Sgv = 150, Mills = AtMills, Device = "dexcom" }));

        edited!.Id.Should().Be(id);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = await db.SensorGlucose.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[device.Id].Mgdl.Should().Be(150, "an edit naming the group's id is written onto its primary");
        rows[relay.Id].Mgdl.Should().Be(relay.Mgdl);
    }

    /// <summary>The relay's reading by its uploaded id, by its row's id, and by its time with no id.</summary>
    [Theory]
    [InlineData("legacy id", true)]
    [InlineData("legacy id", false)]
    [InlineData("row id", true)]
    [InlineData("time", true)]
    [InlineData("time", false)]
    public async Task A_v3_reading_sent_again_changes_the_uploaders_own_reading(string by, bool relayFirst)
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst);
        var id = by switch { "legacy id" => RelayLegacyId, "row id" => relay.Id.ToString(), _ => null };
        var document = new JsonObject { ["type"] = "sgv", ["sgv"] = 140, ["date"] = AtMills, ["utcOffset"] = 0 };
        if (id is not null)
            document["identifier"] = id;

        var answer = await AuthenticatedClient.PostAsJsonAsync("/api/v3/entries", document);

        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!["isDeduplication"]!.GetValue<bool>().Should().BeTrue();
        JsonNode.Parse(body)!["identifier"]!.GetValue<string>().Should().Be(RelayLegacyId);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = await db.SensorGlucose.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows.Should().HaveCount(2);
        rows[relay.Id].Mgdl.Should().Be(140);
        rows[device.Id].Mgdl.Should().Be(device.Mgdl, "the device's reading is another source's");
        rows[device.Id].Timestamp.Should().Be(device.Timestamp);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task A_v3_edit_naming_the_first_arrival_changes_the_reading_shown(string method)
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst: true);
        var document = new JsonObject { ["sgv"] = 140 };
        if (method == "PUT")
            (document["type"], document["date"]) = ("sgv", new DateTimeOffset(device.Timestamp).ToUnixTimeMilliseconds());

        var answer = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(new HttpMethod(method), $"/api/v3/entries/{RelayLegacyId}") { Content = JsonContent.Create(document) });

        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = await db.SensorGlucose.AsNoTracking().ToDictionaryAsync(r => r.Id);
        rows[device.Id].Mgdl.Should().Be(140);
        rows[relay.Id].Mgdl.Should().Be(relay.Mgdl);
    }

    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task A_type_change_naming_the_first_arrival_moves_that_reading_and_leaves_the_other_source_live(string edit)
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst: true);

        await InScopeAsync(s => edit == "put"
            ? s.GetRequiredService<IEntryService>().UpdateEntryAsync(
                RelayLegacyId, new Entry { Type = "mbg", Mbg = 150, Mills = AtMills, Device = "meter" })
            : s.GetRequiredService<IEntryService>().PatchEntryAsync(
                RelayLegacyId, JsonSerializer.SerializeToElement(new { type = "mbg", mbg = 150 })));

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var readings = await db.SensorGlucose.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AsNoTracking()
                .ToDictionaryAsync(r => r.Id);
            readings[device.Id].DeletedAt.Should().BeNull("another source's reading is not deleted by an edit of the relay's");
            readings[device.Id].Mgdl.Should().Be(device.Mgdl);
            readings[relay.Id].DeletedAt.Should().NotBeNull("the named reading moved to the meter table");
            db.Entry(readings[relay.Id]).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue.Should().BeFalse();
            readings.Values.Where(r => r.Id != relay.Id).Should().OnlyContain(r => r.DeletedAt == null);
            (await db.MeterGlucose.AsNoTracking().Where(m => m.LegacyId == RelayLegacyId).Select(m => m.Mgdl).ToListAsync())
                .Should().Equal(150);
        }

        var read = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntryByIdAsync(RelayLegacyId));
        read!.Type.Should().Be("mbg");
        var deviceRead = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntryByIdAsync(DeviceLegacyId));
        deviceRead!.Type.Should().Be("sgv");
        deviceRead.Sgv.Should().Be(device.Mgdl);

        await SettleHistoryAsync();
        var history = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntriesModifiedSinceAsync(0, 100));
        var held = new Dictionary<string, Entry> { [RelayLegacyId] = new() { Id = RelayLegacyId, Type = "sgv" } };
        var sgvs = new HashSet<string> { RelayLegacyId };
        foreach (var record in history.Records)
        {
            if (record.IsValid == false)
            {
                held.Remove(record.Id!);
                sgvs.Remove(record.Id!);
                continue;
            }

            held[record.Id!] = record;
            if (record.Type == "sgv")
                sgvs.Add(record.Id!);
        }

        held.Values.Select(e => (e.Id, e.Type)).Should().BeEquivalentTo([(RelayLegacyId, "mbg"), (DeviceLegacyId, "sgv")]);
        sgvs.Should().Equal([DeviceLegacyId], "a follower that keeps only sgvs, as AAPS does, holds one at this time");
    }

    [Fact]
    public async Task A_by_id_delete_naming_the_first_arrival_deletes_the_reading_group()
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst: true);

        (await InScopeAsync(s => s.GetRequiredService<IEntryService>().DeleteEntryAsync(RelayLegacyId))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.Id == relay.Id || r.Id == device.Id).Select(r => r.DeletedAt).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(d => d != null);
        var history = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntriesModifiedSinceAsync(0, 100));
        history.Records.Select(r => r.Id).Should().Contain(RelayLegacyId, "the client is sent the delete of the id it holds");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bolus_group_is_served_by_v1_and_v3_as_the_device_bolus_under_the_first_arrivals_id(bool relayFirst)
    {
        var (relay, device) = await SeedBolusesAsync(relayFirst);
        var servedId = (relayFirst ? relay : device).Id.ToString();

        var listed = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsByRangeAsync(
            AtMills - 60_000, AtMills + 60_000));
        var history = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0));

        foreach (var served in new[] { listed.Should().ContainSingle().Subject, history.Should().ContainSingle().Subject })
        {
            served.Id.Should().Be(servedId, "a client holds the group under the id it was first served");
            served.Insulin.Should().Be(device.Insulin, "the device's own bolus is the group's primary");
            served.InsulinType.Should().Be("Novorapid", "a field the device bolus lacks is filled from the relay copy");
        }
    }

    [Fact]
    public async Task A_by_id_read_and_delete_naming_the_first_arrival_reach_the_bolus_group()
    {
        var (relay, device) = await SeedBolusesAsync(relayFirst: true);
        var servedId = MongoObjectId.FromGuid(relay.Id);

        var read = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(servedId));
        read!.Insulin.Should().Be(device.Insulin);

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(servedId))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.IgnoreQueryFilters().AsNoTracking()
                .Where(b => b.Id == relay.Id || b.Id == device.Id).Select(b => b.DeletedAt).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(d => d != null);
        var history = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0));
        history.Should().Contain(t => t.Id == relay.Id.ToString() && t.IsValid == false, "the client is sent the delete of the id it holds");
    }

    [Fact]
    public async Task Deleting_and_restoring_the_first_arrival_sends_the_reading_group_again_under_its_new_id()
    {
        var (relay, device) = await SeedReadingsAsync(relayFirst: true);
        var cursor = await LastStampAsync(db => db.SensorGlucose.IgnoreQueryFilters().Select(r => r.SysUpdatedAt));
        var deleting = new RecordedWrites();

        await InScopeAsync(s => Readings(s, deleting).DeleteAsync(
            RecordSelector.ForSource(DataSources.GlookoConnector), WriteOrigin.Live));

        var afterDelete = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntriesModifiedSinceAsync(cursor, 100));
        afterDelete.Records.Should().Contain(e => e.Id == DeviceLegacyId && e.Sgv == device.Mgdl,
            "the group is now served under the device reading's id, so the client is sent it there");
        deleting.Updated.Should().ContainSingle().Which.Id.Should().Be(device.Id, "a socket client is sent the group again too");
        deleting.Entries.Updated.Should().ContainSingle().Which.Should().Match<Entry>(e => e.Id == DeviceLegacyId && e.Sgv == device.Mgdl);

        cursor = await LastStampAsync(db => db.SensorGlucose.IgnoreQueryFilters().Select(r => r.SysUpdatedAt));
        var restoring = new RecordedWrites();
        await InScopeAsync(s => Readings(s, restoring).RestoreAsync(relay.Id, WriteOrigin.Live));

        var afterRestore = await InScopeAsync(s => s.GetRequiredService<IEntryService>().GetEntriesModifiedSinceAsync(cursor, 100));
        afterRestore.Records.Should().Contain(e => e.Id == RelayLegacyId && e.Sgv == device.Mgdl,
            "the restored relay copy arrived first, so the group is served under its id again");
        restoring.Updated.Should().ContainSingle().Which.Id.Should().Be(device.Id);
        restoring.Entries.Updated.Should().ContainSingle().Which.Should().Match<Entry>(e => e.Id == RelayLegacyId && e.Sgv == device.Mgdl);
    }

    [Fact]
    public async Task Deleting_and_restoring_the_first_arrival_sends_the_bolus_group_again_under_its_new_id()
    {
        var (relay, device) = await SeedBolusesAsync(relayFirst: true);
        var cursor = await LastStampAsync(db => db.Boluses.IgnoreQueryFilters().Select(b => b.SysUpdatedAt));
        var deleting = new RecordedWrites();

        await InScopeAsync(s => Boluses(s, deleting).DeleteFromSourceAsync(
            DataSources.GlookoConnector, ["glooko-bolus-1"], WriteOrigin.Live));

        var afterDelete = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(cursor));
        afterDelete.Should().Contain(t => t.Id == device.Id.ToString() && t.Insulin == device.Insulin,
            "the group is now served under the device bolus's id, so the client is sent it there");
        deleting.Updated.Should().ContainSingle().Which.Id.Should().Be(device.Id, "a socket client is sent the group again too");

        cursor = await LastStampAsync(db => db.Boluses.IgnoreQueryFilters().Select(b => b.SysUpdatedAt));
        var restoring = new RecordedWrites();
        await InScopeAsync(s => Boluses(s, restoring).RestoreAsync(relay.Id, WriteOrigin.Live));

        var afterRestore = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(cursor));
        afterRestore.Should().Contain(t => t.Id == relay.Id.ToString() && t.Insulin == device.Insulin,
            "the restored relay copy arrived first, so the group is served under its id again");
        restoring.Updated.Should().ContainSingle().Which.Id.Should().Be(device.Id);
    }

    [Fact]
    public async Task A_held_food_log_never_names_the_carb_group_loops_read_and_its_delete_never_reaches_history()
    {
        var held = new CarbIntakeEntity
        {
            Timestamp = At,
            Carbs = 40,
            DataSource = DataSources.GoogleHealthConnector,
            SyncIdentifier = FoodLogCarbs.Held(Guid.CreateVersion7()),
        };
        var pump = new CarbIntakeEntity
        {
            Timestamp = At.AddSeconds(30),
            Carbs = 42,
            DataSource = DataSources.CareLinkConnector,
            LegacyId = "pump-carbs-1",
        };
        await SeedAsync<CarbIntakeEntity>([held, pump], (db, row) => db.CarbIntakes.Add(row));
        await using (var link = Fixture.CreateDbContext(Fixture.TenantId))
            await DuplicateGroups.LinkAsync(link, RecordType.CarbIntake, pump.Id, held.Id);

        var history = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0));
        var served = history.Where(t => t.Carbs is not null).Should().ContainSingle().Subject;
        served.Id.Should().NotBe(held.Id.ToString(), "a loop never reads a held food log, so the group is never served under its id");
        served.Carbs.Should().Be(42);

        var cursor = await LastStampAsync(db => db.CarbIntakes.IgnoreQueryFilters().Select(c => c.SysUpdatedAt));
        await InScopeAsync(async s =>
        {
            await s.GetRequiredService<ICarbIntakeRepository>().DeleteAsync(held.Id, WriteOrigin.Live);
            return true;
        });

        var after = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(cursor));
        after.Should().NotContain(t => t.Id == held.Id.ToString(),
            "no client was sent the held row, and a loop can match a carbs record it never had to its own by time");
        after.Where(t => t.Carbs is not null && t.IsValid != false && t.Id != served.Id).Should().BeEmpty(
            "the client goes on holding the pump's carbs once, under the id it was first sent");
    }

    [Fact]
    public async Task A_served_food_logs_delete_reaches_history()
    {
        var live = new CarbIntakeEntity
        {
            Timestamp = At,
            Carbs = 40,
            DataSource = DataSources.GoogleHealthConnector,
            SyncIdentifier = FoodLogCarbs.Live(Guid.CreateVersion7()),
        };
        await SeedAsync<CarbIntakeEntity>([live], (db, row) => db.CarbIntakes.Add(row));
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().Contain(t => t.Id == live.Id.ToString());

        var cursor = await LastStampAsync(db => db.CarbIntakes.IgnoreQueryFilters().Select(c => c.SysUpdatedAt));
        await InScopeAsync(async s =>
        {
            await s.GetRequiredService<ICarbIntakeRepository>().DeleteAsync(live.Id, WriteOrigin.Live);
            return true;
        });

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(cursor)))
            .Should().Contain(t => t.Id == live.Id.ToString() && t.IsValid == false, "a loop that read it must drop it");
    }

    private static SensorGlucoseRepository Readings(IServiceProvider services, RecordedWrites writes)
    {
        IRecordChangePublisher changes = writes.Changes;
        IDataEventSink<Entry> entries = writes.Entries;
        return ActivatorUtilities.CreateInstance<SensorGlucoseRepository>(services, changes, entries);
    }

    private static BolusRepository Boluses(IServiceProvider services, RecordedWrites writes)
    {
        IRecordChangePublisher changes = writes.Changes;
        return ActivatorUtilities.CreateInstance<BolusRepository>(services, changes);
    }

    [Fact]
    public async Task A_relay_first_span_group_keeps_its_id_when_the_repick_moves_it_to_the_device_span()
    {
        var (relay, device) = await SeedSpansAsync();
        var servedId = relay.Id.ToString();
        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(servedId);

        await InScopeAsync(async s =>
        {
            var reconciler = s.GetRequiredService<IDuplicateReconciler>();
            for (var slice = await reconciler.RepickRelayPrimariesAsync(null);
                 slice.Next is { } next;
                 slice = await reconciler.RepickRelayPrimariesAsync(next)) { }
            return true;
        });

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(device.Id);
        await AssertSpanGroupServedAsync(servedId, relay.Id, device.Id, DeviceTarget);
    }

    [Fact]
    public async Task A_relay_first_span_group_keeps_its_id_when_the_linker_moves_it_to_the_device_span()
    {
        await InScopeAsync(s => s.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            Span(DataSources.GlookoConnector, "glooko-target-1", RelayTarget), WriteOrigin.Live));
        await InScopeAsync(s => s.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            Span(DataSources.DexcomConnector, "pump-target-1", DeviceTarget), WriteOrigin.Live));

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var ids = await db.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!, s => s.Id);
            (await db.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(ids["pump-target-1"]);
            await AssertSpanGroupServedAsync(
                ids["glooko-target-1"].ToString(), ids["glooko-target-1"], ids["pump-target-1"], DeviceTarget);
        }
    }

    /// <summary>
    /// An override the Nightscout connector pulled as a treatment and the same override a loop's device
    /// status reported form one group, which the device status's span leads once the repick has run. The
    /// override table serves only spans written from a treatment, so the group is shown through the
    /// pulled span, under the id it was first served under, and a by-id read and an edit naming that id
    /// reach the pulled span.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mixed_origin_override_group_led_by_the_device_status_is_still_served_from_its_treatment(bool relayFirst)
    {
        var (pulled, reported) = await SeedOverridesAsync(relayFirst);
        await RepickAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(reported.Id);
        var servedId = (relayFirst ? pulled : reported).Id.ToString();

        (await ServedSpansAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(
            t => t.Id == servedId && t.EventType == TreatmentTypes.TemporaryOverride && t.TargetTop == RelayTarget,
            "the override table shows the group through the span it serves");
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().ContainSingle().Which.Id.Should().Be(servedId);
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(servedId)))!
            .TargetTop.Should().Be(RelayTarget, "a by-id read naming the group's id reaches the span the group is shown as");

        await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().UpdateTreatmentAsync(servedId, new Treatment
        {
            EventType = TreatmentTypes.TemporaryOverride,
            Mills = AtMills,
            Duration = 60,
            TargetTop = 130,
            TargetBottom = 130,
        }));

        (await ServedSpansAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(
            t => t.Id == servedId && t.TargetTop == 130, "the edit is written onto the span the group is shown as");
        await using var verify = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = (await verify.StateSpans.AsNoTracking().SingleAsync(s => s.Id == reported.Id)).MetadataJson;
        JsonNode.DeepEquals(JsonNode.Parse(stored!), JsonNode.Parse(reported.MetadataJson!))
            .Should().BeTrue("the device status's span is not the treatment edited");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_mixed_origin_override_group_sends_history_the_delete_of_the_id_it_was_served_under(bool relayFirst)
    {
        var (pulled, reported) = await SeedOverridesAsync(relayFirst);
        await RepickAsync();
        var servedId = (relayFirst ? pulled : reported).Id.ToString();

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(servedId))).Should().BeTrue();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.StateSpans.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.Id == pulled.Id || s.Id == reported.Id).Select(s => s.DeletedAt).ToListAsync())
                .Should().HaveCount(2).And.OnlyContain(d => d != null, "the delete takes the whole group");
        (await ServedSpansAsync()).Should().BeEmpty();
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().ContainSingle().Which.Should().Match<Treatment>(
                t => t.Id == servedId && t.IsValid == false, "the client is sent the delete of the id it holds");
    }

    [Fact]
    public async Task A_span_deleted_alone_while_another_of_its_group_stays_live_is_not_sent_as_the_groups_delete()
    {
        var (relay, device) = await SeedSpansAsync();
        var servedId = relay.Id.ToString();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.AuditedSoftDeleteAsync(
                db.StateSpans.Where(s => s.Source == DataSources.DexcomConnector), auditContext: null, "test"))
                .Should().Be(1);
        }

        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(servedId, "the group is still served");
        var history = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0));
        history.Should().ContainSingle(t => t.Id == servedId).Which.IsValid.Should().NotBe(false,
            "a delete under the group's id would take a live group from the client");
        history.Should().ContainSingle(t => t.IsValid == false).Which.Id.Should().Be(device.Id.ToString());
    }

    [Fact]
    public async Task The_last_delete_of_a_temporary_target_names_the_id_it_had_after_its_first_copy_was_deleted()
    {
        var (relay, device) = await SeedSpansAsync();
        await DeleteSpanAloneAsync(relay);
        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(device.Id.ToString());

        await DeleteSpanAloneAsync(device);

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().Contain(t => t.Id == device.Id.ToString() && t.IsValid == false,
                "a client that holds the target under this id must be told that it ended");
    }

    private async Task DeleteSpanAloneAsync(StateSpanEntity span)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.AuditedSoftDeleteAsync(db.StateSpans.Where(s => s.Id == span.Id), auditContext: null, "test")).Should().Be(1);
    }

    /// <summary>
    /// A device status's override leads a group of two copies the Nightscout connector pulled, which a
    /// second sync wrote under another id. The override table serves not the device status's span but
    /// both copies: the group is shown once, from the copy stored first, under the id the group was
    /// first served under, whichever copy that is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_group_led_by_a_device_status_with_two_pulled_copies_is_served_once_from_the_copy_stored_first(
        bool lowerTargetFirst)
    {
        var (reported, first, _) = await SeedThreeSpanGroupAsync(lowerTargetFirst);
        await using (var edit = Fixture.CreateDbContext(Fixture.TenantId))
            await edit.StateSpans.Where(s => s.Id == first.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAt, DateTime.UtcNow));

        var servedId = reported.Id.ToString();
        var firstTarget = lowerTargetFirst ? RelayTarget : 115;
        (await ServedSpansAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(
            t => t.Id == servedId && t.TargetTop == firstTarget, "the copy stored first stands for the group");
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Id == servedId && t.TargetTop == firstTarget);
    }

    /// <summary>
    /// A client that read a group's id re-sends the override under it, as the wire form, with changed
    /// values: the group is not given a second span, and the span it is shown as carries the values.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_v1_post_of_a_mixed_origin_override_groups_id_replaces_the_span_it_is_shown_as(bool relayFirst)
    {
        var (pulled, reported) = await SeedOverridesAsync(relayFirst);
        await RepickAsync();
        var servedId = (relayFirst ? pulled : reported).Id;

        var response = await CreateAuthenticatedClient().PostAsJsonAsync("/api/v1/treatments", new
        {
            _id = MongoObjectId.FromGuid(servedId),
            eventType = TreatmentTypes.TemporaryOverride,
            created_at = At.ToString("o"),
            duration = 60,
            targetTop = 140,
            targetBottom = 140,
        });

        response.EnsureSuccessStatusCode();
        (await ServedSpansAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(
            t => t.Id == servedId.ToString() && t.TargetTop == 140, "the shown span carries the new values");
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.AsNoTracking().CountAsync()).Should().Be(2, "no span was added");
    }

    /// <summary>
    /// A Note written beside a pulled copy of an override group that the table does not show is served
    /// as part of the group, so a delete naming the Note deletes the group and the Note.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_by_the_note_beside_an_unshown_pulled_copy_deletes_the_group(bool lowerTargetFirst)
    {
        var (reported, shown, unshown) = await SeedThreeSpanGroupAsync(lowerTargetFirst);
        var note = await CreateNoteBesideAsync(unshown.LegacyId!);

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(note.ToString()))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.StateSpans.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.DeletedAt);
        stored[unshown.Id].Should().NotBeNull("the span stored under the Note's treatment id is deleted with it");
        stored[shown.Id].Should().NotBeNull("a delete takes the whole group, as one by the group's id does");
        stored[reported.Id].Should().NotBeNull("a delete takes the whole group, as one by the group's id does");
        (await InScopeAsync(s => s.GetRequiredService<INoteRepository>().GetByIdAsync(note))).Should().BeNull();
    }

    /// <summary>
    /// A Note under the legacy id of the device status's span, which the table does not serve, is not
    /// served as part of the group: a read of it returns the Note and a delete takes only the Note.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_note_beside_the_device_status_span_of_an_override_group_stays_a_note(bool lowerTargetFirst)
    {
        var (reported, _, _) = await SeedThreeSpanGroupAsync(lowerTargetFirst);
        var note = await CreateNoteBesideAsync(reported.LegacyId!);

        var read = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(note.ToString()));
        read.Should().NotBeNull();
        read!.Id.Should().Be(note.ToString());
        read.Notes.Should().Be("beside");

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(note.ToString()))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.IgnoreQueryFilters().AsNoTracking().Select(s => s.DeletedAt).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(d => d == null, "the delete took only the Note");
        (await InScopeAsync(s => s.GetRequiredService<INoteRepository>().GetByIdAsync(note))).Should().BeNull();
        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(reported.Id.ToString());
    }

    private Task<Guid> CreateNoteBesideAsync(string legacyId, string? dataSource = DataSources.NightscoutConnector) => InScopeAsync(async s => (await s.GetRequiredService<INoteRepository>().CreateAsync(
        new Note
        {
            LegacyId = legacyId,
            EventType = TreatmentTypes.TemporaryOverride,
            Text = "beside",
            Timestamp = At,
            DataSource = dataSource,
        },
        WriteOrigin.Live)).Id);

    /// <summary>
    /// The Note a treatment wrote beside a copy of an override group that the table does not show is
    /// served as part of the group, so whichever id the client names the group by, deleting the group
    /// deletes the Note, which would otherwise be served as a Note treatment of its own.
    /// </summary>
    [Theory]
    [InlineData("the Note's id")]
    [InlineData("the copy's legacy id")]
    [InlineData("the group's served id")]
    [InlineData("the copy's Guid")]
    [InlineData("the copy's ObjectId form")]
    [InlineData("the group's served id, for a Note with no data source")]
    public async Task Deleting_a_span_group_by_any_id_deletes_the_note_beside_an_unshown_copy(string named)
    {
        var (reported, shown, unshown) = await SeedThreeSpanGroupAsync(lowerTargetFirst: true);
        var servedId = (await ServedSpansAsync()).Should().ContainSingle().Subject.Id!;
        var note = await CreateNoteBesideAsync(
            unshown.LegacyId!, named.EndsWith("no data source") ? null : DataSources.NightscoutConnector);
        var id = named switch
        {
            "the Note's id" => note.ToString(),
            "the copy's legacy id" => unshown.LegacyId!,
            "the group's served id" or "the group's served id, for a Note with no data source" => servedId,
            "the copy's Guid" => unshown.Id.ToString(),
            _ => MongoObjectId.FromGuid(unshown.Id),
        };

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(id))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == reported.Id || s.Id == shown.Id || s.Id == unshown.Id).Select(s => s.DeletedAt).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(d => d != null);
        (await InScopeAsync(s => s.GetRequiredService<INoteRepository>().GetByIdAsync(note))).Should().BeNull();
        (await ServedSpansAsync()).Should().BeEmpty("no Note is served as a treatment of its own");
    }

    /// <summary>
    /// Only Notes go with a deleted span: a carb intake under another member's legacy id may belong to a
    /// treatment that wrote it beside its own span, and is not the span's to take.
    /// </summary>
    [Fact]
    public async Task Deleting_a_span_group_leaves_a_carb_intake_under_another_members_legacy_id()
    {
        var (reported, _, unshown) = await SeedThreeSpanGroupAsync(lowerTargetFirst: true);
        var carbs = await InScopeAsync(async s => (await s.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { LegacyId = reported.LegacyId, Timestamp = At, Carbs = 12, DataSource = reported.Source },
            WriteOrigin.Live)).Id);

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(unshown.Id.ToString())))
            .Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.CarbIntakes.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == carbs)).DeletedAt
            .Should().BeNull();
    }

    /// <summary>
    /// A device status's override leading two pulled copies, stored in the order given: the first is
    /// the copy the group is shown through, the second is not shown.
    /// </summary>
    private async Task<(StateSpanEntity Reported, StateSpanEntity Shown, StateSpanEntity Unshown)> SeedThreeSpanGroupAsync(
        bool lowerTargetFirst)
    {
        var reported = ReportedOverride("5f00000000000000000000c1");
        var low = PulledOverride("5f00000000000000000000c2", RelayTarget);
        var high = PulledOverride("5f00000000000000000000c3", 115);
        var (first, second) = lowerTargetFirst ? (low, high) : (high, low);
        await SeedAsync<StateSpanEntity>([reported, first, second], (db, row) => db.StateSpans.Add(row));
        await using (var link = Fixture.CreateDbContext(Fixture.TenantId))
            await DuplicateGroups.LinkAsync(link, RecordType.StateSpan, reported.Id, first.Id, second.Id);
        return (reported, first, second);
    }

    private Task RepickAsync() => InScopeAsync(async s =>
    {
        var reconciler = s.GetRequiredService<IDuplicateReconciler>();
        for (var slice = await reconciler.RepickRelayPrimariesAsync(null);
             slice.Next is { } next;
             slice = await reconciler.RepickRelayPrimariesAsync(next)) { }
        return true;
    });

    private const double RelayTarget = 110;
    private const double DeviceTarget = 120;

    private async Task AssertSpanGroupServedAsync(string servedId, Guid relayId, Guid deviceId, double primaryTarget)
    {
        (await ServedSpansAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(
            t => t.Id == servedId && t.TargetTop == primaryTarget, "a client holds the group under the id it was first served");
        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsModifiedSinceAsync(0)))
            .Should().ContainSingle().Which.Id.Should().Be(servedId);

        var read = await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(servedId));
        read!.TargetTop.Should().Be(primaryTarget, "a by-id read naming the group's id reaches its primary");

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().DeleteTreatmentAsync(servedId))).Should().BeTrue();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == relayId || s.Id == deviceId).Select(s => s.DeletedAt).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(d => d != null);
    }

    /// <summary>
    /// A span treatment is announced as a dose is: a copy reads hide sends nothing, since a span is never
    /// filled, and one that takes the group over updates the document clients hold.
    /// </summary>
    [Theory]
    [InlineData(DataSources.MyLifeConnector, DataSources.AndroidAps, false)]
    [InlineData(DataSources.TidepoolConnector, DataSources.AndroidAps, true)]
    public async Task A_second_copy_of_a_temporary_target_is_announced_as_reads_serve_it(
        string firstSource, string secondSource, bool takesOver)
    {
        var first = await AnnouncedAsync(TemporaryTarget("5f00000000000000000000e1", firstSource));
        var second = await AnnouncedAsync(TemporaryTarget("5f00000000000000000000e2", secondSource));

        var served = (await ServedSpansAsync()).Should().ContainSingle().Subject;
        first.Created.Should().ContainSingle().Which.Id.Should().Be(served.Id);
        first.Updated.Should().BeEmpty();
        second.Created.Should().BeEmpty();
        second.Updated.Where(t => t.Id == served.Id).Should().HaveCount(takesOver ? 1 : 0);
        second.Updated.Should().HaveCount(takesOver ? 1 : 0);
    }

    /// <summary>The second source's upload is stored, linked and sent after the first read what it sends.</summary>
    [Theory]
    [InlineData(DataSources.MyLifeConnector, DataSources.AndroidAps)]
    [InlineData(DataSources.TidepoolConnector, DataSources.AndroidAps)]
    public async Task Two_overlapping_temporary_targets_leave_a_client_with_the_one_reads_serve(string firstSource, string secondSource)
    {
        var client = new ClientDocuments();
        var other = new ClientDocuments
        {
            BeforeTheFirstSend = () => UploadToAsync(client, TemporaryTarget("5f00000000000000000000f2", secondSource)),
            Documents = client.Documents,
        };

        await UploadToAsync(other, TemporaryTarget("5f00000000000000000000f1", firstSource));

        var served = (await ServedSpansAsync()).Should().ContainSingle().Subject;
        var held = client.Documents.Should().ContainSingle().Subject;
        held.Id.Should().Be(served.Id);
        held.DataSource.Should().Be(served.DataSource);
    }

    /// <summary>The group is served under the id of the target stored first, until that one goes.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_temporary_target_that_a_deleted_one_hid_is_announced(bool firstGoes, bool takenBack)
    {
        const string first = "5f00000000000000000000f1";
        const string second = "5f00000000000000000000f2";
        var held = (await AnnouncedAsync(TemporaryTarget(first, DataSources.MyLifeConnector))).Created.Single();
        await AnnouncedAsync(TemporaryTarget(second, DataSources.AndroidAps));
        var (key, source) = firstGoes ? (first, DataSources.MyLifeConnector) : (second, DataSources.AndroidAps);

        var told = await AnnouncedAsync(service =>
        {
            if (!takenBack)
                return service.DeleteFromSourceAsync(source, new HashSet<string> { key });
            var invalid = TemporaryTarget(key, source);
            invalid.IsValid = false;
            return service.CreateTreatmentsAsync([invalid]);
        });

        var served = (await ServedSpansAsync()).Should().ContainSingle().Subject;
        told.Removed.Select(t => t.Id).Should().Equal(firstGoes ? [held.Id] : []);
        told.Created.Select(t => t.Id).Should().Equal(firstGoes ? [served.Id] : []);
        told.Updated.Should().BeEmpty();
    }

    /// <summary>The drop runs in a scope the clamp does not reach, and is announced as the clamped writer reads it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(48)]
    public async Task A_clamped_writers_meal_sent_again_without_its_carbs_is_announced_as_it_reads(int hoursAgo)
    {
        Treatment Sent(string eventType, double? carbs) => new()
        {
            Id = "5f00000000000000000000f3", EventType = eventType, Insulin = carbs is null ? 2.35 : null, Carbs = carbs,
            Mills = DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToUnixTimeMilliseconds() / 60_000 * 60_000, DataSource = DataSources.AndroidAps,
        };
        var carbs = (await AnnouncedAsync(Sent("Carb Correction", 24))).Created.Single();

        var told = await AnnouncedAsync(Sent("Correction Bolus", null), clamped: true);

        told.Created.Should().ContainSingle().Which.Insulin.Should().Be(2.35);
        told.Updated.Should().BeEmpty();
        told.Removed.Select(t => t.Id).Should().Equal(hoursAgo < 24 ? [carbs.Id] : []);
    }

    /// <summary>The device's record is shown under the id of the relay's, which arrived first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deleted_temp_basal_with_a_copy_leaves_a_client_under_the_id_lists_serve(bool byItsOwnId)
    {
        var client = new ClientDocuments();
        await UploadToAsync(client, OldDose(RelayLegacyId, "Temp Basal", DataSources.TidepoolConnector));
        await UploadToAsync(client, OldDose(DeviceLegacyId, "Temp Basal", DataSources.MyLifeConnector));
        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(RelayLegacyId);
        client.Documents.Select(t => t.Id).Should().Equal(RelayLegacyId);
        var id = byItsOwnId ? DeviceLegacyId : RelayLegacyId;

        (await InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(id)))!.Id
            .Should().Be(RelayLegacyId);
        await InScopeAsync(s => ActivatorUtilities.CreateInstance<TreatmentService>(s, (IDataEventSink<Treatment>)client).DeleteTreatmentAsync(id));

        client.Documents.Should().BeEmpty();
        client.Deleted.Should().Equal(RelayLegacyId, DeviceLegacyId);
        (await ServedSpansAsync()).Should().BeEmpty();
    }

    /// <summary>The other source still reports the dose, so clients go on holding it once.</summary>
    [Theory]
    [InlineData(DeviceLegacyId, RelayLegacyId)]
    [InlineData(RelayLegacyId, DeviceLegacyId)]
    public async Task A_temp_basal_one_source_takes_back_stays_with_a_client_once(string takenBack, string left)
    {
        var client = new ClientDocuments();
        await UploadToAsync(client, OldDose(RelayLegacyId, "Temp Basal", DataSources.TidepoolConnector));
        await UploadToAsync(client, OldDose(DeviceLegacyId, "Temp Basal", DataSources.MyLifeConnector));
        var invalid = OldDose(takenBack, "Temp Basal", DataSources.MyLifeConnector);
        invalid.IsValid = false;

        await UploadToAsync(client, invalid);

        client.Deleted.Should().Equal(takenBack);
        client.Documents.Select(t => t.Id).Should().Equal(left);
        (await ServedSpansAsync()).Should().ContainSingle().Which.Id.Should().Be(left);
    }

    /// <summary>The clamp hides the group the meal's bolus is a copy in, and every row the meal wrote.</summary>
    [Fact]
    public async Task A_clamped_writers_old_meal_with_a_hidden_bolus_is_announced_as_its_carbs()
    {
        Treatment Dose(string id, string eventType, string source, double? carbs) => new()
        {
            Id = id,
            EventType = eventType,
            Mills = AtMills,
            Insulin = 2.35,
            Carbs = carbs,
            DataSource = source,
        };
        await AnnouncedAsync(Dose("5f00000000000000000000e3", "Correction Bolus", DataSources.MyLifeConnector, null));

        var told = await AnnouncedAsync(
            Dose("5f00000000000000000000e4", "Meal Bolus", DataSources.AndroidAps, 24), clamped: true);

        var carbs = (await ServedSpansAsync()).Should().ContainSingle(t => t.Carbs != null).Subject;
        told.Updated.Should().BeEmpty();
        var created = told.Created.Should().ContainSingle().Subject;
        created.Id.Should().Be(carbs.Id);
        created.Carbs.Should().Be(24);
        created.Insulin.Should().BeNull();
    }

    /// <summary>Clients hold the older dose, whichever of the two reads show; the clamped writer cannot see it.</summary>
    [Theory]
    [InlineData(DataSources.TidepoolConnector, DataSources.MyLifeConnector, "Correction Bolus")]
    [InlineData(DataSources.MyLifeConnector, DataSources.AndroidAps, "Correction Bolus")]
    [InlineData(DataSources.TidepoolConnector, DataSources.MyLifeConnector, "Temp Basal")]
    public async Task A_clamped_writers_copy_of_a_dose_it_cannot_see_is_not_announced(
        string firstSource, string secondSource, string eventType)
    {
        await AnnouncedAsync(OldDose("5f00000000000000000000e5", eventType, firstSource));

        var told = await AnnouncedAsync(OldDose("5f00000000000000000000e6", eventType, secondSource), clamped: true);

        told.Created.Should().BeEmpty();
        told.Updated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_clamped_writers_meal_whose_bolus_takes_an_unseen_dose_over_is_announced_as_its_carbs()
    {
        await AnnouncedAsync(OldDose("5f00000000000000000000e7", "Correction Bolus", DataSources.TidepoolConnector));

        var told = await AnnouncedAsync(
            OldDose("5f00000000000000000000e8", "Meal Bolus", DataSources.MyLifeConnector), clamped: true);

        told.Updated.Should().BeEmpty();
        var created = told.Created.Should().ContainSingle().Subject;
        created.Carbs.Should().Be(24);
        created.Insulin.Should().BeNull();
    }

    [Fact]
    public async Task A_clamped_writers_old_dose_with_no_copy_is_announced()
    {
        var told = await AnnouncedAsync(
            OldDose("5f00000000000000000000e9", "Correction Bolus", DataSources.MyLifeConnector), clamped: true);

        told.Created.Should().ContainSingle().Which.Insulin.Should().Be(2.35);
    }

    /// <summary>Reads never serve the log, so no client holds the carbs yet, also where the clamp hides the log.</summary>
    [Theory]
    [InlineData("Carb Correction", 1)]
    [InlineData("Meal Bolus", 1)]
    [InlineData("Carb Correction", 48)]
    [InlineData("Meal Bolus", 48)]
    public async Task A_clamped_writers_carbs_beside_a_held_food_log_are_announced(string eventType, int hoursAgo)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToUnixTimeMilliseconds());
        await InScopeAsync(s => s.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake
            {
                Timestamp = at.UtcDateTime,
                Carbs = 24,
                DataSource = DataSources.GoogleHealthConnector,
                SyncIdentifier = FoodLogCarbs.Held(Guid.CreateVersion7()),
            },
            WriteOrigin.Live));

        var upload = new Treatment
        {
            Id = "5f00000000000000000000ea",
            EventType = eventType,
            Mills = at.ToUnixTimeMilliseconds(),
            Insulin = eventType == "Meal Bolus" ? 2.35 : null,
            Carbs = 24,
            DataSource = DataSources.MyLifeConnector,
        };
        var told = await AnnouncedAsync(upload, clamped: true);

        told.Updated.Should().BeEmpty();
        var created = told.Created.Should().ContainSingle().Subject;
        created.Carbs.Should().Be(24);
        created.Insulin.Should().Be(eventType == "Meal Bolus" ? 2.35 : null);
    }

    private static Treatment OldDose(string id, string eventType, string source) => new()
    {
        Id = id,
        EventType = eventType,
        Mills = AtMills,
        Insulin = eventType == "Temp Basal" ? null : 2.35,
        Carbs = eventType == "Meal Bolus" ? 24 : null,
        Absolute = eventType == "Temp Basal" ? 1.2 : null,
        Duration = eventType == "Temp Basal" ? 30 : null,
        DataSource = source,
    };

    private static Treatment TemporaryTarget(string id, string source) => new()
    {
        Id = id,
        EventType = "Temporary Target",
        Mills = AtMills,
        Duration = 60,
        TargetTop = 110,
        TargetBottom = 110,
        DataSource = source,
    };

    private Task<ServedChanges> AnnouncedAsync(Treatment upload, bool clamped = false) =>
        AnnouncedAsync(service => service.CreateTreatmentsAsync([upload]), clamped);

    private Task<ServedChanges> AnnouncedAsync(Func<TreatmentService, Task> write, bool clamped = false) => InScopeAsync(async s =>
    {
        if (clamped)
            s.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        var told = new ServedChanges();
        await write(ActivatorUtilities.CreateInstance<TreatmentService>(s, (IDataEventSink<Treatment>)told));
        return told;
    });

    private Task UploadToAsync(IDataEventSink<Treatment> sink, Treatment upload) => InScopeAsync(s =>
        ActivatorUtilities.CreateInstance<TreatmentService>(s, sink).CreateTreatmentsAsync([upload]));

    /// <summary>A v1 client: it appends each created document, and drops an update of one it does not hold.</summary>
    private sealed class ClientDocuments : IDataEventSink<Treatment>
    {
        public List<Treatment> Documents { get; init; } = [];

        public List<string> Deleted { get; } = [];

        public Func<Task>? BeforeTheFirstSend { get; set; }

        public async Task OnServedChangedAsync(
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed,
            CancellationToken ct = default)
        {
            if (BeforeTheFirstSend is { } act)
            {
                BeforeTheFirstSend = null;
                await act();
            }

            Deleted.AddRange(removed.Select(treatment => treatment.Id!));
            Documents.RemoveAll(held => removed.Any(treatment => treatment.Id == held.Id));
            Documents.AddRange(created);
            foreach (var update in updated)
            {
                if (Documents.FindIndex(held => held.Id == update.Id) is >= 0 and var at)
                    Documents[at] = update;
            }
        }
    }

    /// <summary>What a client is told a write changed.</summary>
    private sealed class ServedChanges : IDataEventSink<Treatment>
    {
        public List<Treatment> Created { get; } = [];
        public List<Treatment> Updated { get; } = [];
        public List<Treatment> Removed { get; } = [];

        public Task OnServedChangedAsync(
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed,
            CancellationToken ct = default)
        {
            Created.AddRange(created);
            Updated.AddRange(updated);
            Removed.AddRange(removed);
            return Task.CompletedTask;
        }
    }

    private Task<IReadOnlyList<Treatment>> ServedSpansAsync() =>
        InScopeAsync(s => s.GetRequiredService<ITreatmentService>().GetTreatmentsByRangeAsync(AtMills - 60_000, AtMills + 60_000));

    private static StateSpan Span(string source, string originalId, double target) => new()
    {
        Category = StateSpanCategory.TemporaryTarget,
        State = nameof(TemporaryTargetState.Active),
        StartTimestamp = At,
        EndTimestamp = At.AddHours(1),
        Source = source,
        OriginalId = originalId,
        Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.UtcOffsetKey] = 0,
            ["targetTop"] = target,
            ["targetBottom"] = target,
        },
    };

    private async Task<(StateSpanEntity Relay, StateSpanEntity Device)> SeedSpansAsync()
    {
        StateSpanEntity Entity(string source, string legacyId, double target, DateTime arrived) => new()
        {
            Category = nameof(StateSpanCategory.TemporaryTarget),
            State = nameof(TemporaryTargetState.Active),
            StartTimestamp = At,
            EndTimestamp = At.AddHours(1),
            Source = source,
            LegacyId = legacyId,
            MetadataJson = $$"""{"{{StateSpanMetadataExtensions.UtcOffsetKey}}":0,"targetTop":{{target}},"targetBottom":{{target}}}""",
            CreatedAt = arrived,
            UpdatedAt = arrived,
        };

        var relay = Entity(DataSources.GlookoConnector, "glooko-target-1", RelayTarget, At);
        var device = Entity(DataSources.DexcomConnector, "pump-target-1", DeviceTarget, At.AddSeconds(30));
        await SeedAsync<StateSpanEntity>([relay, device], (db, row) => db.StateSpans.Add(row));
        await using var link = Fixture.CreateDbContext(Fixture.TenantId);
        await DuplicateGroups.LinkAsync(link, RecordType.StateSpan, relay.Id, device.Id);
        return (relay, device);
    }

    /// <summary>
    /// An override span the Nightscout connector pulled as a treatment and one a loop's device status
    /// reported, linked as one group led by the first to arrive, as the linker led a group before a
    /// device's own record outranked a relay's copy.
    /// </summary>
    private async Task<(StateSpanEntity Pulled, StateSpanEntity Reported)> SeedOverridesAsync(bool relayFirst)
    {
        var pulled = PulledOverride("5f00000000000000000000b1", RelayTarget);
        var reported = ReportedOverride("5f00000000000000000000b2");
        var (first, second) = relayFirst ? (pulled, reported) : (reported, pulled);
        first.CreatedAt = first.UpdatedAt = At;
        second.CreatedAt = second.UpdatedAt = At.AddSeconds(30);
        await SeedAsync<StateSpanEntity>([first, second], (db, row) => db.StateSpans.Add(row));
        await using (var link = Fixture.CreateDbContext(Fixture.TenantId))
            await DuplicateGroups.LinkAsync(link, RecordType.StateSpan, first.Id, second.Id);
        return (pulled, reported);
    }

    private static StateSpanEntity PulledOverride(string legacyId, double target) =>
        OverrideSpan(DataSources.NightscoutConnector, legacyId, StateSpanMetadataExtensions.TreatmentsCollection, target);

    private static StateSpanEntity ReportedOverride(string legacyId) =>
        OverrideSpan("loop://iphone", legacyId, StateSpanMetadataExtensions.DeviceStatusCollection, DeviceTarget);

    private static StateSpanEntity OverrideSpan(string source, string legacyId, string collection, double target) => new()
    {
        Category = nameof(StateSpanCategory.Override),
        State = nameof(OverrideState.Custom),
        StartTimestamp = At,
        EndTimestamp = At.AddHours(1),
        Source = source,
        LegacyId = legacyId,
        MetadataJson = $$"""{"{{StateSpanMetadataExtensions.CollectionKey}}":"{{collection}}","targetTop":{{target}},"targetBottom":{{target}}}""",
    };

    private async Task<long> LastStampAsync(
        Func<Nocturne.Infrastructure.Data.NocturneDbContext, IQueryable<DateTime>> stamps)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return new DateTimeOffset(DateTime.SpecifyKind(await stamps(db).MaxAsync(), DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    }

    private async Task<(SensorGlucoseEntity Relay, SensorGlucoseEntity Device)> SeedReadingsAsync(bool relayFirst)
    {
        var relay = new SensorGlucoseEntity
        {
            Timestamp = At,
            Mgdl = 118,
            Direction = "Flat",
            DataSource = DataSources.GlookoConnector,
            LegacyId = RelayLegacyId,
        };
        var device = new SensorGlucoseEntity
        {
            Timestamp = At.AddSeconds(20),
            Mgdl = 121,
            DataSource = DataSources.DexcomConnector,
            LegacyId = DeviceLegacyId,
        };
        await SeedAsync<SensorGlucoseEntity>(relayFirst ? [relay, device] : [device, relay], (db, row) => db.SensorGlucose.Add(row));
        await using var link = Fixture.CreateDbContext(Fixture.TenantId);
        await DuplicateGroups.LinkAsync(link, RecordType.SensorGlucose, device.Id, relay.Id);
        return (relay, device);
    }

    private async Task<(BolusEntity Relay, BolusEntity Device)> SeedBolusesAsync(bool relayFirst)
    {
        var relay = new BolusEntity
        {
            Timestamp = At,
            Insulin = 2.5,
            InsulinType = "Novorapid",
            DataSource = DataSources.GlookoConnector,
            LegacyId = "glooko-bolus-1",
        };
        var device = new BolusEntity
        {
            Timestamp = At.AddSeconds(30),
            Insulin = 2.45,
            DataSource = DataSources.DexcomConnector,
            LegacyId = "pump-bolus-1",
        };
        await SeedAsync<BolusEntity>(relayFirst ? [relay, device] : [device, relay], (db, row) => db.Boluses.Add(row));
        await using var link = Fixture.CreateDbContext(Fixture.TenantId);
        await DuplicateGroups.LinkAsync(link, RecordType.Bolus, device.Id, relay.Id);
        return (relay, device);
    }

    /// <summary>Saves each row on its own, in order, so each arrives after the one before it.</summary>
    private async Task SeedAsync<T>(IReadOnlyList<T> rows, Action<Nocturne.Infrastructure.Data.NocturneDbContext, T> add)
        where T : class, Nocturne.Infrastructure.Data.Entities.IIdentified
    {
        foreach (var row in rows)
        {
            row.Id = Guid.CreateVersion7();
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            add(db, row);
            await db.SaveChangesAsync();
        }
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        return await action(scope.ServiceProvider);
    }
}
