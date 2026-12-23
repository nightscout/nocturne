using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The treatment pages the API reads on one connection (<see cref="OneConnectionProjectionService"/>) are, for each kind
/// of reader, the ones <see cref="V4ToLegacyProjectionService"/> reads with a connection per query.
/// </summary>
/// <remarks>
/// A table whose read fails counts as empty, so a read broken by the shared connection would lose its treatments and not
/// fail. The two are therefore compared over rows in every table a page reads, with duplicate groups, deleted meals
/// and carbs with foods among them, and no kind may be missing.
/// </remarks>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TreatmentPageOnOneConnectionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Rounds = 20;
    private const int DeletedMeals = 3;

    private static readonly string[] SharedWithTreatments =
        ["Meal Bolus", "Correction Bolus", "Carb Correction", "Temp Basal", "Bolus Wizard"];

    private static readonly string[] Kinds =
    [
        .. SharedWithTreatments, "Note", "Site Change", "BG Check", "Profile Switch",
        "Temporary Target", "Temporary Override", "Exercise", "OpenAPS Offline",
    ];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var uploads = Enumerable.Range(0, Rounds * Kinds.Length).Select(i => Upload(Kinds[i % Kinds.Length], _now.AddMinutes(-10 * (i + 1)))).ToArray();
        foreach (var batch in uploads.Chunk(50))
            (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments.json", batch)).EnsureSuccessStatusCode();

        var meals = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(
            $"/api/v1/treatments.json?find[eventType]=Meal%20Bolus&count={DeletedMeals}");
        foreach (var meal in meals.EnumerateArray())
            (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{meal.GetProperty("_id").GetString()}")).EnsureSuccessStatusCode();

        await SeedCopiesAndFoodsAsync();
    }

    /// <summary>A hidden copy of every bolus and temporary target, each in the group its original leads, and a food for every carb intake.</summary>
    private async Task SeedCopiesAndFoodsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var groups = await db.LinkedRecords.AsNoTracking().Where(l => l.IsPrimary)
            .ToDictionaryAsync(l => (l.RecordType, l.RecordId), l => l.CanonicalId);
        foreach (var bolus in await db.Boluses.AsNoTracking().ToListAsync())
        {
            Link(db, groups, RecordType.Bolus, bolus.Id, bolus.Timestamp, out var copy);
            (bolus.Id, bolus.LegacyId, bolus.SyncIdentifier, bolus.CorrelationId, bolus.DataSource) =
                (copy, $"copy-{copy}", null, null, "copies");
            db.Boluses.Add(bolus);
        }

        var targets = await db.StateSpans.AsNoTracking().Where(s => s.Category == nameof(StateSpanCategory.TemporaryTarget)).ToListAsync();
        targets.Should().HaveCountGreaterThan(9, "a shorter list of copies is not read in a planned transaction");
        foreach (var target in targets)
        {
            Link(db, groups, RecordType.StateSpan, target.Id, target.StartTimestamp, out var copy);
            (target.Id, target.LegacyId, target.Source) = (copy, $"copy-{copy}", "copies");
            db.StateSpans.Add(target);
        }

        db.TreatmentFoods.AddRange((await db.CarbIntakes.Select(c => c.Id).ToListAsync()).Select(id => new TreatmentFoodEntity
        {
            Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, CarbIntakeId = id, Portions = 1, Carbs = 5, Note = "toast",
        }));
        await db.SaveChangesAsync();

        // A save leaves the flag out (IDuplicateFlagged).
        (await db.Boluses.Where(b => b.DataSource == "copies").ExecuteUpdateAsync(set => set.SetProperty(b => b.IsDuplicate, true)))
            .Should().BePositive();
        (await db.StateSpans.Where(span => span.Source == "copies").ExecuteUpdateAsync(set => set.SetProperty(span => span.IsDuplicate, true)))
            .Should().Be(targets.Count);
    }

    private void Link(
        NocturneDbContext db, Dictionary<(string, Guid), Guid> groups, RecordType type, Guid original, DateTime at, out Guid copy)
    {
        copy = Guid.CreateVersion7();
        var key = RecordTypeKeys.Key(type);
        if (!groups.TryGetValue((key, original), out var group))
        {
            group = Guid.CreateVersion7();
            Add(original, true);
        }
        Add(copy, false);

        void Add(Guid id, bool primary) => db.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, CanonicalId = group, RecordType = key,
            RecordId = id, IsPrimary = primary, SourceTimestamp = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            DataSource = primary ? "originals" : "copies",
        });
    }

    private static Dictionary<string, object> Upload(string kind, DateTimeOffset at)
    {
        var upload = new Dictionary<string, object>
        {
            ["eventType"] = kind, ["enteredBy"] = "uploader", ["notes"] = $"{kind} note",
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        };
        if (kind is "Meal Bolus" or "Correction Bolus")
            upload["insulin"] = 2.5;
        if (kind is "Meal Bolus" or "Carb Correction")
            upload["carbs"] = 30;
        if (kind == "Temp Basal")
            (upload["absolute"], upload["duration"]) = (0.8, 9);
        if (kind == "BG Check")
            (upload["glucose"], upload["glucoseType"], upload["units"]) = (110, "Finger", "mg/dl");
        if (kind == "Temporary Target")
            (upload["targetTop"], upload["targetBottom"], upload["duration"], upload["units"]) = (140, 140, 9, "mg/dl");
        if (kind is "Temporary Override" or "Exercise" or "OpenAPS Offline")
            upload["duration"] = 9;
        if (kind == "Bolus Wizard")
            upload["insulin"] = 0;
        if (kind == "Profile Switch")
            (upload["profile"], upload["duration"]) = ("Default", 0);
        return upload;
    }

    private static readonly Dictionary<string, Action<ICategoryReadContext>> Readers = new()
    {
        ["member"] = _ => { },
        ["clamped member"] = context => context.ClampMemberHistory(),
        ["share of treatments"] = context =>
        {
            context.MarkShare();
            context.SetVisibleCategories(Scope.TreatmentsRead);
            context.SetFullHistory(true);
        },
        ["share of glucose"] = context =>
        {
            context.MarkShare();
            context.SetVisibleCategories(Scope.GlucoseRead);
            context.SetFullHistory(true);
        },
    };

    public static TheoryData<string> ReaderNames => new(Readers.Keys);

    [Theory]
    [MemberData(nameof(ReaderNames))]
    public async Task EachReaderGetsTheSamePagesOnOneConnection(string reader)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        Readers[reader](scope.ServiceProvider.GetRequiredService<ICategoryReadContext>());
        var shared = scope.ServiceProvider.GetRequiredService<IV4ToLegacyProjectionService>();
        var separate = scope.ServiceProvider.GetRequiredService<V4ToLegacyProjectionService>();
        shared.Should().BeOfType<OneConnectionProjectionService>();

        foreach (var limit in new[] { 20, 200, int.MaxValue })
        {
            var range = new LegacyTreatmentRange(null, null, limit, Descending: true);
            var page = Served(await shared.GetProjectedTreatmentsAsync(range));
            page.Should().Equal(Served(await separate.GetProjectedTreatmentsAsync(range)), "a page of {0} is the same", limit);

            var withDeleted = Served(await shared.GetProjectedTreatmentsAsync(range with { IncludeDeleted = true }));
            withDeleted.Should().Equal(Served(await separate.GetProjectedTreatmentsAsync(range with { IncludeDeleted = true })));
        }

        var history = Served(await shared.GetProjectedTreatmentsModifiedSinceAsync(0, 1000));
        history.Should().Equal(Served(await separate.GetProjectedTreatmentsModifiedSinceAsync(0, 1000)));

        var kinds = (await shared.GetProjectedTreatmentsAsync(new LegacyTreatmentRange(null, null, int.MaxValue, true)))
            .CountBy(t => t.EventType).ToDictionary();
        kinds.Keys.Should().BeEquivalentTo(reader switch
        {
            "share of glucose" => ["BG Check"],
            "share of treatments" => SharedWithTreatments,
            _ => Kinds,
        });
        if (reader == "clamped member")
            kinds.Values.Sum().Should().BeInRange(1, 24 * 6);
        if (reader == "member")
            kinds.Should().BeEquivalentTo(Kinds.ToDictionary(k => k, k => k == "Meal Bolus" ? Rounds - DeletedMeals : Rounds));
    }

    private static List<string> Served(IEnumerable<Treatment> treatments) => [.. treatments.Select(t => JsonSerializer.Serialize(t))];

    [Theory]
    [InlineData("/api/v1/treatments.json?count=250")]
    [InlineData("/api/v3/treatments/history/1?limit=250")]
    public async Task APageOpensFewConnections(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var id = ContextOpenLog.Tag(request);

        (await AuthenticatedClient.SendAsync(request)).EnsureSuccessStatusCode();

        var opens = Fixture.Services.GetRequiredService<ContextOpenLog>().ConnectionOpensOf(id);
        Output.WriteLine($"{path}: {opens.Count} connection opens");
        opens.Count.Should().BeInRange(1, 15);
    }
}
