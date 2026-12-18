using System.Globalization;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>Who asks for the story.</summary>
/// <param name="SubjectId">Null for a caller with no subject.</param>
/// <param name="Scopes">The scopes granted on the request.</param>
/// <param name="HasAccount">
/// A signed-in member or their credential rather than a share or a guest link, so may see who else has access.
/// </param>
/// <param name="HistoryClamped">The caller may read only the last 24 hours, so gets no year.</param>
public sealed record WrappedCaller(Guid? SubjectId, IReadOnlySet<string> Scopes, bool HasAccount, bool HistoryClamped);

public interface IWrappedService
{
    Task<WrappedAvailability> GetAvailabilityAsync(WrappedCaller caller, CancellationToken ct);

    /// <summary>The story of <paramref name="year"/>, or a story that carries only the reason there is none.</summary>
    Task<WrappedStory> GetStoryAsync(int year, WrappedCaller caller, CancellationToken ct);
}

/// <summary>
/// The year in review: the window check, the refusals, the reads, the calculators and the composition, cached per
/// tenant, reader partition and caller for <see cref="WrappedLimits.StoryLifetime"/>.
/// </summary>
/// <remarks>
/// A public share and a history-clamped reader get no story: it is a year of data, and a share is not the person.
/// The unit is the tenant's display unit (<see cref="ITenantGlucoseUnits"/>), and the clock and region are the
/// caller's own display preferences, else the tenant's, as <c>ReportRenderer</c> reads them. The cache key names
/// everything the story is computed from beyond the partition's rows (<see cref="StoryKey"/>). Whether the window has
/// enough data depends only on the rows, so it is kept per tenant, partition, zone and local date
/// (<see cref="WrappedLimits.AvailabilityLifetime"/>).
/// </remarks>
public sealed class WrappedService(
    WrappedCalendar calendar,
    TenantClockResolver tenantClock,
    ICategoryReadContext readContext,
    ITenantGlucoseUnits glucoseUnits,
    ITenantAppearanceReader appearance,
    ITenantAccessor tenant,
    ISubjectRepository subjects,
    ITenantCache cache,
    WrappedDataReader reader) : IWrappedService
{
    public async Task<WrappedAvailability> GetAvailabilityAsync(WrappedCaller caller, CancellationToken ct)
    {
        var zone = (await tenantClock.ResolveAsync(ct)).Zone;
        var opening = Opening(zone);
        WrappedAvailability Result(WrappedUnavailableReason? reason) =>
            new(reason is null, opening.Year, opening.Final, opening.From, opening.To, opening.OpensOn, opening.ClosesOn, reason);

        if (Refusal(caller) is { } refused)
            return Result(refused);
        if (!opening.Open)
            return Result(WrappedUnavailableReason.NotInWindow);
        if (zone is null)
            return Result(WrappedUnavailableReason.NoTimeZone);

        var key = string.Join(':', WrappedLimits.CacheFamily, "data", ZoneIdOf(zone), PeriodKey(opening), DateKey(calendar.Today(zone)));
        var check = await cache.GetOrSetAsync(
            key,
            async () =>
            {
                var (fromUtc, toUtc) = opening.Instants(zone, calendar.UtcNow);
                var window = new WrappedWindow(opening.From, opening.To);
                return new WrappedDataCheck(await reader.HasEnoughDataAsync(fromUtc, toUtc, window, zone, ct));
            },
            WrappedLimits.AvailabilityLifetime,
            ct);
        return Result(check.Enough ? null : WrappedUnavailableReason.NotEnoughData);
    }

    /// <summary>
    /// The cache key of a story: everything it is computed from beyond the rows the reader partition sees. The
    /// subject seeds the picks and is left out of the crew, and the access bits decide which sources are read.
    /// </summary>
    public static string StoryKey(
        WrappedOpening opening, WrappedUnit unit, bool? hour12, string zoneId, DateOnly today, Guid subject, WrappedAccess access,
        string? region) =>
        string.Join(':',
            WrappedLimits.CacheFamily, "story", opening.Year.ToString(CultureInfo.InvariantCulture), PeriodKey(opening), unit,
            hour12 is { } twelve ? (twelve ? "12" : "24") : "-", zoneId, DateKey(today), subject.ToString("N"), access.Key,
            region ?? "-");

    /// <summary>
    /// The window as of today in <paramref name="zone"/>, or as of the UTC date without one, so a closed window says
    /// so before a missing zone does.
    /// </summary>
    private WrappedOpening Opening(TimeZoneInfo? zone) =>
        zone is null ? WrappedCalendar.On(DateOnly.FromDateTime(calendar.UtcNow)) : calendar.Now(zone);

    private static string DateKey(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>The dates the story covers, so a key kept from before the period changed is never read.</summary>
    private static string PeriodKey(WrappedOpening opening) => $"{DateKey(opening.From)}-{DateKey(opening.To)}";

    private static string ZoneIdOf(TimeZoneInfo zone) => TimeZoneHelper.ToIanaIdOrNull(zone.Id) ?? zone.Id;

    public async Task<WrappedStory> GetStoryAsync(int year, WrappedCaller caller, CancellationToken ct)
    {
        if (Refusal(caller) is { } refused)
            return Unavailable(year, refused);
        var zone = (await tenantClock.ResolveAsync(ct)).Zone;
        var opening = Opening(zone);
        if (!opening.Open || opening.Year != year)
            return Unavailable(year, WrappedUnavailableReason.NotInWindow);
        if (zone is null)
            return Unavailable(year, WrappedUnavailableReason.NoTimeZone);

        var unit = await glucoseUnits.UsesMmolAsync(ct) ? WrappedUnit.Mmol : WrappedUnit.Mgdl;
        var (hour12, region) = await PresentationAsync(caller, ct);
        var access = WrappedAccess.Of(caller.Scopes, caller.HasAccount);
        var subject = caller.SubjectId ?? Guid.Empty;
        var key = StoryKey(opening, unit, hour12, ZoneIdOf(zone), calendar.Today(zone), subject, access, region);

        return await cache.GetOrSetAsync(
            key,
            () => ComposeAsync(opening, zone, unit, hour12, region, access, caller.SubjectId, WrappedSeed.Of(tenant.TenantId, subject, year), ct),
            WrappedLimits.StoryLifetime,
            ct);
    }

    /// <summary>Why the caller gets no story whatever the date, or null.</summary>
    private WrappedUnavailableReason? Refusal(WrappedCaller caller)
    {
        if (readContext.IsShare)
            return WrappedUnavailableReason.PublicShare;
        if (caller.HistoryClamped)
            return WrappedUnavailableReason.HistoryLimited;
        return WrappedAccess.Of(caller.Scopes, caller.HasAccount).Glucose ? null : WrappedUnavailableReason.NoGlucoseAccess;
    }

    private static WrappedStory Unavailable(int year, WrappedUnavailableReason reason) => new() { Year = year, Reason = reason };

    /// <summary>The caller's clock and region, else the tenant's; null where neither chose.</summary>
    private async Task<(bool? Hour12, string? Region)> PresentationAsync(WrappedCaller caller, CancellationToken ct)
    {
        var look = await appearance.GetTenantAppearanceAsync(tenant.TenantId, ct);
        UserDisplayPreferences? own = null;
        if (caller.SubjectId is { } subjectId && await subjects.GetAsync(subjectId, ct) is { } record)
            own = UserDisplayPreferences.Deserialize(record.Preferences);
        var timeFormat = own?.TimeFormat ?? look.TimeFormat;
        var regionFormat = string.IsNullOrWhiteSpace(own?.RegionFormat) ? look.RegionFormat : own.RegionFormat;
        return (timeFormat is null ? null : timeFormat != "24", WrappedOtherFacts.RegionOfFormat(regionFormat));
    }

    private async Task<WrappedStory> ComposeAsync(
        WrappedOpening opening,
        TimeZoneInfo zone,
        WrappedUnit unit,
        bool? hour12,
        string? region,
        WrappedAccess access,
        Guid? viewer,
        int seed,
        CancellationToken ct)
    {
        var (fromUtc, toUtc) = opening.Instants(zone, calendar.UtcNow);
        var window = new WrappedWindow(opening.From, opening.To);
        var sources = await reader.ReadAsync(new WrappedReadRequest(fromUtc, toUtc, window, zone, access, viewer), ct);
        return Compose(new WrappedComputation(opening, window, zone, unit, hour12, region, seed, fromUtc, toUtc, sources));
    }

    /// <summary>The story of <paramref name="c"/>'s sources: every calculator, then the composer. Pure.</summary>
    public static WrappedStory Compose(WrappedComputation c)
    {
        var sources = c.Sources;
        var sleep = WrappedOtherFacts.SleepWindow(sources.Sleep, c.Zone);
        var glucose = WrappedGlucoseYear.Compute(
            sources.Glucose, c.Window, c.Zone, c.Unit == WrappedUnit.Mmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl, c.Seed, sleep);
        if (!WrappedGlucoseYear.HasEnoughData(glucose))
            return Unavailable(c.Opening.Year, WrappedUnavailableReason.NotEnoughData);

        var therapy = sources.Insulin is { } records ? WrappedTherapy.Calculate(TherapyInputs(c, records)) : null;
        var steps = sources.Steps is { } stepSamples ? WrappedOtherFacts.Steps(stepSamples, c.Window, c.Zone, c.Region) : null;
        var dailySteps = sources.Steps is { } samples ? WrappedOtherFacts.Rounded(WrappedOtherFacts.DailySteps(samples, c.Window, c.Zone)) : null;
        var fromMills = c.FromUtc.ToMills();
        var toMills = c.ToUtc.ToMills();

        var tz = ZoneIdOf(c.Zone);
        return WrappedStoryBuilder.Build(new WrappedStoryParts(
            c.Opening,
            tz,
            c.Unit,
            c.Hour12,
            c.Seed,
            glucose,
            therapy,
            WrappedOtherFacts.Tower(glucose.Readings.Count),
            steps,
            dailySteps,
            WrappedOtherFacts.TimeZones(sources.Timeline, c.Window, c.Zone),
            WrappedOtherFacts.Heartbeats(sources.HeartBeats, sources.HeartDays, WrappedOtherFacts.ReadingsInHours(
                sources.Glucose.Select(g => g.Mills), sources.HeartHours, fromMills, toMills)),
            WrappedOtherFacts.Compression(sources.CompressionLows, fromMills, toMills),
            WrappedOtherFacts.Crew(sources.Members, sources.Acknowledgements),
            WrappedOtherFacts.Lineup(sources.Sources, sources.FirstReadingUtc is { } first
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(first, DateTimeKind.Utc), c.Zone))
                : null),
            WrappedArchetypes.Pick(glucose.Summary, therapy?.Meals, glucose.Growth)));
    }

    private static WrappedTherapyInputs TherapyInputs(WrappedComputation c, InsulinDeliveryRecords records)
    {
        var insulin = records.Insulin;
        return new WrappedTherapyInputs
        {
            Zone = c.Zone,
            From = c.FromUtc.ToMills(),
            To = c.ToUtc.ToMills(),
            Glucose = [.. c.Sources.Glucose.Select(g => new GlucoseSample(g.Mills, g.Mgdl))],
            Carbs = [.. records.Carbs.Select(WrappedTherapyRecords.CarbOf)],
            Doses = [.. insulin.ManualBoluses.Concat(insulin.AlgorithmBoluses).Select(WrappedTherapyRecords.DoseOf)],
            BasalInjections = [.. insulin.BasalInjections.Select(i => new InsulinDose(i.Mills, i.Units, false))],
            TempBasals = [.. insulin.TempBasals.Concat(c.Sources.ScheduledFill ?? [])],
            Suspensions = insulin.Suspensions,
            BasalComplete = c.Sources.ScheduledFill is not null,
            DeviceEvents = c.Sources.DeviceEvents,
            Steps = c.Sources.Steps ?? [],
        };
    }
}

/// <summary>Whether a window has the data a story needs, as kept in the cache.</summary>
public sealed record WrappedDataCheck(bool Enough);

/// <summary>Everything <see cref="WrappedService.Compose"/> needs: the window, the person's preferences and the sources read.</summary>
public sealed record WrappedComputation(
    WrappedOpening Opening,
    WrappedWindow Window,
    TimeZoneInfo Zone,
    WrappedUnit Unit,
    bool? Hour12,
    string? Region,
    int Seed,
    DateTime FromUtc,
    DateTime ToUtc,
    WrappedSources Sources);
