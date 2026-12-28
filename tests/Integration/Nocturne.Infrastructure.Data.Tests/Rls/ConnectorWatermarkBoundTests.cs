using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A connector's resume watermark is the newest record of its source at or before the bound, read
/// in the query, so records a clock stamped ahead of the bound leave it on the newest real one.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ConnectorWatermarkBoundTests : IAsyncLifetime
{
    private static readonly DateTime Real = new(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Bound = new(2026, 12, 4, 0, 5, 0, DateTimeKind.Utc);
    private static readonly DateTime Ahead = new(2027, 1, 4, 19, 50, 0, DateTimeKind.Utc);

    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public ConnectorWatermarkBoundTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_record_read_by_the_V4_base_is_the_newest_at_or_before_the_bound()
    {
        await SeedAsync(db => db.Boluses.AddRange(
            Bolus("tandem", Real.AddDays(-1)),
            Bolus("tandem", Real),
            Bolus("tandem", Ahead),
            Bolus("other", Bound)));

        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Bound))).Should().Be(Real);
        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Real))).Should().Be(Real);
        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Ahead))).Should().Be(Ahead);
    }

    [Fact]
    public async Task A_health_series_read_is_the_newest_at_or_before_the_bound()
    {
        await SeedAsync(db => db.HeartRates.AddRange(
            HeartRate("tandem", Real.AddDays(-1)),
            HeartRate("tandem", Real),
            HeartRate("tandem", Ahead),
            HeartRate("other", Bound)));

        (await ReadAsync(f => new HeartRateRepository(f, TimeProvider.System).GetLatestTimestampAsync("tandem", Bound)))
            .Should().Be(Real);
        (await ReadAsync(f => new HeartRateRepository(f, TimeProvider.System).GetLatestTimestampAsync("tandem", Real)))
            .Should().Be(Real);
    }

    [Fact]
    public async Task A_source_with_only_records_ahead_of_the_bound_has_no_watermark()
    {
        await SeedAsync(db => db.Boluses.Add(Bolus("tandem", Ahead)));

        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Bound))).Should().BeNull();
    }

    [Fact]
    public async Task A_record_a_person_moved_leaves_the_watermark_on_the_newest_the_source_dated()
    {
        await SeedAsync(db => db.Boluses.AddRange(
            Bolus("tandem", Real),
            Bolus("tandem", Real.AddHours(1), "Insulin"),
            Bolus("tandem", Real.AddHours(3), "Timestamp"),
            Bolus("tandem", Real.AddHours(4), "Insulin", "Timestamp")));

        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Bound))).Should().Be(Real.AddHours(1));
    }

    /// <summary>A record is stored after its source dated it, so its storing bounds a time a person moved past that.</summary>
    [Fact]
    public async Task When_a_person_moved_every_record_the_sync_goes_on_from_the_earliest_of_them()
    {
        BolusEntity[] moved = [Bolus("tandem", Real.AddHours(5), "Timestamp"), Bolus("tandem", Ahead, "Timestamp"), Bolus("tandem", Real.AddDays(2), "Timestamp")];
        await SeedAsync(db => db.Boluses.AddRange([.. moved, Bolus("other", Real.AddDays(-9), "Timestamp")]));
        await StoredAtAsync(moved[0].Id, Real.AddHours(6));
        await StoredAtAsync(moved[1].Id, Real.AddHours(4));
        await StoredAtAsync(moved[2].Id, Real.AddDays(3));

        (await ReadAsync(f => Boluses(f).GetLatestTimestampAsync("tandem", Bound))).Should().BeNull();
        (await ReadAsync(f => Boluses(f).GetMovedResumePointAsync("tandem"))).Should().Be(Real.AddHours(4));

        await StoredAtAsync(moved[1].Id, Real.AddDays(4));

        (await ReadAsync(f => Boluses(f).GetMovedResumePointAsync("tandem"))).Should().Be(Real.AddHours(5));
        (await ReadAsync(f => Boluses(f).GetMovedResumePointAsync("absent"))).Should().BeNull();
    }

    private async Task StoredAtAsync(Guid id, DateTime at)
    {
        await using var db = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        await db.Database.ExecuteSqlAsync($"UPDATE boluses SET sys_created_at = {at} WHERE id = {id}");
    }

    private static BolusRepository Boluses(INocturneDbContextFactory factory) => new(
        factory, new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
        NullLogger<BolusRepository>.Instance);

    private static BolusEntity Bolus(string source, DateTime at, params string[] edited) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        Insulin = 1,
        DataSource = source,
        EditedFields = edited.Length == 0 ? null : edited,
    };

    private static HeartRateEntity HeartRate(string source, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        Bpm = 70,
        DataSource = source,
    };

    private async Task SeedAsync(Action<NocturneDbContext> add)
    {
        await using var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        add(seed);
        await seed.SaveChangesAsync();
    }

    private async Task<DateTime?> ReadAsync(Func<INocturneDbContextFactory, Task<DateTime?>> read)
    {
        await using var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return await read(scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>());
    }
}
