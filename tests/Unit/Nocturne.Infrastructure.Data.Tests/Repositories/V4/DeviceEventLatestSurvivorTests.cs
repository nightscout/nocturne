using System.Data.Common;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The latest change of a kind is the newest record that survives the duplicate group of a change of that
/// kind: the change itself, or the record its copy was folded into, which may be of another kind, on another
/// device, and newer than every change of the kind. Each shape is read with and without a long history of
/// the kind behind it, and with and without many changes of another kind after it, so every route to the
/// answer is taken.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "DeviceEvent")]
public sealed partial class DeviceEventLatestSurvivorTests : IDisposable
{
    private const DeviceEventType Reservoir = DeviceEventType.ReservoirChange;
    private const DeviceEventType Insulin = DeviceEventType.InsulinChange;

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000007");
    private static readonly DateTime Origin = new(2026, 8, 1, 6, 0, 0, DateTimeKind.Utc);

    private readonly Statements _statements = new();
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly DeviceEventRepository _repository;

    public DeviceEventLatestSurvivorTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", _statements);
        _context = _db.CreateContext();
        _repository = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    public static TheoryData<bool, bool> Backgrounds => new()
    {
        { false, false },
        { true, false },
        { false, true },
        { true, true },
    };

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_newer_copy_survived_by_an_older_change_leaves_the_newest_change_the_latest(bool history, bool busy)
    {
        var latest = Change(Reservoir, 30);
        Group(Change(Reservoir, 20), Change(Reservoir, 40, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(latest);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_copy_survived_by_a_newer_change_of_another_kind_is_found_through_it(bool history, bool busy)
    {
        Change(Reservoir, 30);
        var survivor = Change(Insulin, 40);
        Group(survivor, Change(Reservoir, 10, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(survivor);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_copy_far_older_than_its_survivor_finds_it_though_it_is_newer_than_every_change_of_the_kind(bool history, bool busy)
    {
        Change(Reservoir, 30);
        var survivor = Change(Insulin, 50);
        Group(survivor, Change(Reservoir, -5000, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(survivor);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_survivor_after_the_bound_is_passed_over_for_the_next(bool history, bool busy)
    {
        Change(Reservoir, 30);
        Group(Change(Insulin, 50), Change(Reservoir, 10, copy: true));
        var survivor = Change(Insulin, 40);
        Group(survivor, Change(Reservoir, 5, copy: true));
        Background(history, busy);

        var latest = await _repository.GetLatestOfAnyTypeAsync([Reservoir], At(45));

        latest!.Id.Should().Be(survivor.Id);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_deleted_survivor_does_not_stand_for_its_copy(bool history, bool busy)
    {
        var latest = Change(Reservoir, 30);
        Group(Change(Insulin, 60, deleted: true), Change(Reservoir, 10, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(latest);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task Copies_newer_than_every_change_of_the_kind_are_found_through_their_survivors(bool history, bool busy)
    {
        var survivor = Change(Insulin, 40);
        Group(survivor, Change(Reservoir, 10, copy: true));
        Group(Change(Insulin, 35), Change(Reservoir, 20, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(survivor);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_change_of_another_kind_is_not_the_latest_unless_a_change_of_the_kind_is_its_copy(bool history, bool busy)
    {
        var latest = Change(Reservoir, 30);
        Change(Insulin, 50);
        Group(Change(Insulin, 55), Change(Insulin, 45, copy: true));
        Background(history, busy);

        await LatestShouldBeAsync(latest);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task A_read_for_one_device_finds_a_survivor_on_another_but_no_change_of_another(bool history, bool busy)
    {
        var pump = Device();
        Change(Reservoir, 30, device: pump);
        Change(Reservoir, 45, device: Device());
        var survivor = Change(Insulin, 40);
        Group(survivor, Change(Reservoir, 10, copy: true, device: pump));
        Background(history, busy);

        var latest = await _repository.GetLatestByEventTypesAsync([Reservoir], pump, null);

        latest!.Id.Should().Be(survivor.Id);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public async Task Changes_tied_on_the_newest_time_are_each_the_latest(bool history, bool busy)
    {
        var first = Change(Reservoir, 30);
        var survivor = Change(Insulin, 30);
        Group(survivor, Change(Reservoir, 10, copy: true));
        Background(history, busy);

        new[] { first.Id, survivor.Id }.Should().Contain((await _repository.GetLatestByEventTypesAsync([Reservoir], null, null))!.Id);
        new[] { first.Id, survivor.Id }.Should().Contain((await _repository.GetLatestOfAnyTypeAsync([Reservoir], null))!.Id);
    }

    [Fact]
    public async Task A_survivor_at_the_bound_is_kept()
    {
        Change(Reservoir, 30);
        var survivor = Change(Insulin, 45);
        Group(survivor, Change(Reservoir, 10, copy: true));

        (await _repository.GetLatestOfAnyTypeAsync([Reservoir], At(45)))!.Id.Should().Be(survivor.Id);
    }

    [Fact]
    public async Task A_long_history_reads_and_sends_only_the_ids_since_its_newest_change()
    {
        var latest = Change(Reservoir, 30);
        Background(history: true, busy: false);
        _statements.Reset();

        await LatestShouldBeAsync(latest);

        _statements.MostIdsSent.Should().BeLessThanOrEqualTo(1, "only the newest change is a record from its own time on");
        _statements.MostReads.Should().BeLessThanOrEqualTo(1 + 1, "only the newest change is a record from its own time on");
    }

    [Fact]
    public async Task A_rare_kind_among_many_later_changes_reads_and_sends_only_its_own_ids()
    {
        var latest = Change(Reservoir, 30);
        Change(Reservoir, 20);
        Background(history: false, busy: true);
        _statements.Reset();

        await LatestShouldBeAsync(latest);

        _statements.MostIdsSent.Should().BeLessThanOrEqualTo(2, "the kind holds two changes, against sixty records since its newest");
        _statements.MostReads.Should().BeLessThanOrEqualTo(2 + 1, "the kind holds two changes, against sixty records since its newest");
    }

    [Fact]
    public async Task Records_stamped_with_the_newest_change_count_among_those_since_it()
    {
        var latest = Change(Reservoir, 30);
        Change(Reservoir, 20);
        Change(DeviceEventType.PumpSuspend, 30);
        Change(DeviceEventType.PumpSuspend, 30);
        _statements.Reset();

        await LatestShouldBeAsync(latest);

        _statements.MostIdsSent.Should().BeLessThanOrEqualTo(2, "the kind holds two changes, against three records from its newest on");
        _statements.MostReads.Should().BeLessThanOrEqualTo(2 + 1, "the kind holds two changes, against three records from its newest on");
    }

    [Fact]
    public async Task No_change_of_the_kind_reads_as_none()
    {
        Background(history: false, busy: true);

        (await _repository.GetLatestByEventTypesAsync([Reservoir], null, null)).Should().BeNull();
        (await _repository.GetLatestOfAnyTypeAsync([Reservoir], null)).Should().BeNull();
    }

    private async Task LatestShouldBeAsync(DeviceEventEntity expected)
    {
        (await _repository.GetLatestByEventTypesAsync([Reservoir], null, null))!.Id.Should().Be(expected.Id);
        (await _repository.GetLatestOfAnyTypeAsync([Reservoir], null))!.Id.Should().Be(expected.Id);
    }

    /// <summary>
    /// With <paramref name="history"/>, forty reservoir changes a week and more before the shape, each with a
    /// copy; with <paramref name="busy"/>, sixty pump suspends after it.
    /// </summary>
    private void Background(bool history, bool busy)
    {
        for (var i = 0; history && i < 40; i++)
            Group(Change(Reservoir, -10_080 - 60 * i), Change(Reservoir, -10_079 - 60 * i, copy: true));
        for (var i = 0; busy && i < 60; i++)
            Change(DeviceEventType.PumpSuspend, 100 + i);
    }

    private static DateTime At(int minutes) => Origin.AddMinutes(minutes);

    private DeviceEventEntity Change(
        DeviceEventType kind, int minutes, bool copy = false, bool deleted = false, Guid? device = null)
    {
        var entity = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = At(minutes),
            EventType = kind.ToString(),
            DataSource = copy ? "nightscout-connector" : "glooko-connector",
            IsDuplicate = copy,
            PatientDeviceId = device,
            DeletedAt = deleted ? At(minutes) : null,
        };
        _context.DeviceEvents.Add(entity);
        _context.SaveChanges();
        if (copy)
            _context.DeviceEvents.IgnoreQueryFilters().Where(e => e.Id == entity.Id).ExecuteUpdate(e => e.SetProperty(d => d.IsDuplicate, true));
        return entity;
    }

    private Guid Device()
    {
        var id = Guid.NewGuid();
        _context.PatientDevices.Add(new PatientDeviceEntity
        {
            Id = id,
            TenantId = TenantId,
            DeviceCategory = "InsulinPump",
            Manufacturer = "Test",
            Model = "Pump",
            IsCurrent = true,
        });
        _context.SaveChanges();
        return id;
    }

    /// <summary>
    /// The most record ids one statement has sent, the tenant's own id aside, and the most reads of one statement's
    /// rows, which count the read that finds no row left as one.
    /// </summary>
    private sealed partial class Statements : DbCommandInterceptor
    {
        public int MostIdsSent { get; private set; }

        public int MostReads { get; private set; }

        public void Reset() => (MostIdsSent, MostReads) = (0, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var sent = command.Parameters.Cast<DbParameter>().Sum(p => p.Value switch
            {
                Guid id => id == TenantId ? 0 : 1,
                string text => Id().Matches(text).Count(m => Guid.Parse(m.Value) != TenantId),
                _ => 0,
            });
            MostIdsSent = Math.Max(MostIdsSent, sent);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            MostReads = Math.Max(MostReads, eventData.ReadCount);
            return result;
        }

        [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase)]
        private static partial Regex Id();
    }

    /// <summary>Links <paramref name="primary"/> and <paramref name="copies"/> into one duplicate group.</summary>
    private void Group(DeviceEventEntity primary, params DeviceEventEntity[] copies)
    {
        var canonical = Guid.NewGuid();
        foreach (var member in copies.Prepend(primary))
        {
            _context.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                CanonicalId = canonical,
                RecordType = "deviceevent",
                RecordId = member.Id,
                DataSource = member.DataSource!,
                IsPrimary = member == primary,
            });
        }

        _context.SaveChanges();
    }
}
