using System.Globalization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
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
    /// <param name="unreadable">Takes the programs of the newest readout that could not be read.</param>
    /// <remarks>
    /// A program with an entry that cannot be read is sent with its last version that was read whole, because a
    /// document's stores replace those of the one before it: left out, a program in use would give way to the default
    /// of the document, and one stored under the same readout would be deleted. With no such version it is left out,
    /// but for the default program, which is sent with no rates so that no other program becomes the default.
    /// </remarks>
    internal static List<Profile> MapToProfiles(
        IReadOnlyList<MyLifePumpSettingsReadout> readouts,
        IReadOnlyList<BasalSchedule>? stored = null,
        ICollection<UnreadRecord>? unreadable = null)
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

            var defaultProfile = ProgramInUse(readout, programs);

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

        if (NewestWithPrograms(readouts) is { } newest)
        {
            foreach (var program in NamedPrograms(newest).Where(p => !IsReadable(p)).DistinctBy(p => p.BasalProgramName, StringComparer.Ordinal))
                unreadable?.Add(UnreadProgram(newest, program, versions.LastBefore(newest, program.BasalProgramName!) is not null));
        }

        return profiles;
    }

    /// <remarks>
    /// The key stands for the entries as the pump sent them, so a program that changed is another record while a readout that
    /// repeats it is not, and whether it is active, so a program a person knows of is told of again once the pump runs it.
    /// </remarks>
    private static UnreadRecord UnreadProgram(MyLifePumpSettingsReadout readout, MyLifeBasalProgram program, bool keepsEarlierVersion)
    {
        var isActive = program.BasalProgramName == ProgramInUse(readout, [.. NamedPrograms(readout)]);
        var entries = (program.BasalProgramEntries ?? []).Select(e => $"{e.Hour}:{e.Minute}={e.BasalRateUnitsPerHour}");
        return new UnreadRecord(
            UnreadRecordKind.BasalProgram,
            UnreadRecord.KeyOf(
                "program", isActive, UnreadRecord.DigestOf($"{DeviceOf(readout)}\n{program.BasalProgramName}\n{string.Join(' ', entries)}")),
            MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime).ToUtcDateTime())
        {
            Name = program.BasalProgramName,
            KeepsEarlierVersion = keepsEarlierVersion,
            IsActive = isActive,
        };
    }

    /// <summary>The versions of the basal programs that were read whole, in this sync or an earlier one.</summary>
    private sealed class ReadVersions
    {
        private sealed record Version(string? Device, string Name, long Mills, List<TimeValue> Entries);

        private readonly List<Version> _versions = [];

        public ReadVersions(IReadOnlyList<MyLifePumpSettingsReadout> readouts, IReadOnlyList<BasalSchedule> stored)
        {
            // By time and not by document, since a readout with no id is stored under a new one at each sync.
            var sent = new Dictionary<(string Name, long Mills), (MyLifePumpSettingsReadout Readout, MyLifeBasalProgram Program)>();
            foreach (var readout in readouts)
            {
                foreach (var program in NamedPrograms(readout))
                {
                    var (name, mills) = (program.BasalProgramName!, MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime));
                    sent[(name, mills)] = (readout, program);
                    if (IsReadable(program) && ReadableEntries(program) is { Count: > 0 } entries)
                        _versions.Add(new Version(DeviceOf(readout), name, mills, entries));
                }
            }

            foreach (var schedule in stored.Where(IsWhole).OrderBy(schedule => schedule.Mills))
            {
                string? device = null;
                if (sent.TryGetValue((schedule.ProfileName, schedule.Mills), out var source))
                {
                    if (IsReadable(source.Program) || IsReadablePartOf(source.Program, schedule))
                        continue;

                    // What an earlier sync sent in place of this reading is a copy, and the version it copied or a newer one stands.
                    if (_versions.Any(v => v.Name == schedule.ProfileName && v.Mills <= schedule.Mills
                        && (v.Device is null || v.Device == DeviceOf(source.Readout)) && IsSame(schedule, v.Entries)))
                        continue;

                    device = DeviceOf(source.Readout);
                }

                _versions.Add(new Version(device, schedule.ProfileName, schedule.Mills, [.. schedule.Entries.Select(entry =>
                    new TimeValue { Time = entry.Time, Value = entry.Value, TimeAsSeconds = entry.TimeAsSeconds })]));
            }
        }

        /// <summary>The newest version no later than <paramref name="readout"/>. A stored one of a readout that was not sent again can be of any pump.</summary>
        public List<TimeValue>? LastBefore(MyLifePumpSettingsReadout readout, string name)
        {
            var mills = MyLifeMapperHelpers.ToUnixMilliseconds(readout.UploadDateTime);
            var device = DeviceOf(readout);
            return _versions
                .Where(v => v.Name == name && v.Mills <= mills && (v.Device is null || v.Device == device))
                .OrderBy(v => v.Mills)
                .LastOrDefault()?.Entries
                .Select(e => new TimeValue { Time = e.Time, Value = e.Value, TimeAsSeconds = e.TimeAsSeconds })
                .ToList();
        }

        /// <summary>A negative rate was once stored as it was read.</summary>
        private static bool IsWhole(BasalSchedule schedule) =>
            schedule.Entries.Count > 0 && schedule.Entries.All(entry => entry.Value >= 0);

        /// <summary>
        /// Whether <paramref name="schedule"/> is what was once stored of <paramref name="program"/>: the entries that
        /// could be read, and up to v0.4.1 with a decimal comma read as a separator of thousands (0,8 as 8).
        /// </summary>
        private static bool IsReadablePartOf(MyLifeBasalProgram program, BasalSchedule schedule) =>
            IsSame(schedule, ReadableEntries(program))
            || IsSame(schedule, EntriesOf(program, entry => RateWithCommasDropped(entry.BasalRateUnitsPerHour)));

        /// <remarks>A comma after a decimal point was not read at all.</remarks>
        private static double? RateWithCommasDropped(string? text) =>
            text is not null
            && !(text.IndexOf('.') is >= 0 and var point && text.LastIndexOf(',') > point)
            && double.TryParse(text.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
                ? rate
                : null;

        private static bool IsSame(BasalSchedule schedule, List<TimeValue> entries) =>
            schedule.Entries.Select(e => (e.TimeAsSeconds, e.Value)).SequenceEqual(entries.Select(e => (e.TimeAsSeconds, e.Value)));
    }

    /// <summary>The newest readout that has basal programs: one without them changes no stored program.</summary>
    internal static MyLifePumpSettingsReadout? NewestWithPrograms(IReadOnlyList<MyLifePumpSettingsReadout> readouts) =>
        readouts.Where(readout => NamedPrograms(readout).Any()).MaxBy(readout => readout.UploadDateTime);

    /// <summary>The program a readout puts in use: the one it names as active, or its first when it names none it has.</summary>
    private static string ProgramInUse(MyLifePumpSettingsReadout readout, List<MyLifeBasalProgram> programs) =>
        programs.Any(p => p.BasalProgramName == readout.ActiveBasalProgramName)
            ? readout.ActiveBasalProgramName!
            : programs[0].BasalProgramName!;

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

    private static List<TimeValue> ReadableEntries(MyLifeBasalProgram program) => EntriesOf(program, RateOf);

    private static List<TimeValue> EntriesOf(MyLifeBasalProgram program, Func<MyLifeBasalProgramEntry, double?> rateOf)
    {
        var result = new List<TimeValue>();
        foreach (var entry in program.BasalProgramEntries ?? [])
        {
            if (rateOf(entry) is not { } rate)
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
