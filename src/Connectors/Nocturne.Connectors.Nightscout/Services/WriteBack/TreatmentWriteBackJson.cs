using System.Text.Json.Serialization.Metadata;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// The <see cref="UpstreamIdentityJson"/> modifiers for the treatment fields Nightscout holds otherwise than
/// Nocturne: <c>preBolus</c>, <c>amount</c> and an empty <c>absolute</c> are left out of a treatment written back, and a pulled
/// treatment reads its insulin from <c>insulin</c> alone unless it is a temp basal.
/// </summary>
/// <remarks>
/// <para>
/// Nightscout's v1 treatment writes (<c>lib/server/treatments.js</c>) never store <c>preBolus</c>
/// beside <c>carbs</c>: <c>prepareData</c> deletes the carbs of any document with a non-zero
/// <c>preBolus</c>, and a POST then upserts a second document, <c>{created_at + preBolus minutes,
/// eventType, carbs, notes}</c>, with no <c>identifier</c> and a minted <c>_id</c>, carbs or not. The
/// connector's pull cannot tell that document from another uploader's and stores its carbs as a
/// second intake, and a PUT drops the carbs from upstream altogether. Write-back splits a meal itself,
/// under ids the pull resolves (<see cref="PreBolusSplit.ForWriteBack"/>), and sends the carbs of any
/// other treatment at its own time, as Nocturne holds them.
/// </para>
/// <para>
/// <see cref="Treatment.Amount"/> and <see cref="Treatment.Insulin"/> each stand in for the other. Sent
/// as <c>amount</c>, a bolus's insulin would be held upstream twice, and an edit there that removes
/// <c>insulin</c> would leave the dose in <c>amount</c> for the pull to read back. A temp basal keeps
/// <c>amount</c> as an uploader such as Loop sends it.
/// </para>
/// <para>
/// Nightscout stores a null <c>absolute</c> as 0. On a temp basal that is no basal at all in place of its <c>percent</c>
/// or of the schedule. Beside the insulin and duration of a bolus, it reads back as another rate than the one the two
/// give, so a pull would take the document for an edit made there.
/// </para>
/// </remarks>
internal static class TreatmentWriteBackJson
{
    private static readonly string[] UnsentNames = ["preBolus", "amount"];

    public static void OmitUnsent(JsonTypeInfo info)
    {
        if (!typeof(Treatment).IsAssignableFrom(info.Type))
            return;

        foreach (var property in info.Properties)
        {
            if (UnsentNames.Contains(property.Name))
                property.ShouldSerialize = static (_, _) => false;
            else if (property.Name == "absolute")
                property.ShouldSerialize = static (_, value) => value is not null;
        }
    }

    public static void ReadInsulinAsSent(JsonTypeInfo info)
    {
        if (!typeof(Treatment).IsAssignableFrom(info.Type))
            return;

        info.OnDeserialized = static document =>
        {
            var treatment = (Treatment)document;
            if (!TreatmentTypes.IsTempBasal(treatment.EventType))
                treatment.Amount = null;
        };
    }
}
