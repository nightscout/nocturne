using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nocturne.Core.Models;

/// <summary>
/// A stable hash of what a treatment, entry or activity document says upstream, the same whether it is
/// taken from the document Nightscout write-back sent or from the copy the Nightscout connector pulls
/// back. A pulled copy whose fingerprint is one of a send a row keeps (<see cref="Stored"/>,
/// <see cref="MayBeSent"/>) is that send's echo; any other is an edit made upstream.
/// </summary>
/// <remarks>
/// Only the fields write-back sends and an upstream edit can change are read, each through the
/// model's own resolution, so field order, <c>30</c> against <c>30.0</c>, an absent field against a
/// null one, and the format of <c>created_at</c> do not change it. What Nightscout adds or rewrites
/// on a stored document (<c>_id</c>, <c>identifier</c>, <c>utcOffset</c>, <c>srvModified</c>,
/// <c>srvCreated</c>, and the <c>units</c> later releases add to a temporary target) is not read.
/// Nightscout's v1 writes drop a zero or empty field, so a zero, an empty string and a missing value
/// all read alike. <c>isValid</c> counts only when false and <c>automatic</c> only when true, the
/// values that differ from a document that leaves them out. <c>location</c> and <c>arrow</c> are read
/// only when one is sent, and an <see cref="ExtendedBolusPart"/> and <see cref="Treatment.UnreadDoses"/> only when there is one, so the fingerprints rows
/// keep of treatments without them still match.
/// A treatment's has a second part for the fields it only keeps (<see cref="KeptFieldsFingerprint"/>).
/// The <c>isCalibration</c> and <c>sensorMgdlAtPairing</c> of an entry are sent and not read, so an upstream edit of
/// them alone is taken for an echo. Reading them would take a pulled document that holds one for edited where the row
/// keeps the fingerprint of that document from before they were read. The <c>isAnnouncement</c> of a treatment is not
/// read for the same reason.
/// </remarks>
public static class WriteBackFingerprint
{
    public static string Of(Treatment treatment)
    {
        string?[] fields =
        [
            Text(treatment.EventType?.Trim()),
            treatment.Mills.ToString(CultureInfo.InvariantCulture),
            Number(treatment.Insulin),
            Number(treatment.Carbs),
            Number(treatment.Protein),
            Number(treatment.Fat),
            Text(treatment.FoodType),
            Number(treatment.AbsorptionTime),
            Number(treatment.Glucose),
            Text(treatment.GlucoseType),
            Number(treatment.DurationWithAnyInsulin),
            Number(treatment.Absolute ?? (treatment.Percent is null ? treatment.RateWithAnyInsulin : null)),
            Number(treatment.RateWithAnyInsulin),
            Number(treatment.Percent),
            Text(treatment.Notes),
            Text(treatment.Reason),
            Number(treatment.TargetTop),
            Number(treatment.TargetBottom),
            Text(treatment.Profile),
            Text(treatment.EnteredBy),
            Number(treatment.SplitNow),
            Number(treatment.SplitExt),
            Text(treatment.BolusType),
            treatment.Automatic == true ? "automatic" : null,
            Number(treatment.InsulinDelivered),
            Number(treatment.InsulinProgrammed),
            treatment.IsValid == false ? "invalid" : null,
        ];
        if (Text(treatment.Location) is not null || Text(treatment.Arrow) is not null)
            fields = [.. fields, Text(treatment.Location), Text(treatment.Arrow)];
        if (ExtendedBolusPart.Of(treatment) is { } extended)
            fields = [.. fields, $"extended {Number(extended.Rate)}"];
        if (treatment.UnreadDoses != UnreadDoses.None)
            fields = [.. fields, $"unread {treatment.UnreadDoses}"];

        return KeptFieldsFingerprint.Append(Hash(fields), treatment);
    }

    /// <summary>
    /// <paramref name="fingerprint"/>, of a treatment that a pull applied but for a part Nocturne does not store. The pull
    /// reads that document as applied, but it does not hold only what Nocturne put there.
    /// </summary>
    public static string InPart(string fingerprint) => fingerprint + "~";

    /// <summary>
    /// The fingerprint of an entry. Nightscout rewrites its <c>dateString</c>, <c>sysTime</c> and
    /// <c>utcOffset</c> as it stores it, so none of them is read: <c>date</c> is kept as sent.
    /// </summary>
    public static string Of(Entry entry)
    {
        string?[] fields =
        [
            Text(entry.Type?.ToLowerInvariant()),
            entry.Mills.ToString(CultureInfo.InvariantCulture),
            Number(entry.Sgv),
            Number(entry.Mgdl),
            Number(entry.Mbg),
            Text(entry.Direction),
            Number(entry.Trend),
            Number(entry.TrendRate),
            Number(entry.Delta),
            Number(entry.Noise),
            Number(entry.Filtered),
            Number(entry.Unfiltered),
            Number(entry.Rssi),
            Number(entry.Slope),
            Number(entry.Intercept),
            Number(entry.Scale),
            Text(entry.Device),
            Text(entry.Notes),
            Text(entry.Quality),
            Text(entry.SensorStatus),
            entry.IsValid == false ? "invalid" : null,
        ];
        // Hashed only when present, so the hash stored for any other entry stays the same.
        if (Text(entry.OutsideSensorRange) is { } side)
            fields = [.. fields, $"outside {side}"];

        return Hash(fields);
    }

    /// <summary>
    /// The fingerprint of an activity. <c>created_at</c> is read only where the activity carries no other time
    /// (<see cref="ActivityTime"/>), since an update up to 15.0.6 sets it to the time it is stored.
    /// </summary>
    public static string Of(Activity activity)
    {
        return Hash(
        [
            Text(activity.Type),
            ActivityTime.MillsOf(activity).ToString(CultureInfo.InvariantCulture),
            Number(activity.Duration),
            Text(activity.Description),
            Text(activity.Intensity),
            Text(activity.Notes),
            Text(activity.EnteredBy),
            Number(activity.Distance),
            Text(activity.DistanceUnits),
            Number(activity.Energy),
            Text(activity.EnergyUnits),
            Text(activity.Name),
            .. (UploadedCredentials.AsSent(activity, activity.AdditionalProperties) ?? [])
                .Where(p => !StampedByNightscout.Contains(p.Key) && !XDripStepKeys.IsRepeated(activity, p.Key))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => (p.Key, Value: Canonical(JsonSerializer.SerializeToNode(p.Value))))
                .Where(p => p.Value is not null)
                .SelectMany(p => new[] { p.Key, p.Value }),
        ]);
    }

    private static readonly HashSet<string> StampedByNightscout =
        new(StringComparer.Ordinal) { "identifier", "srvModified", "srvCreated", "sysTime", "isValid" };

    /// <summary>A JSON value with its numbers in one spelling and its objects in key order; null for a null.</summary>
    internal static string? Canonical(JsonNode? node) => node switch
    {
        null => null,
        JsonObject properties => "{" + string.Join(',', properties
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Key) + ":" + (Canonical(p.Value) ?? "null"))) + "}",
        JsonArray items => "[" + string.Join(',', items.Select(item => Canonical(item) ?? "null")) + "]",
        _ when node.GetValueKind() == JsonValueKind.Number =>
            JsonSerializer.Deserialize<double>(node).ToString(CultureInfo.InvariantCulture),
        _ => node.ToJsonString(),
    };

    private static string Hash(string?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));

    /// <summary>
    /// Sends a row keeps begun after its confirmed one (<see cref="Sending"/>). Past them the oldest
    /// becomes an earlier send.
    /// </summary>
    public const int MaxUnconfirmedSends = 8;

    /// <summary>
    /// Earlier sends a row keeps (<see cref="Accepted"/>). Past them the oldest is let go before its
    /// <see cref="EarlierSendLife"/> ends, and until then the row reads every pulled document as an
    /// echo (<see cref="MayBeSent"/>).
    /// </summary>
    public const int MaxEarlierSends = 8;

    /// <summary>
    /// How long a send stays an echo once another has taken its place: far longer than the time
    /// between a pull reading a document and planning it, which is about one page of its crawl.
    /// </summary>
    public static readonly TimeSpan EarlierSendLife = TimeSpan.FromHours(1);

    /// <summary>
    /// Leads what a row stores while upstream has accepted no send of its record: its confirmed send is then
    /// only the upstream documents an edit began to replace (<see cref="Sending"/>), which Nocturne did not write.
    /// </summary>
    public const string NoSendAccepted = "~";

    /// <summary>
    /// Whether what a row stores says upstream accepted a send of its record, so the copy upstream holds
    /// under its id may be one Nocturne wrote. Every pulled document a row stores reads as an echo either way.
    /// </summary>
    public static bool SendAccepted(string? stored) =>
        stored is not null && !stored.StartsWith(NoSendAccepted, StringComparison.Ordinal);

    /// <summary>
    /// Leads what a row stores when upstream accepted sends that carried the row's content in the document of another
    /// record alone (<see cref="Accepted"/>), so upstream may hold a document of the row's own that no send wrote.
    /// </summary>
    public const string OnlyCarried = "^";

    /// <summary>
    /// Whether upstream accepted a send that wrote the document of the row's own key. A row stored before
    /// <see cref="OnlyCarried"/> was kept reads so in either case.
    /// </summary>
    public static bool OwnSendAccepted(string? stored) =>
        SendAccepted(stored) && !stored!.StartsWith(OnlyCarried, StringComparison.Ordinal);

    /// <summary>
    /// Stands among the documents of a send for the half of its record that was not sent, so the send reads as one of
    /// two halves (<see cref="Sends"/>) and a pull does not take the other half out for want of it.
    /// </summary>
    public const string UnsentHalf = "-";

    private const char SendSeparator = ';';
    private const char DocumentSeparator = ' ';
    private const char PartSeparator = '|';
    private const char TimeSeparator = '@';

    /// <summary>
    /// What a row stores for one send of its record: the documents it went upstream as. Every row of
    /// the record stores all of them, so each row says on its own whether the record went as a split
    /// meal.
    /// </summary>
    /// <remarks>
    /// A row stores a list of sends: the confirmed one (the last upstream accepted, or the upstream
    /// edit the pull last applied, <see cref="Applied"/>), then those begun after it, oldest first
    /// (<see cref="Sends"/>); then the earlier sends, each with the time another took its place, newest
    /// first; then, once an earlier send was let go before its time, the time until which every pulled
    /// document reads as an echo. It leads with <see cref="NoSendAccepted"/> until upstream accepts a
    /// send, and with <see cref="OnlyCarried"/> until it accepts one of the row's own document; an applied
    /// upstream edit leaves either mark as it was. Every fingerprint in it is of a
    /// document Nocturne sent or began sending, or of the upstream edit the pull already applied, so a
    /// pulled document that matches one is always an echo: applying it could only revert or remove what
    /// Nocturne holds on the strength of what Nocturne itself sent.
    /// </remarks>
    public static string Stored(IReadOnlyList<string> documents) => string.Join(DocumentSeparator, documents);

    /// <summary>
    /// The upstream documents an edit takes the place of, as <see cref="Sending"/> and <see cref="Accepted"/> read
    /// them: each send upstream holds the record as, a copy it holds apart from another (by its id and by its
    /// identifier) being a send of its own, and the two halves of a split meal one send.
    /// </summary>
    public static string Replaced(IEnumerable<IReadOnlyList<string>> sends) => string.Join(SendSeparator, sends.Select(Stored));

    /// <summary>
    /// What a row stores once upstream has accepted its record as <paramref name="documents"/>, from
    /// what it stores (<paramref name="stored"/>, null for nothing): that send as the confirmed one,
    /// then each send begun after it. The confirmed send and those begun before this one become
    /// earlier sends, which a pull that read them before this send can still bring back. A row that
    /// stores nothing takes the upstream documents the send took the place of (<paramref name="replaced"/>,
    /// as <see cref="Replaced"/> lists them) as earlier sends. A send that only <paramref name="carried"/> the row's
    /// content in another record's document says nothing of the row's own.
    /// </summary>
    public static string Accepted(
        string? stored, IReadOnlyList<string> documents, DateTimeOffset now, string? replaced = null, bool carried = false) =>
        Confirmed(stored, documents, now, replaced, accepted: true, carried && !OwnSendAccepted(stored));

    /// <summary>
    /// What a row stores once a pull has applied an edit made upstream, as <paramref name="documents"/>: as
    /// <see cref="Accepted"/>, but whether upstream accepted a send of Nocturne's stays what it was for the
    /// record (<paramref name="recordAccepted"/>), since Nocturne wrote none of the edit. A row the edit wrote,
    /// in another table when it changed the record's kind, stores nothing of its own and takes the record's.
    /// </summary>
    public static string Applied(string? stored, IReadOnlyList<string> documents, DateTimeOffset now, bool recordAccepted) =>
        Confirmed(stored, documents, now, replaced: null, accepted: recordAccepted, SendAccepted(stored) && !OwnSendAccepted(stored));

    /// <summary>
    /// What a row stores once upstream no longer holds its document, because a delete of it was answered: no send, and
    /// what upstream may have held as earlier sends, so a pull that read the document before reads it as an echo, and one
    /// that finds it there again later reads a new document.
    /// </summary>
    public static string Removed(string stored, DateTimeOffset now)
    {
        var history = SendHistory.Parse(stored, now);
        return (history with { Current = [], Accepted = false, Carried = false }).Supersede(history.Current, kept: "", now).Format();
    }

    private static string Confirmed(
        string? stored, IReadOnlyList<string> documents, DateTimeOffset now, string? replaced, bool accepted, bool carried)
    {
        var send = Stored(documents);
        var history = SendHistory.Parse(stored ?? Sending(null, documents, now, replaced), now);
        var at = history.Current.LastIndexOf(send);
        var superseded = history.Current.Take(Math.Max(at, 1));
        var after = history.Current.Skip(Math.Max(at, 0) + 1);
        return (history with { Current = [send, .. after], Accepted = accepted || SendAccepted(stored), Carried = carried })
            .Supersede(superseded, send, now).Format();
    }

    /// <summary>
    /// What a row stores while its record goes upstream as <paramref name="documents"/>, before upstream
    /// answers: what it stores, with this send as the latest begun, so a pull at any moment of the
    /// send reads any document of it as an echo, and one the send fails part way through too. A send
    /// already begun moves to the latest, so accepting it lets go of those begun before it.
    /// </summary>
    /// <remarks>
    /// The upstream documents the send takes the place of (<paramref name="replaced"/>, as <see cref="Replaced"/>
    /// lists them) read as echoes too: a pull may have read one before the send and store it after, which
    /// would undo the edit here while upstream holds it. A row that stores nothing takes them as its
    /// sends, the first as the confirmed one, marked as accepted by no send (<see cref="SendAccepted"/>):
    /// upstream may still refuse the edit. Any of them a row does not hold becomes an earlier send.
    /// </remarks>
    public static string? Sending(string? stored, IReadOnlyList<string> documents, DateTimeOffset now, string? replaced = null)
    {
        var history = stored is null
            ? SendHistory.Parse(replaced, now) with { Accepted = false }
            : SendHistory.Parse(stored, now);
        if (history.Current.Count == 0)
            return stored;

        var send = Stored(documents);
        var confirmed = history.Current[0];
        List<string> pending = [.. history.Current.Skip(1).Where(s => s != send)];
        var changed = stored is null;
        if (send != confirmed || pending.Count > 0)
        {
            pending.Add(send);
            var overflow = Math.Max(pending.Count - MaxUnconfirmedSends, 0);
            history = (history with { Current = [confirmed, .. pending.Skip(overflow)] }).Supersede(pending.Take(overflow), send, now);
            changed = true;
        }

        List<string> unheld =
            [.. (replaced ?? "").Split([DocumentSeparator, SendSeparator], StringSplitOptions.RemoveEmptyEntries).Where(d => !history.Holds(d))];
        if (unheld.Count > 0)
        {
            history = history.Supersede(unheld, send, now);
            changed = true;
        }

        return changed ? history.Format() : stored;
    }

    /// <summary>
    /// Whether a pulled document of <paramref name="fingerprint"/> may be one Nocturne sent, by what a
    /// row stores: any document of a send it keeps, or any document at all while an earlier send it
    /// let go before its time could still come back.
    /// </summary>
    public static bool MayBeSent(string stored, string fingerprint, DateTimeOffset now)
    {
        var history = SendHistory.Parse(stored, now);
        return history.LostUntil is not null || history.Holds(fingerprint);
    }

    /// <summary>
    /// Each send upstream may hold by what a row stores, as its documents: the confirmed one first,
    /// then those begun after it. Earlier sends are not among them.
    /// </summary>
    public static IEnumerable<string[]> Sends(string stored) =>
        SendHistory.Parse(stored, now: null).Current
            .Select(send => send.Split(DocumentSeparator, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether <paramref name="fingerprint"/> is the document upstream accepted last, and no send was begun after it.</summary>
    public static bool IsLastSend(string? stored, string fingerprint) =>
        SendAccepted(stored) && Sends(stored!).ToList() is [[var only]] && only == fingerprint;

    /// <param name="Current">The confirmed send, then those begun after it.</param>
    /// <param name="Earlier">Sends another took the place of, newest first, with the Unix second it did.</param>
    /// <param name="LostUntil">The Unix second until which an earlier send let go could still come back.</param>
    /// <param name="Accepted">Whether upstream accepted any send (<see cref="SendAccepted"/>).</param>
    /// <param name="Carried">Whether each it accepted was another record's document (<see cref="OnlyCarried"/>).</param>
    private sealed record SendHistory(
        List<string> Current, List<(long At, string Send)> Earlier, long? LostUntil, bool Accepted, bool Carried)
    {
        private static readonly long Life = (long)EarlierSendLife.TotalSeconds;

        /// <summary>
        /// Reads what a row stores. A value whose earlier sends or lost-until time cannot be read
        /// keeps its current sends and reads every pulled document as an echo for one
        /// <see cref="EarlierSendLife"/>, so a damaged value never lets a pulled document be applied.
        /// </summary>
        /// <param name="now">Leaves out what has run its life by then; null keeps everything.</param>
        public static SendHistory Parse(string? stored, DateTimeOffset? now)
        {
            var accepted = !(stored ?? "").StartsWith(NoSendAccepted, StringComparison.Ordinal);
            var carried = (stored ?? "").StartsWith(OnlyCarried, StringComparison.Ordinal);
            var parts = (accepted && !carried ? stored ?? "" : stored![1..]).Split(PartSeparator);
            List<string> current = [.. parts[0].Split(SendSeparator, StringSplitOptions.RemoveEmptyEntries)];
            var time = now?.ToUnixTimeSeconds();

            var unreadable = false;
            List<(long At, string Send)> earlier = [];
            if (parts.Length > 1)
            {
                foreach (var entry in parts[1].Split(SendSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    var separator = entry.IndexOf(TimeSeparator);
                    if (separator <= 0 || !TryReadSecond(entry[..separator], out var at))
                    {
                        unreadable = true;
                        continue;
                    }

                    if (time is null || at > time - Life)
                        earlier.Add((at, entry[(separator + 1)..]));
                }
            }

            long? lostUntil = null;
            if (parts.Length > 2)
            {
                if (TryReadSecond(parts[2], out var until))
                    lostUntil = until;
                else
                    unreadable = true;
            }

            if (lostUntil <= time)
                lostUntil = null;
            if (unreadable)
                lostUntil = Math.Max(lostUntil ?? 0, (time ?? 0) + Life);

            return new SendHistory(current, earlier, lostUntil, accepted, carried);
        }

        /// <summary>Whether a send it keeps, current or earlier, went as the document of <paramref name="fingerprint"/>.</summary>
        public bool Holds(string fingerprint) =>
            Current.Concat(Earlier.Select(e => e.Send))
                .Any(send => send.Split(DocumentSeparator).Any(kept => KeptFieldsFingerprint.Names(kept, fingerprint)));

        private static bool TryReadSecond(string text, out long second) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out second);

        /// <summary>
        /// Makes <paramref name="replaced"/> the newest earlier sends, leaving out <paramref name="kept"/>,
        /// which stays current, and lets go of the oldest past <see cref="MaxEarlierSends"/>.
        /// </summary>
        public SendHistory Supersede(IEnumerable<string> replaced, string kept, DateTimeOffset now)
        {
            var at = now.ToUnixTimeSeconds();
            var newer = replaced.Where(s => s != kept).Distinct(StringComparer.Ordinal).ToList();
            List<(long At, string Send)> earlier =
            [
                .. newer.Select(s => (at, s)),
                .. Earlier.Where(e => e.Send != kept && !newer.Contains(e.Send, StringComparer.Ordinal)),
            ];

            var lostUntil = LostUntil;
            foreach (var (time, _) in earlier.Skip(MaxEarlierSends))
                lostUntil = Math.Max(lostUntil ?? 0, time + Life);

            return this with { Earlier = [.. earlier.Take(MaxEarlierSends)], LostUntil = lostUntil };
        }

        public string Format()
        {
            var value = (!Accepted ? NoSendAccepted : Carried ? OnlyCarried : "") + string.Join(SendSeparator, Current);
            if (Earlier.Count == 0 && LostUntil is null)
                return value;

            value += PartSeparator + string.Join(SendSeparator, Earlier.Select(e =>
                e.At.ToString(CultureInfo.InvariantCulture) + TimeSeparator + e.Send));
            return LostUntil is { } until ? value + PartSeparator + until.ToString(CultureInfo.InvariantCulture) : value;
        }
    }

    private static string? Text(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Number(double? value) =>
        value is { } number && number != 0 ? number.ToString("R", CultureInfo.InvariantCulture) : null;
}
