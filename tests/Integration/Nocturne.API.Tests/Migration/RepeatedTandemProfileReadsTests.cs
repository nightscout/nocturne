using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Cache.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// <see cref="RetireRepeatedTandemProfiles"/> changes no answer: over random profile histories of Tandem documents,
/// other uploads, rows written on their own through the V4 API and lone schedules, with the default mark anywhere,
/// every therapy resolver reads the same value at every time before and after it, and the current profile is served
/// with the same stores and default.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class RepeatedTandemProfileReadsTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Tandem = DataSources.TConnectSyncConnector;
    private const int Steps = 16;

    private static readonly DateTime Start = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed record Answers(
        string Default, string Weekday, string Other, double? Sens, double? CarbRatio, double? Basal, (double, double)? Targets, double? Dia);

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task EveryReadAnswersAsBefore(int seed)
    {
        var random = new Random(seed);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            History(db, random);
            await db.SaveChangesAsync();
        }

        var live = await LiveDocumentsAsync();
        var before = await AnswersAsync();
        var served = await CurrentAsync();

        await NpgsqlTestCommands.ExecuteAsync(Fixture.MigratorConnectionString, RetireRepeatedTandemProfiles.CleanupSql);

        var after = await AnswersAsync();
        var left = await LiveDocumentsAsync();
        using var scope = new AssertionScope($"seed {seed}, {live} documents before and {left} after");
        left.Should().BeLessThan(live, "a history with nothing to remove compares nothing");
        after.Should().Equal(before);
        (await CurrentAsync()).Should().Be(served);
    }

    public static TheoryData<int> Seeds() => [1, .. Enumerable.Range(3, 22), 36, 223];

    private static void History(NocturneDbContext db, Random random)
    {
        var at = Start;
        var settings = new List<TherapySettingsEntity>();
        var variant = 0;
        string? recorded = null;
        for (var step = 0; step < Steps; step++)
        {
            if (random.Next(12) > 0)
                at = at.AddHours(1);
            switch (random.Next(12))
            {
                case 0:
                    Document(db, settings, at, "AAPS", random.Next(2), "Weekday");
                    break;
                case 1:
                    Store(db, settings, at, null, random.Next(2) == 0 ? "Weekday" : "Extra", 5, "someone", null);
                    break;
                case 2:
                    db.BasalSchedules.Add(new BasalScheduleEntity
                    {
                        Id = Guid.CreateVersion7(),
                        Timestamp = at,
                        ProfileName = "Weekday",
                        EntriesJson = Entries(9),
                    });
                    break;
                default:
                    if (random.Next(4) == 0)
                        variant = random.Next(2);
                    if (random.Next(4) == 0)
                        recorded = random.Next(3) switch { 0 => null, 1 => "Weekday", _ => "Sport" };
                    Document(db, settings, at, Tandem, variant, recorded);
                    break;
            }
        }

        for (var marks = random.Next(3); marks > 0 && settings.Count > 0; marks--)
            settings[random.Next(2) == 0 ? ^1 : random.Next(settings.Count)].IsDefault = true;
    }

    private static void Document(
        NocturneDbContext db, List<TherapySettingsEntity> settings, DateTime at, string device, int variant, string? recorded)
    {
        var id = Guid.CreateVersion7().ToString();
        Store(db, settings, at, id, "Weekday", variant, device, recorded);
        Store(db, settings, at, id, "Sport", variant + 2, device, recorded);
    }

    private static void Store(
        NocturneDbContext db, List<TherapySettingsEntity> settings, DateTime at, string? document, string name, int variant,
        string device, string? recorded)
    {
        var legacyId = document is null ? null : $"{document}:{name}";
        var correlation = Guid.CreateVersion7();
        var row = Header(new TherapySettingsEntity { ProfileName = name });
        (row.Units, row.Dia, row.EnteredBy, row.StartDate, row.DocumentDefaultProfile) =
            ("mg/dl", 4 + variant, device, at.ToString("O"), recorded);
        settings.Add(row);
        db.TherapySettings.Add(row);
        db.BasalSchedules.Add(Header(new BasalScheduleEntity { ProfileName = name, EntriesJson = Entries(variant + 1) }));
        db.CarbRatioSchedules.Add(Header(new CarbRatioScheduleEntity { ProfileName = name, EntriesJson = Entries(variant + 10) }));
        db.SensitivitySchedules.Add(Header(new SensitivityScheduleEntity { ProfileName = name, EntriesJson = Entries(variant + 40) }));
        db.TargetRangeSchedules.Add(Header(new TargetRangeScheduleEntity
        {
            ProfileName = name,
            EntriesJson = $$"""[{"time":"00:00","low":{{variant + 90}},"high":{{variant + 120}},"timeAsSeconds":0}]""",
        }));

        T Header<T>(T entity) where T : V4TimeSeriesEntityBase
        {
            (entity.Id, entity.Timestamp, entity.LegacyId, entity.Device, entity.CorrelationId) =
                (Guid.CreateVersion7(), at, legacyId, device, correlation);
            return entity;
        }
    }

    private static string Entries(double value) => $$"""[{"time":"00:00","value":{{value}},"timeAsSeconds":0}]""";

    private async Task<List<Answers>> AnswersAsync()
    {
        (Fixture.Services.GetRequiredService<IMemoryCache>() as MemoryCache)?.Compact(1.0);
        await Fixture.Services.GetRequiredService<ICacheService>().RemoveByPatternAsync($"{Fixture.TenantId:D}:*");
        var from = new DateTimeOffset(Start).ToUnixTimeMilliseconds();
        var times = Enumerable.Range(-1, Steps + 3).SelectMany(hour => new[] { -1L, 0, 1_800_000 }.Select(ms => from + (hour * 3_600_000L) + ms));
        var answers = new List<Answers>();
        foreach (var at in times)
            answers.Add(await WithTenantScopeAsync(async services =>
            {
                var timeline = ProfileStoreTimeline.From(
                    await services.GetRequiredService<ITherapySettingsRepository>().GetStoreIndexAsync());
                return new Answers(
                    timeline.DefaultAt(at), timeline.StoreFor("Weekday", at), timeline.StoreFor("Extra", at),
                    await services.GetRequiredService<ISensitivityResolver>().FindSensitivityAsync(at),
                    await services.GetRequiredService<ICarbRatioResolver>().GetCarbRatioAsync(at),
                    await services.GetRequiredService<IBasalRateResolver>().GetBasalRateAsync(at),
                    await services.GetRequiredService<ITargetRangeResolver>().FindBGTargetRangeAsync(at),
                    await services.GetRequiredService<ITherapySettingsResolver>().GetDIAAsync(at));
            }));
        return answers;
    }

    private async Task<string> CurrentAsync()
    {
        using var client = CreateAuthenticatedClient();
        var current = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!;
        return $"{current["defaultProfile"]} {current["units"]} {current["store"]}";
    }

    private async Task<int> LiveDocumentsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.TherapySettings.CountAsync(s => s.ProfileName == "Sport");
    }
}
