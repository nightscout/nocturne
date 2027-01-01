using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Timezones;
using Nocturne.Core.Models.Timezones;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Timezones;

[Trait("Category", "Unit")]
public class TimezoneTimelineServiceTests : IDisposable
{
    private readonly NocturneDbContext _db;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 4, 12, 3, 30, 0, TimeSpan.Zero));
    private readonly ListLogger<TimezoneTimelineService> _log = new();
    private readonly TimezoneTimelineService _service;

    public TimezoneTimelineServiceTests()
    {
        var tenantId = Guid.CreateVersion7();
        _db = TestDbContextFactory.CreateInMemoryContext();
        _db.TenantId = tenantId;

        var accessor = SettableTenantAccessor.Resolved(tenantId, "test", "Test");

        _service = new TimezoneTimelineService(
            _db.AsFactory(), accessor, _clock, _log);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task EnsureOrigin_StampsTheOriginWithTheClock()
    {
        (await _service.EnsureOriginAsync("America/New_York")).Should().BeTrue();

        var origin = await _db.TimezoneTimeline.SingleAsync();
        origin.CreatedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
        origin.UpdatedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    [Theory]
    [InlineData("Not/AZone")]
    [InlineData("GMT+99")]
    [InlineData(" ")]
    public async Task EnsureOrigin_RefusesAZoneThatNamesNone(string zone)
    {
        (await _service.EnsureOriginAsync(zone)).Should().BeFalse();

        (await _db.TimezoneTimeline.AnyAsync()).Should().BeFalse();
        _log.Warnings.Should().HaveCount(string.IsNullOrWhiteSpace(zone) ? 0 : 1);
        (await _service.EnsureOriginAsync("America/New_York")).Should().BeTrue();
    }

    [Theory]
    [InlineData(" Europe/Berlin ", "Europe/Berlin")]
    [InlineData("ETC/GMT-2", "Etc/GMT-2")]
    [InlineData("AUS Eastern Standard Time", "Australia/Sydney")]
    public async Task EnsureOrigin_StoresTheIanaIdOfTheZone(string sent, string stored)
    {
        (await _service.EnsureOriginAsync(sent)).Should().BeTrue();

        (await _db.TimezoneTimeline.SingleAsync()).Timezone.Should().Be(stored);
    }

    [Fact]
    public async Task EnsureOrigin_SaysNothingOfAnUnknownZone_WhenTheTimelineHasEntries()
    {
        await _service.EnsureOriginAsync("America/New_York");

        (await _service.EnsureOriginAsync("Not/AZone")).Should().BeFalse();

        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task AGuessedOrigin_KeepsTheOtherZone_UntilAnUpdateConfirmsOne()
    {
        (await _service.EnsureGuessedOriginAsync("Australia/Sydney", "Australia/Brisbane")).Should().BeTrue();
        (await _service.EnsureGuessedOriginAsync("Australia/Adelaide", "Australia/Darwin")).Should().BeFalse();
        var guess = (await _service.GetTimelineAsync()).Single();
        guess.Timezone.Should().Be("Australia/Sydney");
        guess.AlternativeTimezone.Should().Be("Australia/Brisbane");
        guess.ConfirmedAt.Should().BeNull();

        await _service.UpsertAsync(new TimezoneTimelineEntry
        {
            EffectiveFrom = new DateTime(2026, 3, 1),
            Timezone = "Asia/Tokyo",
        });
        var withTrip = await _service.GetTimelineAsync();
        withTrip[0].AlternativeTimezone.Should().Be("Australia/Brisbane");
        withTrip[1].ConfirmedAt.Should().BeNull("a source can add an entry too");

        await _service.UpsertAsync(new TimezoneTimelineEntry
        {
            Id = guess.Id,
            EffectiveFrom = guess.EffectiveFrom,
            Timezone = "Australia/Sydney",
            ConfirmedAt = _clock.GetUtcNow().UtcDateTime,
        });
        var confirmed = (await _service.GetTimelineAsync())[0];
        confirmed.AlternativeTimezone.Should().BeNull();
        confirmed.ConfirmedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task UpsertingAnExistingEntry_MovesItsCurrentZoneAndStampsUpdatedAtOnly()
    {
        await _service.EnsureOriginAsync("America/New_York");
        var created = _clock.GetUtcNow().UtcDateTime;
        var origin = (await _service.GetTimelineAsync()).Single();
        _clock.Advance(TimeSpan.FromHours(5));

        var updated = await _service.UpsertAsync(new TimezoneTimelineEntry
        {
            Id = origin.Id,
            EffectiveFrom = origin.EffectiveFrom,
            Timezone = "Australia/Sydney",
        });

        updated.Timezone.Should().Be("Australia/Sydney");
        updated.UpdatedAt.Should().Be(created.AddHours(5));
        updated.CreatedAt.Should().Be(created);
    }
}
