using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Castle.DynamicProxy;
using Npgsql;
using Nocturne.API.Helpers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A treatment batch against real PostgreSQL: a treatment the store refuses for its data is
/// answered and skipped, one that fails for the store's state stops the batch with what came
/// before it committed.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TreatmentBatchFailureIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task A_treatment_the_store_refuses_is_echoed_with_an_error_and_the_rest_are_stored()
    {
        var longNote = new string('n', 5000);
        var batch = new object[]
        {
            new { eventType = "Note", notes = "first", created_at = "2026-09-30T01:00:00.000Z" },
            new { _id = new string('x', 300), eventType = "Note", notes = "second", created_at = "2026-09-30T01:05:00.000Z" },
            new { eventType = "Note", notes = longNote, created_at = "2026-09-30T01:10:00.000Z" },
        };

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", batch);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var echoed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        echoed.Should().HaveCount(3);
        echoed[1].GetProperty("notes").GetString().Should().Be("second");
        echoed[1].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeTrue();
        echoed[0].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeFalse();
        echoed[2].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeFalse();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.Set<NoteEntity>().Select(n => n.Text).ToListAsync();
        stored.Should().BeEquivalentTo(["first", longNote]);

        var rows = await RejectedUploadsAsync();
        rows.Should().ContainSingle();
        rows[0].GetProperty("recordType").GetString().Should().Be("treatment");
        rows[0].GetProperty("occurrences").GetInt32().Should().Be(1);
        rows[0].GetProperty("reason").GetString().Should().StartWith("A text value is longer than Nocturne can store");
        JsonDocument.Parse(rows[0].GetProperty("payload").GetString()!).RootElement
            .GetProperty("notes").GetString().Should().Be("second");

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", batch)).StatusCode.Should().Be(HttpStatusCode.OK);
        var resent = await RejectedUploadsAsync();
        resent.Should().ContainSingle().Which.GetProperty("occurrences").GetInt32().Should().Be(2);

        var clear = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/rejected-uploads/clear", new { ids = new[] { resent[0].GetProperty("id").GetGuid() } });
        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RejectedUploadsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_treatment_with_text_jsonb_cannot_hold_is_still_kept()
    {
        const string body = """
            [{"_id":"a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-a-very-long-id-that-cannot-be-stored-xx","eventType":"Note","notes":"lone \ud800 and nul \u0000","created_at":"2026-09-30T01:00:00.000Z"}]
            """;

        var response = await AuthenticatedClient.PostAsync(
            "/api/v1/treatments", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var kept = (await RejectedUploadsAsync()).Should().ContainSingle().Subject;
        JsonDocument.Parse(kept.GetProperty("payload").GetString()!).RootElement
            .GetProperty("notes").GetString().Should().Be("lone \uFFFD and nul \uFFFD");
    }

    [Fact]
    public async Task A_span_the_store_refuses_rejects_only_its_treatment_and_every_resend_is_answered()
    {
        var batch = new object[]
        {
            new
            {
                eventType = "Temporary Target", _id = new string('e', 300), duration = 60,
                targetTop = 140, targetBottom = 120, units = "mg/dl", created_at = "2026-09-30T02:00:00.000Z",
            },
            new { eventType = "Note", notes = "after the target", created_at = "2026-09-30T02:05:00.000Z" },
        };

        for (var send = 0; send < 2; send++)
        {
            var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", batch);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var echoed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
            echoed.Should().HaveCount(2);
            echoed[0].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeTrue();
            echoed[1].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeFalse();
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<NoteEntity>().Select(n => n.Text).ToListAsync()).Should().Equal("after the target");
        (await db.StateSpans.CountAsync()).Should().Be(0);
        (await RejectedUploadsAsync()).Should().ContainSingle()
            .Which.GetProperty("reason").GetString().Should().StartWith("A text value is longer than Nocturne can store");
    }

    [Theory]
    [InlineData("Profile Switch", "profile", "stored", 60)]
    [InlineData("Temp Basal", "data_source", null, 30)]
    [InlineData("Correction Bolus", "data_source", null, null)]
    public async Task A_refused_replacement_is_echoed_with_an_error_and_the_rest_are_stored(
        string eventType, string refusedField, string? storedValue, int? duration)
    {
        Dictionary<string, object?> Sent(string? text) => new()
        {
            ["eventType"] = eventType,
            ["duration"] = duration,
            [refusedField] = text,
            ["created_at"] = "2026-09-30T02:30:00.000Z",
        };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", Sent(storedValue))).StatusCode.Should().Be(HttpStatusCode.OK);
        var batch = new object[]
        {
            new { eventType = "Note", notes = "before", created_at = "2026-09-30T02:25:00.000Z" },
            Sent(new string('p', 400)),
            new { eventType = "Note", notes = "after", created_at = "2026-09-30T02:35:00.000Z" },
        };

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", batch);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var echoed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        echoed.Select(e => e.GetProperty("eventType").GetString()).Should().Equal("Note", eventType, "Note");
        echoed.Select(e => e.TryGetProperty(TreatmentEcho.RefusalMember, out _)).Should().Equal(false, true, false);
        (await RejectedUploadsAsync()).Should().ContainSingle();

        var served = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/treatments?count=10&find[created_at][$gte]=2026-09-30"))
            .EnumerateArray().ToList();
        served.Should().HaveCount(3);
        served.Where(t => t.GetProperty("eventType").GetString() == "Note")
            .Select(t => t.GetProperty("notes").GetString()).Should().BeEquivalentTo("before", "after");
        served.Single(t => t.GetProperty("eventType").GetString() == eventType)
            .GetRawText().Should().NotContain(new string('p', 400));
    }

    /// <summary>No food text or carbs a client sends is too large for a food line, so a trigger refuses this one.</summary>
    [Fact]
    public async Task A_food_line_the_store_refuses_rejects_only_its_treatment()
    {
        await using var refusal = await RowRefusal.OfAsync(
            Fixture.MigratorConnectionString, "INSERT", "treatment_foods", "NEW.note = 'refused'", PostgresErrorCodes.StringDataRightTruncation);
        var batch = new object[]
        {
            new { eventType = "Meal Bolus", carbs = 30, foodType = "refused", created_at = "2026-09-30T03:00:00.000Z" },
            new { eventType = "Meal Bolus", carbs = 20, foodType = "toast", created_at = "2026-09-30T03:05:00.000Z" },
        };

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", batch);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var echoed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        echoed.Should().HaveCount(2);
        echoed[0].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeTrue();
        echoed[1].TryGetProperty(TreatmentEcho.RefusalMember, out _).Should().BeFalse();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TreatmentFoodEntity>().Select(l => l.Note).ToListAsync()).Should().Equal("toast");
        (await RejectedUploadsAsync()).Should().ContainSingle()
            .Which.GetProperty("reason").GetString().Should().StartWith("A text value is longer than Nocturne can store");
    }

    [Fact]
    public async Task A_refused_retype_keeps_the_stored_dose_and_an_accepted_one_beside_it_leaves_only_the_new_record()
    {
        const string refused = "6a1f00000000000000000e01";
        const string accepted = "6a1f00000000000000000e02";
        static string At(string id) => id == refused ? "2026-09-30T04:00:00.000Z" : "2026-09-30T06:00:00.000Z";
        static object Bolus(string id) =>
            new { _id = id, eventType = "Correction Bolus", insulin = 1.5, created_at = At(id) };
        static object Note(string id, string? syncIdentifier) =>
            new { _id = id, eventType = "Note", notes = "re-typed", syncIdentifier, created_at = At(id) };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { Bolus(refused), Bolus(accepted) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/treatments", new[] { Note(refused, new string('s', 300)), Note(accepted, null) });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var echoed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        echoed.Select(e => e.TryGetProperty(TreatmentEcho.RefusalMember, out _)).Should().Equal(true, false);

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.Set<BolusEntity>().Select(b => b.LegacyId).ToListAsync()).Should().Equal(refused);
            (await db.Set<NoteEntity>().Select(n => n.LegacyId).ToListAsync()).Should().Equal(accepted);
        }

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { Note(refused, null) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        (await after.Set<BolusEntity>().CountAsync()).Should().Be(0);
        (await after.Set<NoteEntity>().Select(n => n.LegacyId).ToListAsync()).Should().BeEquivalentTo([refused, accepted]);
    }

    /// <summary>
    /// A dose the same batch stores for another source, new or sent again, is linked to the row a re-type drops,
    /// and stays.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retype_does_not_take_a_matching_dose_the_same_batch_stored(bool storedBefore)
    {
        const long at = 1_790_100_000_000;
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        var store = scope.ServiceProvider.GetRequiredService<ITreatmentService>();
        static Treatment Other() =>
            new() { Id = "other-dose", EventType = "Correction Bolus", Insulin = 1.5, Mills = at, DataSource = "loop" };
        await store.CreateTreatmentsAsync(
            [new Treatment { Id = "retyped-dose", EventType = "Correction Bolus", Insulin = 1.5, Mills = at, DataSource = "aaps" }],
            WriteOrigin.Live);
        if (storedBefore)
            await store.CreateTreatmentsAsync([Other()], WriteOrigin.Live);

        await store.CreateTreatmentsAsync(
        [
            new Treatment { Id = "retyped-dose", EventType = "Note", Notes = "re-typed", Mills = at, DataSource = "aaps" },
            Other(),
        ], WriteOrigin.Live);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await db.Set<BolusEntity>().SingleAsync();
        kept.LegacyId.Should().Be("other-dose");
        (await db.LinkedRecords.Where(l => l.RecordId == kept.Id).Select(l => l.IsPrimary).ToListAsync()).Should().Equal(true);
    }

    /// <summary>The refused carbs roll back the delete of the carbs they were to take over.</summary>
    [Fact]
    public async Task A_split_whose_carbs_the_store_refuses_keeps_the_carbs_of_the_meal()
    {
        const long at = 1_790_200_000_000;
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        var store = scope.ServiceProvider.GetRequiredService<ITreatmentService>();
        await store.CreateTreatmentsAsync(
            [new Treatment { Id = "split-meal", EventType = "Meal Bolus", Insulin = 2, Carbs = 30, Mills = at }], WriteOrigin.Live);

        var result = await store.CreateTreatmentsAsync(
        [
            new Treatment { Id = "split-meal", EventType = "Meal Bolus", Insulin = 3, Mills = at },
            new Treatment
            {
                Id = "split-meal-carbs", PreBolusMealId = "split-meal", EventType = "Meal Bolus", Carbs = 30,
                Mills = at + 900_000, SyncIdentifier = new string('s', 300),
            },
        ], WriteOrigin.Live);

        result.Rejected.Select(r => r.Index).Should().Equal(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().SingleAsync()).Insulin.Should().Be(3);
        var carbs = await db.Set<CarbIntakeEntity>().SingleAsync();
        (carbs.LegacyId, carbs.Carbs).Should().Be(("split-meal", 30.0));
    }

    /// <summary>Another treatment's carbs keyed apart from its bolus stay when the re-type sent under their id is refused.</summary>
    [Fact]
    public async Task A_refused_retype_of_meal_carbs_keyed_apart_keeps_them_when_the_meal_is_sent_without_carbs()
    {
        const long at = 1_790_300_000_000;
        await SeedMealAsync("apart-meal", "apart-carbs", at, carbs: 40);

        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        var result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
        [
            new Treatment { Id = "apart-meal", EventType = "Meal Bolus", Insulin = 3, Mills = at },
            new Treatment
            {
                Id = "apart-carbs", EventType = "Note", Notes = "re-typed", Mills = at,
                SyncIdentifier = new string('s', 300),
            },
        ], WriteOrigin.Live);

        result.Rejected.Select(r => r.Index).Should().Equal(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<CarbIntakeEntity>().SingleAsync()).LegacyId.Should().Be("apart-carbs");
        (await db.Set<NoteEntity>().CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// The carbs stored without a legacy id take their bolus's before the batch writes them. A refusal there rejects
    /// the one meal.
    /// </summary>
    [Fact]
    public async Task Unkeyed_meal_carbs_the_store_refuses_to_key_reject_only_their_own_treatment()
    {
        const long at = 1_790_400_000_000;
        await SeedMealAsync("unkeyed-refused", carbsId: null, at, carbs: 20);
        await SeedMealAsync("unkeyed-accepted", carbsId: null, at + 7_200_000, carbs: 25);

        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        BulkWrite<Treatment> result;
        await using (await RefusedCarbUpdates.WhereAsync(
            "OLD.legacy_id IS NULL AND NEW.legacy_id = 'unkeyed-refused'", OpenPostgresAsync))
        {
            result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
            [
                new Treatment { Id = "unkeyed-refused", EventType = "Meal Bolus", Insulin = 5, Carbs = 60, Mills = at },
                new Treatment { Id = "unkeyed-accepted", EventType = "Meal Bolus", Insulin = 5, Carbs = 30, Mills = at + 7_200_000 },
            ], WriteOrigin.Live);
        }

        var rejection = result.Rejected.Should().ContainSingle().Subject;
        rejection.Index.Should().Be(0);
        rejection.Reason.Should().StartWith("A text value is longer than Nocturne can store");
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().OrderBy(b => b.Timestamp).Select(b => b.Insulin).ToListAsync()).Should().Equal(3, 5);
        (await db.Set<CarbIntakeEntity>().OrderBy(c => c.Timestamp).ToListAsync()).Select(c => (c.LegacyId, c.Carbs))
            .Should().Equal((null, 20.0), ("unkeyed-accepted", 30.0));
    }

    /// <summary>
    /// A meal's stored carbs, kept under a legacy id of their own or none, have a copy from another source that the
    /// batch re-types. The refused meal keeps its carbs, whichever of the two led their group.
    /// </summary>
    [Theory]
    [InlineData("meal-carbs", false)]
    [InlineData("meal-carbs", true)]
    [InlineData(null, false)]
    public async Task A_refused_meal_keeps_its_carbs_when_the_batch_retypes_their_copy(string? carbsId, bool copyLed)
    {
        const long at = 1_790_500_000_000;
        var carbs = await SeedMealWithCopiedCarbsAsync(at, carbsId, copyLed);

        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        BulkWrite<Treatment> result;
        await using (await RefusedCarbUpdates.WhereAsync("NEW.carbs = 77.5", OpenPostgresAsync))
        {
            result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
            [
                new Treatment { Id = "copied-meal", EventType = "Meal Bolus", Insulin = 3, Carbs = 77.5, Mills = at },
                new Treatment { Id = "copied-carbs", EventType = "Note", Notes = "re-typed", Mills = at, DataSource = "loop" },
            ], WriteOrigin.Live);
        }

        result.Rejected.Select(r => r.Index).Should().Equal(0);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await db.Set<CarbIntakeEntity>().SingleAsync();
        (kept.Id, kept.Carbs, kept.IsDuplicate).Should().Be((carbs, 40.0, false));
        (await db.LinkedRecords.Where(l => l.RecordId == carbs).Select(l => l.IsPrimary).ToListAsync()).Should().Equal(true);
        (await db.Set<NoteEntity>().Select(n => n.LegacyId).ToListAsync()).Should().Equal("copied-carbs");
    }

    [Theory]
    [InlineData("meal-carbs")]
    [InlineData(null)]
    public async Task A_meal_sent_without_carbs_loses_them_when_the_batch_retypes_their_copy(string? carbsId)
    {
        const long at = 1_790_600_000_000;
        var carbs = await SeedMealWithCopiedCarbsAsync(at, carbsId, copyLed: false);

        await using var scope = await OpenAsTheWriterOfAsync(carbs);
        var result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
        [
            new Treatment { Id = "copied-meal", EventType = "Meal Bolus", Insulin = 3, Mills = at },
            new Treatment { Id = "copied-carbs", EventType = "Note", Notes = "re-typed", Mills = at, DataSource = "loop" },
        ], WriteOrigin.Live);

        result.Rejected.Should().BeEmpty();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<CarbIntakeEntity>().CountAsync()).Should().Be(0);
        (await db.Set<BolusEntity>().CountAsync()).Should().Be(1);
    }

    /// <summary>The half that was to hold the meal's carbs is refused, so the meal keeps those stored without a legacy id.</summary>
    [Fact]
    public async Task A_split_whose_carbs_are_refused_keeps_the_meals_unkeyed_carbs_when_the_batch_retypes_their_copy()
    {
        const long at = 1_790_700_000_000;
        var carbs = await SeedMealWithCopiedCarbsAsync(at, carbsId: null, copyLed: false);

        await using var scope = await OpenAsTheWriterOfAsync(carbs);
        var result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
        [
            new Treatment { Id = "copied-meal", EventType = "Meal Bolus", Insulin = 3, Mills = at },
            new Treatment
            {
                Id = "copied-meal-half", PreBolusMealId = "copied-meal", EventType = "Meal Bolus", Carbs = 40,
                Mills = at + 900_000, SyncIdentifier = new string('s', 300),
            },
            new Treatment { Id = "copied-carbs", EventType = "Note", Notes = "re-typed", Mills = at, DataSource = "loop" },
        ], WriteOrigin.Live);

        result.Rejected.Select(r => r.Index).Should().Equal(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<CarbIntakeEntity>().SingleAsync()).Id.Should().Be(carbs);
    }

    /// <summary>
    /// A meal whose carbs hold no legacy id is sent without them, and is refused, holds carbs that could not be read, or
    /// has the half that carries its carbs refused.
    /// </summary>
    [Theory]
    [InlineData("refused", 0)]
    [InlineData("unread carbs", null)]
    [InlineData("refused split half", 1)]
    public async Task Control_unkeyed_meal_carbs_stay_when_the_meal_did_not_lose_them(string meal, int? rejected)
    {
        const long at = 1_790_800_000_000;
        var carbs = await SeedMealAsync("unkeyed-meal", carbsId: null, at, carbs: 40);
        var sent = new Treatment { Id = "unkeyed-meal", EventType = "Meal Bolus", Insulin = 3, Mills = at };
        List<Treatment> batch = [sent];
        switch (meal)
        {
            case "refused":
                (sent.Notes, sent.SyncIdentifier) = ("a note the store refuses", new string('s', 300));
                break;
            case "unread carbs":
                sent.UnreadDoses = UnreadDoses.Carbs;
                break;
            default:
                batch.Add(new Treatment
                {
                    Id = "unkeyed-meal-half", PreBolusMealId = "unkeyed-meal", EventType = "Meal Bolus", Carbs = 40,
                    Mills = at + 900_000, SyncIdentifier = new string('s', 300),
                });
                break;
        }

        await using var scope = await OpenAsTheWriterOfAsync(carbs);
        var result = await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(batch, WriteOrigin.Live);

        result.Rejected.Select(r => (int?)r.Index).Should().Equal(rejected is null ? [] : new[] { rejected });
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await db.Set<CarbIntakeEntity>().SingleAsync();
        (kept.Id, kept.Carbs).Should().Be((carbs, 40.0));
    }

    /// <summary>A scope whose writes are those of an uploader's grant, which also wrote <paramref name="carbs"/>.</summary>
    private async Task<AsyncServiceScope> OpenAsTheWriterOfAsync(Guid carbs)
    {
        var grant = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.CarbIntakes.Where(c => c.Id == carbs).ExecuteUpdateAsync(c => c.SetProperty(x => x.WriterGrantId, grant));

        var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        var audit = (AuditContext)scope.ServiceProvider.GetRequiredService<IAuditContext>();
        (audit.IsSystem, audit.AuthType, audit.TokenId) = (false, "DirectGrant", grant);
        return scope;
    }

    /// <summary>A stored bolus of 3 U and its carbs in one group, the carbs under <paramref name="carbsId"/>.</summary>
    /// <returns>The row id of the carbs.</returns>
    private async Task<Guid> SeedMealAsync(string mealId, string? carbsId, long at, double carbs, bool carbsHidden = false)
    {
        var (row, group, time) = (Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime);
        await using var seed = Fixture.CreateDbContext(Fixture.TenantId);
        seed.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            LegacyId = mealId,
            Timestamp = time,
            Insulin = 3,
            CorrelationId = group,
        });
        seed.Add(new CarbIntakeEntity
        {
            Id = row,
            TenantId = Fixture.TenantId,
            LegacyId = carbsId,
            Timestamp = time,
            Carbs = carbs,
            CorrelationId = group,
            IsDuplicate = carbsHidden,
        });
        await seed.SaveChangesAsync();
        return row;
    }

    /// <summary>
    /// The meal <c>copied-meal</c> with its carbs under <paramref name="carbsId"/>, and their copy <c>copied-carbs</c> from
    /// another source in one duplicate group, led by the copy when <paramref name="copyLed"/>.
    /// </summary>
    /// <returns>The row id of the meal's carbs.</returns>
    private async Task<Guid> SeedMealWithCopiedCarbsAsync(long at, string? carbsId, bool copyLed)
    {
        var carbs = await SeedMealAsync("copied-meal", carbsId, at, carbs: 40, carbsHidden: copyLed);
        var (copy, canonical) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var seed = Fixture.CreateDbContext(Fixture.TenantId);
        seed.Add(new CarbIntakeEntity
        {
            Id = copy,
            TenantId = Fixture.TenantId,
            LegacyId = "copied-carbs",
            DataSource = "loop",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
            Carbs = 40,
            CorrelationId = Guid.CreateVersion7(),
            IsDuplicate = !copyLed,
        });
        LinkedRecordEntity Link(Guid record, string source, bool leads) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = Fixture.TenantId,
            CanonicalId = canonical,
            RecordType = "carbintake",
            RecordId = record,
            SourceTimestamp = at,
            DataSource = source,
            IsPrimary = leads,
        };
        seed.LinkedRecords.AddRange(Link(carbs, "unknown", !copyLed), Link(copy, "loop", copyLed));
        await seed.SaveChangesAsync();
        return carbs;
    }

    private async Task<List<JsonElement>> RejectedUploadsAsync() =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/rejected-uploads"))
            .GetProperty("data").EnumerateArray().ToList();

    /// <summary>
    /// A batch is written table by table, so a store failure part way keeps the tables before it: the
    /// bolus is stored, the notes are not, and the first treatment with nothing stored names the stop.
    /// </summary>
    [Fact]
    public async Task A_batch_stopped_by_a_store_failure_keeps_what_it_stored_before_it()
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, "", "", true, false), "test:treatment-batch");
        var notes = new ProxyGenerator().CreateInterfaceProxyWithTarget(
            scope.ServiceProvider.GetRequiredService<INoteRepository>(), new FailsWritingNotes());
        var decomposer = TreatmentDecomposerDoubles.Resolved(scope.ServiceProvider, notes);
        var store = ActivatorUtilities.CreateInstance<TreatmentReadService>(scope.ServiceProvider, decomposer);

        var act = () => store.CreateAsync(
        [
            new Treatment { Id = "batch-stop-bolus", EventType = "Correction Bolus", Insulin = 1.5, Mills = 1_790_000_000_000 },
            new Treatment { Id = "batch-stop-second", EventType = "Note", Notes = "second", Mills = 1_790_000_300_000 },
            new Treatment { Id = "batch-stop-third", EventType = "Note", Notes = "third", Mills = 1_790_000_600_000 },
        ], WriteOrigin.Live);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.Written.Select(t => t.Id).Should().Equal("batch-stop-bolus");
        failed.FailedIndex.Should().Be(1);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().Select(b => b.LegacyId).ToListAsync()).Should().Equal("batch-stop-bolus");
        (await db.Set<NoteEntity>().CountAsync()).Should().Be(0);
    }

    /// <summary>Fails every note write as a lost connection does.</summary>
    private sealed class FailsWritingNotes : IInterceptor
    {
        public void Intercept(IInvocation invocation)
        {
            if (invocation.Method.Name == nameof(INoteRepository.BulkUpsertAsync))
                throw new NpgsqlException("connection broken");

            invocation.Proceed();
        }
    }
}
