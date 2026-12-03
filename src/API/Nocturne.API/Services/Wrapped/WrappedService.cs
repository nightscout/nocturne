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
public sealed record WrappedCaller(Guid? SubjectId, IReadOnlySet<string> Scopes, bool HasAccount);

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
/// everything the story is computed from beyond the partition's rows: the caller (the seed), the read scopes, the
/// unit, the clock, the region and the local date.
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
        var opening = zone is null ? WrappedCalendar.On(DateOnly.FromDateTime(calendar.UtcNow)) : calendar.Now(zone);
        WrappedAvailability Result(WrappedUnavailableReason? reason) =>
            new(reason is null, opening.Year, opening.Final, opening.OpensOn, opening.ClosesOn, reason);

        if (Refusal(caller) is { } refused)
            return Result(refused);
        if (zone is null)
            return Result(WrappedUnavailableReason.NoTimeZone);
        if (!opening.Open)
            return Result(WrappedUnavailableReason.NotInWindow);

        var (fromUtc, toUtc) = opening.Instants(zone, calendar.UtcNow);
        return Result(await reader.HasEnoughReadingsAsync(fromUtc, toUtc, ct) ? null : WrappedUnavailableReason.NotEnoughData);
    }

    public async Task<WrappedStory> GetStoryAsync(int year, WrappedCaller caller, CancellationToken ct)
    {
        if (Refusal(caller) is { } refused)
            return Unavailable(year, refused);
        if ((await tenantClock.ResolveAsync(ct)).Zone is not { } zone)
            return Unavailable(year, WrappedUnavailableReason.NoTimeZone);
        var opening = calendar.Now(zone);
        if (!opening.Open || opening.Year != year)
            return Unavailable(year, WrappedUnavailableReason.NotInWindow);

        var unit = await glucoseUnits.UsesMmolAsync(ct) ? WrappedUnit.Mmol : WrappedUnit.Mgdl;
        var (hour12, region) = await PresentationAsync(caller, ct);
        var access = WrappedAccess.Of(caller.Scopes, caller.HasAccount);
        var subject = caller.SubjectId ?? Guid.Empty;
        var key = string.Join(':',
            WrappedLimits.CacheFamily, "story", year, unit, hour12?.ToString() ?? "-", calendar.Today(zone).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            subject.ToString("N"), access.Key, region ?? "-");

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
        if (readContext.IsHistoryClamped)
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
        if (glucose.Summary is not { DaysWithData: >= WrappedLimits.MinimumDaysWithData })
            return Unavailable(c.Opening.Year, WrappedUnavailableReason.NotEnoughData);

        var therapy = sources.Insulin is { } records ? WrappedTherapy.Calculate(TherapyInputs(c, records)) : null;
        var steps = sources.Steps is { } stepSamples ? WrappedOtherFacts.Steps(stepSamples, c.Window, c.Zone, c.Region) : null;
        var dailySteps = sources.Steps is { } samples ? WrappedOtherFacts.Rounded(WrappedOtherFacts.DailySteps(samples, c.Window, c.Zone)) : null;
        var fromMills = c.FromUtc.ToMills();
        var toMills = c.ToUtc.ToMills();

        var tz = TimeZoneHelper.ToIanaIdOrNull(c.Zone.Id) ?? c.Zone.Id;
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
            WrappedOtherFacts.Heartbeats(sources.HeartBeats, sources.HeartDays, glucose.Readings.Count),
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
            TempBasals = [.. insulin.TempBasals.Concat(c.Sources.ScheduledFill)],
            DeviceEvents = c.Sources.DeviceEvents,
            Steps = c.Sources.Steps ?? [],
        };
    }
}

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
