using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>A window of pump dates the pump-logs API did not answer for. What it holds is not known, so it never reads as empty.</summary>
/// <param name="From">The first pump date.</param>
/// <param name="Through">The last pump date.</param>
/// <param name="Fault">
/// Why, when the source had a fault or gave no answer at all, which can be an outage and fails the run. <c>null</c>
/// when it answered this window with nothing usable, such as a refusal or an empty body.
/// </param>
/// <param name="Asked">Whether a request for it reached the source: a read can end before its turn.</param>
public sealed record TandemUnansweredWindow(DateTime From, DateTime Through, ConnectorSyncReason? Fault = null, bool Asked = true);
