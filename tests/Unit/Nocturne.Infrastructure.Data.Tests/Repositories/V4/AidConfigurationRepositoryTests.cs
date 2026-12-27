using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// <see cref="AidConfigurationRepository"/> on PostgreSQL under the runtime role and Row Level Security. A letter is a
/// configuration, a number the hour it was reported or ran.
/// </summary>
[Trait("Category", "Integration")]
public class AidConfigurationRepositoryTests(AidConfigurationRepositoryTests.Database database)
    : IClassFixture<AidConfigurationRepositoryTests.Database>
{
    public sealed class Database() : MigratedDatabase("aid_configuration_repo");

    private static readonly DateTime Origin = DateTime.UtcNow.Date.AddDays(-30);
    private static readonly DateTime Now = Origin.AddHours(100);

    [Theory]
    [InlineData("A1 A2 A3", "A1-3")]
    [InlineData("A1 A2 B3 B4", "A1-2|3 B3-4")]
    [InlineData("A1 B2 A3", "A1-1|2 B2-2|3 A3-3")]
    [InlineData("A3 A2 A1", "A1-3")]
    [InlineData("B4 B3 A2 A1", "A1-2|3 B3-4")]
    [InlineData("A1 B9 A3", "A1-3|9 B9-9")]
    [InlineData("A1 B9 B3", "A1-1|3 B3-9")]
    [InlineData("A1 B9 C5", "A1-1|5 C5-5|9 B9-9")]
    [InlineData("A5 B1", "B1-1|5 A5-5")]
    [InlineData("A1 A1 B1", "A1-1")]
    [InlineData("A1 A5 B5", "A1-5")]
    [InlineData("A1 A9 B5", "A1-1|5 B5-5|9 A9-9")]
    [InlineData("A1 A9 B5 A3 A7 B4 B6", "A1-3|4 B4-6|7 A7-9")]
    [InlineData("A1 B200 B300", "A1-1|100 B100-100")]
    [InlineData("A1 A25", "A1-25")]
    [InlineData("A1 A26", "A1-1|26 A26-26")]
    [InlineData("A26 A1", "A1-1|26 A26-26")]
    [InlineData("A1 A40 A20", "A1-40")]
    [InlineData("A1 A40 B60 A20 B50", "A1-40|50 B50-60")]
    [InlineData("A90 A1 A2 A3 B5 A8", "A1-3|5 B5-5|8 A8-8|90 A90-90")]
    [InlineData("A1 A20 A40 A60 A80 B41 A40 A42", "A1-40|41 B41-41|42 A42-80")]
    public async Task The_history_holds_one_period_per_change_in_whatever_order_the_reports_come(string reports, string expected)
    {
        var (singly, together) = (await TenantAsync(), await TenantAsync());

        foreach (var report in Reports(reports))
            await Repository(singly).RecordAsync([report]);
        (await HistoryAsync(singly)).Should().Be(expected);

        foreach (var report in Reports(reports))
            await Repository(singly).RecordAsync([report]);
        (await HistoryAsync(singly)).Should().Be(expected, "a report sent again changes nothing");

        await Repository(together).RecordAsync([.. Reports("A1 A2 B3 B4 A5")]);
        (await HistoryAsync(together)).Should().Be("A1-2|3 B3-4|5 A5-5");
    }

    [Fact]
    public async Task Everything_an_app_reported_reads_back()
    {
        var tenant = await TenantAsync();
        var configuration = new AidConfiguration
        {
            Version = "3.4.0",
            ApsPlugin = "SMB",
            SensitivityPlugin = "2",
            InsulinPlugin = "5",
            SmoothingPlugin = "Avg",
            Pump = "Dash",
            Settings = Settings("""{"use_smb":true,"openapsmb_max_iob":3.50}"""),
        };

        await Repository(tenant).RecordAsync([new(Origin, AidConfigurationSource.SettingsDocument, "AAPS", configuration)]);

        var period = (await Repository(tenant).GetOverlappingAsync(Origin, Now, 10)).Should().ContainSingle().Subject;
        period.Should().Be(new AidConfigurationPeriod(
            Origin, Origin, null, AidConfigurationSource.SettingsDocument, "AAPS", configuration));
    }

    [Theory]
    [InlineData("""{"a":1.0,"b":true}""", """{"b":true,"a":1}""", 1)]
    [InlineData("""{"a":1.0}""", """{"a":1.1}""", 2)]
    [InlineData("""{"a":1}""", """{"a":1,"b":1}""", 2)]
    [InlineData("""{"a":1}""", """{"b":1}""", 2)]
    public async Task Settings_are_compared_by_value(string first, string second, int periods)
    {
        var tenant = await TenantAsync();

        await Repository(tenant).RecordAsync([Report(1, new() { Settings = Settings(first) })]);
        await Repository(tenant).RecordAsync([Report(2, new() { Settings = Settings(second) })]);

        (await Repository(tenant).GetOverlappingAsync(Origin, Now, 10)).Should().HaveCount(periods);
    }

    [Fact]
    public async Task A_late_report_leaves_known_what_was_surely_confirmed_and_reports_sent_again_give_back_the_rest()
    {
        var tenant = await TenantAsync();
        await Repository(tenant).RecordAsync([.. Reports("A1 A20 A40 A60 A80")]);

        await Repository(tenant).RecordAsync([.. Reports("B41")]);
        (await HistoryAsync(tenant)).Should().Be("A1-17|41 B41-41|65 A65-80", "some report lies within a day of the split on either side");

        await Repository(tenant).RecordAsync([.. Reports("A20 A40 A60 A80")]);
        (await HistoryAsync(tenant)).Should().Be("A1-40|41 B41-41|60 A60-80");
    }

    [Fact]
    public async Task A_document_confirms_the_time_up_to_the_next_one()
    {
        var tenant = await TenantAsync();
        foreach (var hour in new[] { 1, 90 })
            await Repository(tenant).RecordAsync([Report(hour, new() { ApsPlugin = "A" }) with { Source = AidConfigurationSource.SettingsDocument }]);

        (await HistoryAsync(tenant)).Should().Be("A1-90");
        await Repository(tenant).RecordAsync([.. Reports("B40")]);
        (await HistoryAsync(tenant)).Should().Be("A1-1|40 B40-40|90 A90-90");
    }

    [Fact]
    public async Task A_change_of_any_part_is_a_change()
    {
        var tenant = await TenantAsync();
        AidConfiguration[] changes =
        [
            new() { Version = "x" }, new() { ApsPlugin = "x" }, new() { SensitivityPlugin = "x" }, new() { InsulinPlugin = "x" },
            new() { SmoothingPlugin = "x" }, new() { Pump = "x" },
        ];

        await Repository(tenant).RecordAsync([.. changes.Select((c, i) => Report(i, c))]);

        (await Repository(tenant).GetOverlappingAsync(Origin, Now, 10)).Select(p => p.Configuration).Should().Equal(changes);
    }

    [Theory]
    [InlineData(4, 6, 10, "B3-5|6 C6-6")]
    [InlineData(6, 9, 10, "C6-6")]
    [InlineData(0, 2, 10, "A1-2|3")]
    [InlineData(0, 0, 10, "")]
    [InlineData(0, 9, 2, "B3-5|6 C6-6")]
    public async Task A_window_reads_the_periods_that_ran_in_it_and_the_newest_of_too_many(int from, int to, int limit, string expected)
    {
        var tenant = await TenantAsync();
        await Repository(tenant).RecordAsync([.. Reports("A1 A2 B3 B5 C6")]);

        Text(await Repository(tenant).GetOverlappingAsync(At(from), At(to), limit)).Should().Be(expected);
    }

    [Fact]
    public async Task A_write_waits_for_the_one_before_it_and_no_other_tenant_does()
    {
        var (tenant, other) = (await TenantAsync(), await TenantAsync());
        await using var holder = TestContexts.Context(database.AppConnectionString, tenant, []);
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await holder.LockForTransactionAsync(AidConfigurationRepository.WriteLockClass, tenant);

        var write = Repository(tenant).RecordAsync([.. Reports("A1")]);
        await Repository(other).RecordAsync([.. Reports("A1")]);
        await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(1)));

        write.IsCompleted.Should().BeFalse("two writes that fold the same periods at once would each miss the other's");
        await transaction.RollbackAsync();
        await write;
        (await HistoryAsync(tenant)).Should().Be("A1-1");
    }

    [Fact]
    public async Task Another_tenant_reads_and_changes_nothing()
    {
        var (tenant, other) = (await TenantAsync(), await TenantAsync());
        await Repository(tenant).RecordAsync([.. Reports("A1 A9")]);

        (await Repository(tenant).AnyAsync(), await Repository(other).AnyAsync()).Should().Be((true, false));

        await Repository(other).RecordAsync([.. Reports("B5")]);

        (await HistoryAsync(tenant)).Should().Be("A1-9");
        (await HistoryAsync(other)).Should().Be("B5-5");
    }

    [Fact]
    public async Task A_limited_uploader_adds_to_the_history_it_may_not_read()
    {
        var tenant = await TenantAsync();
        await Repository(tenant).RecordAsync([.. Reports("A1 B5 C9")]);
        var clamp = new CategoryReadContext();
        clamp.ClampMemberHistory();

        await Repository(tenant, clamp).RecordAsync([.. Reports("A3 D7")]);

        (await HistoryAsync(tenant)).Should().Be("A1-3|5 B5-5|7 D7-7|9 C9-9");
        Text(await Repository(tenant, clamp).GetOverlappingAsync(Origin, Now, 10))
            .Should().Be("C9-9", "the others ended more than 24 hours ago");
    }

    [Fact]
    public async Task A_share_link_reads_none()
    {
        var tenant = await TenantAsync();
        await Repository(tenant).RecordAsync([.. Reports("A1")]);
        var share = new CategoryReadContext();
        share.MarkShare();
        share.SetVisibleCategories("devices.read,treatments.read,glucose.read");
        share.SetFullHistory(true);

        (await Repository(tenant, share).GetOverlappingAsync(Origin, Now, 10)).Should().BeEmpty();
    }

    private static DateTime At(int hour) => Origin.AddHours(hour);

    private static AidConfigurationObservation Report(int hour, AidConfiguration configuration) =>
        new(At(hour), AidConfigurationSource.DeviceStatus, "AAPS", configuration);

    private static IEnumerable<AidConfigurationObservation> Reports(string reports) =>
        reports.Split(' ').Select(r => Report(int.Parse(r[1..]), new AidConfiguration { ApsPlugin = r[..1] }));

    private static Dictionary<string, JsonElement> Settings(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private async Task<string> HistoryAsync(Guid tenant) =>
        Text(await Repository(tenant).GetOverlappingAsync(DateTime.UnixEpoch, DateTime.UtcNow, 100));

    private static string Text(IEnumerable<AidConfigurationPeriod> periods) =>
        string.Join(' ', periods.Select(p =>
            $"{p.Configuration.ApsPlugin}{Hour(p.Start)}-{Hour(p.LastSeen)}{(p.End is { } end ? $"|{Hour(end)}" : "")}"));

    private static int Hour(DateTime at) => (int)(at - Origin).TotalHours;

    private AidConfigurationRepository Repository(Guid tenant, CategoryReadContext? reader = null) =>
        new(new SuppliedContextFactory(() =>
        {
            var db = TestContexts.Context(database.AppConnectionString, tenant, []);
            if (reader is not null)
                db.ReadingFrom(reader: reader);
            db.Clock = new FakeTimeProvider(new DateTimeOffset(Now));
            return db;
        }));

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"aid-{tenant:N}", "aid-configuration-test");
        return tenant;
    }
}
