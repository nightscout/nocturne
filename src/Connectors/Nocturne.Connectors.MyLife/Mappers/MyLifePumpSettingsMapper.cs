using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

internal static class MyLifePumpSettingsMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<MyLifeConnectorConfiguration>();

    /// <summary>The names of the basal programs with an entry that cannot be read, in any readout.</summary>
    internal static List<string> UnreadableProgramNames(IReadOnlyList<MyLifePumpSettingsReadout> readouts) =>
        [.. readouts.SelectMany(NamedPrograms).Where(p => !IsReadable(p)).Select(p => p.BasalProgramName!).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Maps MyLife pump settings readouts to Nightscout Profile records.
    /// Each readout becomes one Profile with its basal programs mapped to named profiles in the store.
    /// </summary>
    /// <param name="readouts">The readouts the sync fetched.</param>
    /// <param name="stored">The stored schedules of the programs that <see cref="UnreadableProgramNames"/> names.</param>
    /// <param name="unreadable">Takes the programs whose newest reading could not be read.</param>
    /// <remarks>
    /// A program with an entry that cannot be read is sent with its last version that was read whole, because a
    /// document's stores replace those of the one before it: left out, a program in use would give way to the default
    /// of the document, and one stored under the same readout would be deleted. With no such version it is left out,
    /// but for the default program, which is sent with no rates so that no other program becomes the default.
    /// </remarks>
    internal static List<Profile> MapToProfiles(
        IReadOnlyList<MyLifePumpSettingsReadout> readouts,
        IReadOnlyList<BasalSchedule>? stored = null,
        ICollection<UnreadableBasalProgram>? unreadable = null)
    {
        var profiles = new List<Profile>();
        var versions = new ReadVersions(readouts, stored ?? []);

        foreach (var readout in readouts)
        {
            var programs = NamedPrograms(readout).ToList();
            if (programs.Count == 0)
                continue;

            var uploadMills = MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime);
            var uploadDate = DateTimeOffset.FromUnixTimeMilliseconds(uploadMills);

            var defaultProfile = programs.Any(p => p.BasalProgramName == readout.ActiveBasalProgramName)
                ? readout.ActiveBasalProgramName!
                : programs[0].BasalProgramName!;

            var store = new Dictionary<string, ProfileData>();
            foreach (var program in programs)
            {
                var name = program.BasalProgramName!;
                var basalSchedule = IsReadable(program)
                    ? ReadableEntries(program)
                    : versions.LastBefore(readout, name) ?? (name == defaultProfile ? [] : null);
                if (basalSchedule is not null)
                    store[name] = new ProfileData { Basal = basalSchedule };
            }

            profiles.Add(new Profile
            {
                Id = readout.Id,
                DefaultProfile = defaultProfile,
                StartDate = IsoTimestamp.Format(uploadDate),
                Mills = uploadMills,
                CreatedAt = IsoTimestamp.Format(uploadDate),
                Units = "mg/dL",
                Store = store,
                EnteredBy = "MyLife",
                IsExternallyManaged = true
            });
        }

        var newestReadings = readouts
            .SelectMany(readout => NamedPrograms(readout).Select(program => (Readout: readout, Program: program)))
            .GroupBy(read => (Device: DeviceOf(read.Readout), Name: read.Program.BasalProgramName!))
            .Select(group => group.MaxBy(read => read.Readout.UploadDateTime));
        foreach (var (readout, program) in newestReadings.Where(read => !IsReadable(read.Program)))
            unreadable?.Add(new UnreadableBasalProgram(
                program.BasalProgramName!, versions.LastBefore(readout, program.BasalProgramName!) is not null));

        return profiles;
    }

    /// <summary>The versions of the basal programs that were read whole, in this sync or an earlier one.</summary>
    private sealed class ReadVersions
    {
        private readonly List<(string? Device, string Name, long Mills, List<TimeValue> Entries)> _versions = [];

        public ReadVersions(IReadOnlyList<MyLifePumpSettingsReadout> readouts, IReadOnlyList<BasalSchedule> stored)
        {
            var sent = new Dictionary<string, (MyLifePumpSettingsReadout Readout, MyLifeBasalProgram Program)>(StringComparer.Ordinal);
            foreach (var readout in readouts)
                foreach (var program in NamedPrograms(readout))
                {
                    if (readout.Id is { } id)
                        sent[LegacyIdCase.DocumentKey(LegacyIdCase.Stored(id)!, program.BasalProgramName!)] = (readout, program);
                    if (IsReadable(program))
                        _versions.Add((DeviceOf(readout), program.BasalProgramName!,
                            MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime), ReadableEntries(program)));
                }

            foreach (var schedule in stored.Where(IsWhole))
            {
                string? device = null;
                if (schedule.LegacyId is { } key && sent.TryGetValue(key, out var source))
                {
                    // A program was once stored without the entries that could not be read, and is no version then.
                    if (IsReadable(source.Program) || IsSame(schedule.Entries, ReadableEntries(source.Program)))
                        continue;
                    device = DeviceOf(source.Readout);
                }

                _versions.Add((device, schedule.ProfileName, schedule.Mills, [.. schedule.Entries.Select(entry =>
                    new TimeValue { Time = entry.Time, Value = entry.Value, TimeAsSeconds = entry.TimeAsSeconds })]));
            }
        }

        /// <summary>The newest version no later than <paramref name="readout"/>. A stored one of a readout that was not sent again can be of any pump.</summary>
        public List<TimeValue>? LastBefore(MyLifePumpSettingsReadout readout, string name)
        {
            var mills = MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime);
            var device = DeviceOf(readout);
            var candidates = _versions
                .Where(v => v.Name == name && v.Mills <= mills && (v.Device is null || v.Device == device))
                .OrderBy(v => v.Mills)
                .ToList();
            return candidates.Count == 0
                ? null
                : [.. candidates[^1].Entries.Select(e => new TimeValue { Time = e.Time, Value = e.Value, TimeAsSeconds = e.TimeAsSeconds })];
        }

        /// <summary>A negative rate was once stored as it was read.</summary>
        private static bool IsWhole(BasalSchedule schedule) =>
            schedule.Entries.Count > 0 && schedule.Entries.All(entry => entry.Value >= 0);

        private static bool IsSame(List<ScheduleEntry> entries, List<TimeValue> readable) =>
            entries.Select(e => (e.TimeAsSeconds, e.Value)).SequenceEqual(readable.Select(e => (e.TimeAsSeconds, e.Value)));
    }

    private static string DeviceOf(MyLifePumpSettingsReadout readout) => readout.DeviceSerialNumber ?? string.Empty;

    private static IEnumerable<MyLifeBasalProgram> NamedPrograms(MyLifePumpSettingsReadout readout) =>
        (readout.BasalPrograms ?? []).Where(program => !string.IsNullOrWhiteSpace(program.BasalProgramName));

    /// <summary>
    /// Maps MyLife pump settings readouts to effective profile activations tracking the active basal
    /// program over time. Readouts are grouped by device serial number and sorted chronologically;
    /// consecutive readouts produce abutting activations, with the most recent left open-ended.
    /// Readouts with a null/empty ActiveBasalProgramName are skipped (the next readout still
    /// ends the prior activation).
    /// </summary>
    internal static List<ProfileActivation> MapToProfileActivations(
        IReadOnlyList<MyLifePumpSettingsReadout> readouts)
    {
        var activations = new List<ProfileActivation>();

        var byDevice = readouts.GroupBy(r => r.DeviceSerialNumber ?? string.Empty);

        foreach (var device in byDevice)
        {
            var ordered = device.OrderBy(r => r.UploadDateTime).ToList();

            for (var i = 0; i < ordered.Count; i++)
            {
                var readout = ordered[i];
                var profileName = readout.ActiveBasalProgramName;
                if (string.IsNullOrWhiteSpace(profileName))
                    continue;

                var startMills = MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime);
                var startTimestamp = startMills.ToUtcDateTime();

                DateTime? endTimestamp = null;
                if (i < ordered.Count - 1)
                {
                    var nextMills = MyLifeMapperHelpers.ToUnixMilliseconds(ordered[i + 1].UploadDateTime);
                    endTimestamp = nextMills.ToUtcDateTime();
                }

                var deviceKey = string.IsNullOrEmpty(device.Key) ? "unknown" : device.Key;
                activations.Add(new ProfileActivation
                {
                    SyncIdentifier = LegacyIds.Of("active_profile", deviceKey, startMills),
                    StartTimestamp = startTimestamp,
                    EndTimestamp = endTimestamp,
                    Phase = ProfileActivationPhase.Effective,
                    Origin = ProfileActivationOrigin.Connector,
                    BaseProfileName = profileName,
                });
            }
        }

        return activations;
    }

    private static double? RateOf(MyLifeBasalProgramEntry entry) =>
        SourceNumber.TryParse(entry.BasalRateUnitsPerHour, out var rate) ? ReportedBasalRate.Known(rate) : null;

    private static bool IsReadable(MyLifeBasalProgram program) =>
        (program.BasalProgramEntries ?? []).All(entry => RateOf(entry) is not null);

    private static List<TimeValue> ReadableEntries(MyLifeBasalProgram program)
    {
        var result = new List<TimeValue>();
        foreach (var entry in program.BasalProgramEntries ?? [])
        {
            if (RateOf(entry) is not { } rate)
                continue;

            result.Add(new TimeValue
            {
                Time = $"{entry.Hour:D2}:{entry.Minute:D2}",
                Value = rate,
                TimeAsSeconds = entry.Hour * 3600 + entry.Minute * 60,
            });
        }

        return result;
    }
}
