using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertShowingServiceTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Tv = Guid.CreateVersion7();
    private static readonly Guid Companion = Guid.CreateVersion7();
    private static readonly Guid Open = Guid.CreateVersion7();
    private static readonly Guid Over = Guid.CreateVersion7();
    private static readonly Guid TestFire = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 12, 29, 3, 0, 0, DateTimeKind.Utc);

    private readonly DbContextOptions<NocturneDbContext> _options =
        new DbContextOptionsBuilder<NocturneDbContext>().UseInMemoryDatabase($"alert_showings_{Guid.NewGuid()}").Options;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly AlertShowingService _service;

    public AlertShowingServiceTests()
    {
        using var db = Context();
        foreach (var (id, endedAt) in new[] { (Open, (DateTime?)null), (Over, Now.AddMinutes(-1)), (TestFire, Now.AddMinutes(1)) })
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = id, TenantId = Tenant, AlertRuleId = Guid.CreateVersion7(), StartedAt = Now.AddMinutes(-5), EndedAt = endedAt,
            });
        foreach (var (id, kind) in new[] { (Tv, DeviceKinds.Tv), (Companion, DeviceKinds.Companion) })
            db.ClientDevices.Add(new ClientDeviceEntity
            {
                Id = id, TenantId = Tenant, SubjectId = Owner, InstallId = kind, Kind = kind, Label = "Living room",
            });
        db.SaveChanges();
        var contexts = TestDbContextFactory.ForOptions(_options, Tenant);
        _service = new AlertShowingService(contexts, _clock);
    }

    private NocturneDbContext Context() => new(_options) { TenantId = Tenant };

    private Task<bool> ShownAsync(bool sound, Guid? device = null, Guid? subject = null, Guid? excursion = null) =>
        _service.RecordShownAsync(device ?? Tv, subject ?? Owner, excursion ?? Open, sound, CancellationToken.None);

    [Fact]
    public async Task A_screen_that_shows_an_alert_again_keeps_the_first_time_and_the_sound_it_played()
    {
        foreach (var sound in new[] { false, true, false })
        {
            (await ShownAsync(sound)).Should().BeTrue();
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        await using var db = Context();
        (await AlertShowingService.ReadAsync(db, [Open], CancellationToken.None))[Open]
            .Should().Equal(new AlertShowing(Tv, "Living room", Now, SoundPlayed: true));
    }

    [Fact]
    public async Task Only_the_owners_own_screen_reports_and_only_on_an_alert_that_is_not_over()
    {
        (await ShownAsync(false, device: Companion)).Should().BeFalse();
        (await ShownAsync(false, subject: Guid.CreateVersion7())).Should().BeFalse();
        (await ShownAsync(false, excursion: Over)).Should().BeFalse();
        (await ShownAsync(false, excursion: Guid.CreateVersion7())).Should().BeFalse();
        (await _service.RecordSeenAsync(Companion, Owner, Open, CancellationToken.None)).Should().BeFalse();
        (await _service.RecordSeenAsync(Tv, Guid.CreateVersion7(), Open, CancellationToken.None)).Should().BeFalse();

        await using (var db = Context())
        {
            (await db.AlertShowings.CountAsync()).Should().Be(0);
        }

        (await ShownAsync(false, excursion: TestFire)).Should().BeTrue("a test alert stays open for a short time");
    }

    [Fact]
    public async Task An_alert_hidden_on_a_screen_reads_as_seen_there_at_the_first_time_and_not_as_seen_by_its_owner()
    {
        (await _service.RecordSeenAsync(Tv, Owner, Open, CancellationToken.None)).Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.RecordSeenAsync(Tv, Owner, Open, CancellationToken.None);
        await ShownAsync(true);

        await using var db = Context();
        (await AlertShowingService.ReadAsync(db, [Open], CancellationToken.None))[Open]
            .Should().Equal(new AlertShowing(Tv, "Living room", Now, SoundPlayed: true));
        (await AlertReceiptService.ReadAsync(db, [Open], new AlertActor(AlertActorKind.Member, Owner, null), CancellationToken.None))[Open]
            .Should().BeEmpty();
        (await AlertReceiptService.ReadAsync(db, [Open], onlyFor: null, CancellationToken.None))[Open]
            .Should().Equal(new AlertReceipt(AlertActorKind.Screen, Tv, "Living room", Now));
        (await db.AlertExcursions.SingleAsync(e => e.Id == Open)).AcknowledgedAt.Should().BeNull();
    }
}
