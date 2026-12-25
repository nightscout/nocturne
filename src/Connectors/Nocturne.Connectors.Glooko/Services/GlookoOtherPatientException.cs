using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
/// The signed-in Glooko user is not the current patient
/// (<see cref="GlookoV3UsersResponse.PatientIsAnotherPerson"/>), so the run stores nothing. It is not a failure of
/// the source (<see cref="ConnectorFaults.IsSourceFailure"/>), which a fetch would skip to go on without the profile.
/// </summary>
public sealed class GlookoOtherPatientException()
    : Exception("The signed-in Glooko user is not the current patient, so no data was stored."), INamesSyncReason
{
    public ConnectorSyncReason Reason => ConnectorSyncReason.GlookoOtherPatient;
}
