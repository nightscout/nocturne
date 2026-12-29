using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="TenantAlertSettingsRepository"/> over an InMemory store: that the settings write
/// and the manual toggle commit as one save, announced together after it.
/// </summary>
[Trait("Category", "Unit")]
public class TenantAlertSettingsRepositoryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 9, 0, 0, TimeSpan.Zero);
    private static readonly TenantAlertSettingsSnapshot Settings =
        new(true, new TimeOnly(22, 0), new TimeOnly(7, 0));

    private readonly string _store = $"tenant_alert_settings_repo_{Guid.NewGuid()}";
    private readonly FakeTimeProvider _clock = new(Now);

    private DbContextOptionsBuilder<NocturneDbContext> Options() => new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(_store)
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));

    private NocturneDbContext Db(DbContextOptions<NocturneDbContext>? options = null) =>
        new(options ?? Options().Options) { TenantId = Tenant };

    private DateTime At(double hours) => Now.UtcDateTime.AddHours(hours);

    [Fact]
    public async Task TheSettingsWriteAndTheManualToggleAreStored()
    {
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db()), _clock);

        await repo.UpdateAsync(Settings, new ManualDndToggle(true, At(3)), default);

        await using var db = Db();
        var settings = await db.TenantAlertSettings.SingleAsync();
        settings.DndScheduleEnabled.Should().BeTrue();
        settings.DndScheduleStart.Should().Be(new TimeOnly(22, 0));
        settings.UpdatedAt.Should().Be(Now.UtcDateTime);
        (await db.DndWindows.SingleAsync()).EndsAt.Should().Be(At(3));

        (await repo.GetOrCreateAsync(default)).Should().Be(Settings);
    }

    [Fact]
    public async Task AFailedSettingsSaveStoresNoManualWindow()
    {
        var failing = Options().AddInterceptors(new RefuseSettingsSave()).Options;
        var changes = new RecordingRecordChanges();
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db(failing)), _clock, changes);

        var update = () => repo.UpdateAsync(Settings, new ManualDndToggle(true, At(3)), default);

        await update.Should().ThrowAsync<InvalidOperationException>();
        changes.Batches.Should().BeEmpty();
        await using var db = Db();
        (await db.DndWindows.CountAsync()).Should().Be(0, "the window and the settings row share one save");
        (await db.TenantAlertSettings.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TheSettingsWriteIsAnnouncedWithItsManualWindowOnceSaved()
    {
        var changes = new ReadAtPublishRecordChanges<int>(async () =>
        {
            await using var db = Db();
            return await db.DndWindows.CountAsync() + await db.TenantAlertSettings.CountAsync();
        });
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db()), _clock, changes);

        await repo.UpdateAsync(Settings, new ManualDndToggle(true, At(3)), default);

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().BeEquivalentTo([typeof(TenantAlertSettingsSnapshot), typeof(DndWindowRecord)]);
        published.Read.Should().Be(2, "the settings row and the window are saved before they are announced");
    }

    [Fact]
    public async Task OnlyTheReadThatCreatesTheSettingsRowAnnouncesIt()
    {
        var changes = new RecordingRecordChanges();
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db()), _clock, changes);

        await repo.GetOrCreateAsync(default);
        await repo.GetOrCreateAsync(default);

        changes.Changes.Select(c => c.RecordType).Should().Equal(typeof(TenantAlertSettingsSnapshot));
    }

    [Fact]
    public async Task AReadThatLosesTheCreateRaceReturnsTheRowTheWinnerCreated()
    {
        var changes = new RecordingRecordChanges();
        var losing = Options().AddInterceptors(new LoseCreateRace(() => Db(), Settings)).Options;
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db(losing)), _clock, changes);

        var read = await repo.GetOrCreateAsync(default);

        read.Should().Be(Settings);
        changes.Changes.Should().BeEmpty("the read that lost the race created nothing");
        await using var db = Db();
        (await db.TenantAlertSettings.CountAsync()).Should().Be(1);
    }

    /// <summary>
    /// Where an alert goes when the relay does not deliver is stored for a tenant with no settings row
    /// yet, and later beside the Do Not Disturb schedule, in the one row a tenant has.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRelayFallbackChannelsAreStoredInTheTenantsOneRow(bool hasSettings)
    {
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db()), _clock);
        if (hasSettings)
            await repo.UpdateAsync(Settings, null, default);
        RelayFallbackChannel[] first = [new(ChannelType.Webhook, "https://example.test/first")];
        RelayFallbackChannel[] second = [new(ChannelType.Webhook, "https://example.test/second")];

        await repo.ChangeRelayFallbackChannelsAsync(null, (_, _) => first, default);
        (await repo.GetRelayFallbackChannelsAsync(default)).Should().Equal(first);
        await repo.ChangeRelayFallbackChannelsAsync(null, (_, _) => second, default);
        (await repo.GetRelayFallbackChannelsAsync(default)).Should().Equal(second);

        await using var db = Db();
        (await db.TenantAlertSettings.CountAsync()).Should().Be(1);
        (await repo.GetAsync(default)).Should().Be(hasSettings ? Settings : TenantAlertSettingsSnapshot.Empty);
    }

    /// <summary>A tenant that chose no fallback channel has none, which leaves the alert to its owners.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATenantThatSetNoRelayFallbackChannelsHasNone(bool hasSettings)
    {
        var repo = new TenantAlertSettingsRepository(new TestNocturneDbContextFactory(Db()), _clock);
        if (hasSettings)
            await repo.UpdateAsync(Settings, null, default);

        (await repo.GetRelayFallbackChannelsAsync(default)).Should().BeEmpty();
    }

    /// <summary>Stores a concurrent read's row, then refuses this save as the unique index would.</summary>
    private sealed class LoseCreateRace(Func<NocturneDbContext> other, TenantAlertSettingsSnapshot winner)
        : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!eventData.Context!.ChangeTracker.Entries<TenantAlertSettingsEntity>().Any())
                return await base.SavingChangesAsync(eventData, result, ct);

            await using (var db = other())
            {
                db.TenantAlertSettings.Add(new TenantAlertSettingsEntity
                {
                    TenantId = Tenant,
                    DndScheduleEnabled = winner.DndScheduleEnabled,
                    DndScheduleStart = winner.DndScheduleStart,
                    DndScheduleEnd = winner.DndScheduleEnd,
                });
                await db.SaveChangesAsync(ct);
            }

            throw new DbUpdateException(
                "duplicate",
                new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        }
    }

    private sealed class RefuseSettingsSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            eventData.Context!.ChangeTracker.Entries<TenantAlertSettingsEntity>().Any()
                ? throw new InvalidOperationException("settings save refused")
                : base.SavingChangesAsync(eventData, result, ct);
    }
}
