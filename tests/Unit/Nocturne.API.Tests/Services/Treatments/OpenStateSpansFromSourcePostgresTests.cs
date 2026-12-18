using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Treatments;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// The open spans a source wrote, translated and run on PostgreSQL: a temporary target whose state
/// is cancelled in any case is not open, and the query reads the state as the in-memory rule does.
/// </summary>
[Trait("Category", "Integration")]
public class OpenStateSpansFromSourcePostgresTests(OpenStateSpansFromSourcePostgresTests.Database database)
    : IClassFixture<OpenStateSpansFromSourcePostgresTests.Database>
{
    private const string Source = "nightscout-connector";

    private const string TargetMetadata = """{"utcOffset":0,"targetTop":120,"targetBottom":100}""";

    public sealed class Database() : MigratedDatabase("open_state_spans");

    [Fact]
    public async Task ARunningTemporaryTarget_IsOpen_UnlessItsStateIsCancelledInAnyCase()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        string[] states = ["Active", "active", "Cancelled", "cancelled", "CANCELLED", "CaNcElLeD"];
        await using (var seed = TestContexts.Context(database.AppConnectionString, tenant))
        {
            seed.StateSpans.AddRange(states.Select(state => Span(tenant, state)));
            await seed.SaveChangesAsync();
        }

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var open = await LegacyTreatmentTables.OpenStateSpansFromSource(db, Source, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc))
            .Select(s => s.LegacyId)
            .ToListAsync();

        open.Should().BeEquivalentTo(["id-Active", "id-active"]);
    }

    [Fact]
    public async Task AnEndedIndefiniteOverride_IsOpen_UnlessItWasGivenADuration()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        const string trio = "\"eventType\":\"Exercise\"";
        var ended = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        await using (var seed = TestContexts.Context(database.AppConnectionString, tenant))
        {
            seed.StateSpans.AddRange(
                Override(tenant, "no-duration", ended, Indefinite),
                Override(tenant, "zero-duration", ended, Indefinite, Duration(0)),
                Override(tenant, "given-duration", ended, Indefinite, Duration(30)),
                Override(tenant, "finite", ended, Duration(0)),
                Override(tenant, "outside-grace", ended.AddHours(-1), trio),
                Override(tenant, "recently-ended-trio", ended.AddMinutes(-59), trio),
                Override(tenant, "ending-trio", ended, trio),
                Override(tenant, "running-trio", ended.AddMinutes(1), trio),
                Override(tenant, "other-finite", ended.AddMinutes(1)),
                Override(tenant, "running", null));
            await seed.SaveChangesAsync();
        }

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var open = await LegacyTreatmentTables.OpenStateSpansFromSource(db, Source, ended)
            .Select(s => s.LegacyId)
            .ToListAsync();

        open.Should().BeEquivalentTo(
            ["no-duration", "zero-duration", "running", "recently-ended-trio", "ending-trio", "running-trio"]);
    }

    private const string Indefinite = "\"durationType\":\"indefinite\"";

    private static string Duration(int minutes) => $"\"{StateSpanMetadataExtensions.UploadedDurationKey}\":{minutes}";

    private static StateSpanEntity Override(Guid tenant, string id, DateTime? end, params string[] metadata) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Category = nameof(StateSpanCategory.Override),
        State = nameof(OverrideState.Custom),
        StartTimestamp = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        EndTimestamp = end,
        Source = Source,
        LegacyId = id,
        MetadataJson = "{" + string.Join(
            ",",
            [$"\"{StateSpanMetadataExtensions.CollectionKey}\":\"{StateSpanMetadataExtensions.TreatmentsCollection}\"", .. metadata]) + "}",
    };

    private static StateSpanEntity Span(Guid tenant, string state) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Category = nameof(StateSpanCategory.TemporaryTarget),
        State = state,
        StartTimestamp = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        Source = Source,
        LegacyId = $"id-{state}",
        MetadataJson = TargetMetadata,
    };
}
