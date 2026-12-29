using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Infrastructure.Data.Converters;

/// <summary>
/// Stores a <see cref="ConnectorSyncReason"/> by its name, and reads every name a row can hold: a name an older
/// build wrote as the member that took its place, and one this build does not define as
/// <see cref="ConnectorSyncReason.Failed"/>, so that a row another build wrote never fails the read.
/// </summary>
internal sealed class ConnectorSyncReasonConverter()
    : ValueConverter<ConnectorSyncReason, string>(reason => reason.ToString(), name => Read(name))
{
    public static ConnectorSyncReason Read(string name) => name switch
    {
        "LibreLinkUpFollowsSeveral" => ConnectorSyncReason.PatientNotChosen,
        "LibreLinkUpPersonNotFollowed" or "EversensePersonNotFollowed" => ConnectorSyncReason.PatientNotFound,
        _ => StoredEnumName.Read<ConnectorSyncReason>(name) ?? ConnectorSyncReason.Failed,
    };
}
