namespace Nocturne.Core.Models;

/// <summary>
/// The selector a treatment write is matched by when it carries no <c>identifier</c> and no <c>_id</c>,
/// as Nightscout v15.0.9's <c>lib/server/treatment-fallback-key.js</c> builds it.
/// </summary>
/// <remarks>
/// A write that names a client id (<c>syncIdentifier</c>, <c>id</c>, <c>uuid</c> or <c>NSCLIENT_ID</c>)
/// matches a record that holds each one it names, so a re-send updates its record in place and a record
/// with another id is kept beside it. A write that names none matches only a record that names none.
/// With <c>withAmounts</c> (the v1 storage; the socket's <c>dbAdd</c> does not), a write that names no
/// client id also needs the same <c>carbs</c> and <c>insulin</c>, a zero counting as none as the v1
/// storage drops it.
/// The key also wants no <c>identifier</c> on a record when the write names no client id, but every
/// treatment Nocturne serves carries its <c>_id</c> as its <c>identifier</c>, so it is not read.
/// Upstream compares <c>created_at</c> as stored text; Nocturne compares the stored instant, so two
/// spellings of one instant match here where upstream would store both.
/// </remarks>
public static class TreatmentFallbackKey
{
    private static readonly Func<Treatment, string?>[] ClientIds =
    [
        treatment => treatment.SyncIdentifier,
        TreatmentClientId.Of,
        treatment => KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), "uuid"),
        TreatmentClientId.NsClientIdOf,
    ];

    public static bool Matches(Treatment write, Treatment stored, bool withAmounts)
    {
        if (stored.Mills != write.Mills || stored.EventType != write.EventType)
            return false;

        var sent = ClientIds.Select(id => id(write)).ToList();
        if (sent.Any(Present))
            return ClientIds.Zip(sent).All(pair => !Present(pair.Second) || pair.First(stored) == pair.Second);

        return ClientIds.All(id => !Present(id(stored)))
            && (!withAmounts
                || (Amount(write.Carbs) == Amount(stored.Carbs) && Amount(write.Insulin) == Amount(stored.Insulin)));
    }

    private static bool Present(string? value) => !string.IsNullOrEmpty(value);

    private static double? Amount(double? value) => value is 0 ? null : value;
}
