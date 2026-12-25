using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Reports;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// The eHbA1c timeline's daily sums on PostgreSQL, against the same readings put on their local days by .NET.
/// </summary>
[Trait("Category", "Integration")]
public class EHbA1cDailySumsPostgresTests(EHbA1cDailySumsPostgresTests.Database database)
    : IClassFixture<EHbA1cDailySumsPostgresTests.Database>
{
    private const int Year = 2024;
    private const int WindowDays = 90;

    [Theory]
    [InlineData("UTC", true)]
    [InlineData("America/New_York", true)]
    [InlineData("Australia/Sydney", true)]
    [InlineData("Asia/Kathmandu", true)]
    [InlineData("America/Havana", false)]
    public async Task A_reading_counts_on_its_local_day(string zoneId, bool summedInTheDatabase)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var start = new DateTime(Year, 1, 1).AddDays(-WindowDays);
        var end = new DateTime(Year + 1, 1, 1);
        (LocalDayGrouping.Create(start, end, zone) is not null).Should().Be(summedInTheDatabase);

        var sums = new double[(end - start).Days];
        var counts = new int[sums.Length];
        foreach (var (at, mgdl) in Database.Sensor.Concat(Database.Meter))
        {
            var day = (TimeZoneInfo.ConvertTimeFromUtc(at, zone).Date - start).Days;
            if (day < 0 || day >= sums.Length)
                continue;
            sums[day] += mgdl;
            counts[day]++;
        }
        var expected = DataOverviewService.BuildEHbA1cPoints(sums, counts, start, WindowDays, Year, end);

        var statements = new StatementRecorder();
        var timeline = await ServiceOn(zone, statements).GetEHbA1cTimelineAsync(Year);

        statements.All.Count(sql => sql.Contains("GROUP BY")).Should().Be(summedInTheDatabase ? 2 : 0);

        expected.Should().HaveCountGreaterThan(300);
        timeline.Points.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering()
            .Using<double>(c => c.Subject.Should().BeApproximately(c.Expectation, 1e-6)).WhenTypeIs<double>());
        (timeline.SensorReadingCount + timeline.MeterReadingCount).Should().Be(counts.Sum());
    }

    private DataOverviewService ServiceOn(TimeZoneInfo zone, StatementRecorder statements)
    {
        var factory = new Mock<INocturneDbContextFactory>();
        factory.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new NocturneDbContext(TestContexts.Options(database.AppConnectionString, [statements])) { TenantId = database.Tenant });
        return new DataOverviewService(
            factory.Object,
            ReportSignalAvailabilityPostgresTests.Clock(zone),
            Mock.Of<IStatisticsService>(),
            Mock.Of<IPatientRecordRepository>(),
            InsulinDeliveryReaders.OverFactory(factory.Object),
            TestTenantCache.Create(),
            TimeProvider.System,
            NullLogger<DataOverviewService>.Instance);
    }

    public sealed class Database() : MigratedDatabase("ehba1c_daily_sums")
    {
        /// <summary>Every 97 minutes from before the first window to after the year, so readings fall close on both sides of midnights.</summary>
        public static readonly (DateTime At, double Mgdl)[] Sensor = Every(TimeSpan.FromMinutes(97), 70);

        public static readonly (DateTime At, double Mgdl)[] Meter = Every(TimeSpan.FromHours(31), 110);

        public Guid Tenant { get; } = Guid.NewGuid();

        public DbContextOptions<NocturneDbContext> Options => TestContexts.Options(AppConnectionString);

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await using (var connection = new NpgsqlConnection(MigratorConnectionString))
            {
                await connection.OpenAsync();
                await connection.SeedTenantAsync(Tenant, $"ehba1c-{Tenant:N}", "ehba1c-daily-sums");
            }

            await using var context = new NocturneDbContext(Options) { TenantId = Tenant };
            context.SensorGlucose.AddRange(Sensor.Select(r => new SensorGlucoseEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = r.At, Mgdl = r.Mgdl, DataSource = "test",
            }));
            context.MeterGlucose.AddRange(Meter.Select(r => new MeterGlucoseEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = r.At, Mgdl = r.Mgdl, DataSource = "test",
            }));
            await context.SaveChangesAsync();
        }

        private static (DateTime, double)[] Every(TimeSpan step, int lowest)
        {
            var first = new DateTime(2023, 9, 30, 0, 0, 0, DateTimeKind.Utc);
            var count = (int)(new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc) - first).Divide(step);
            return [.. Enumerable.Range(0, count).Select(i => (first + step * i, lowest + i * 37 % 211 + 0.3))];
        }
    }
}
