using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     What a connector catch takes. A catch that skips one record, lookup or fetch of the source and
///     lets the run go on takes a failure of the source (<see cref="IsSourceFailure"/>,
///     <see cref="IsMalformedRecord"/>); a catch that goes on without a store the connector holds takes
///     the store's failure (<see cref="IsStoreFailure"/>). Anything else is a defect in the connector and
///     fails the run so it is seen. A catch that fails or records the whole type or run takes everything
///     but the caller's cancellation (<see cref="CallerCancellation.IsNot"/>). A catch that takes
///     <see cref="HttpRequestException"/> leaves out a final refusal (<see cref="IsFinalRefusal"/>).
/// </summary>
public static class ConnectorFaults
{
    /// <summary>
    ///     A request a connector client did not send, and would refuse again
    ///     (<see cref="OutboundRefusedException.IsFinal"/>). It is an <see cref="HttpRequestException"/>,
    ///     so a connector catch of that type leaves it out with this filter. It then reaches the run or
    ///     the sign-in, which record its message as the failure and do not send it again.
    /// </summary>
    public static bool IsFinalRefusal(Exception? ex) => ex is OutboundRefusedException { IsFinal: true };

    /// <summary>
    ///     One malformed vendor record: a timestamp or number that will not parse, a value outside the
    ///     range a conversion accepts, a JSON element of the wrong kind, or a missing key. A mapper
    ///     catches these to skip that record and keep the rest of the batch.
    /// </summary>
    public static bool IsMalformedRecord(Exception ex) =>
        ex is FormatException
            or ArgumentException
            or OverflowException
            or InvalidCastException
            or InvalidOperationException
            or KeyNotFoundException
            or JsonException;

    /// <summary>
    ///     A source that did not answer usably: unreachable, refused, timed out, or answered with a
    ///     payload that will not read. A fetch catches these to report its types as not fetched and let
    ///     the rest of the run continue. A cancellation the caller asked for through
    ///     <paramref name="cancellationToken"/> is not one; a timeout surfaces as the same exception type
    ///     without it.
    /// </summary>
    public static bool IsSourceFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or TimeoutException or IOException or InvalidDataException
        || CallerCancellation.IsTimeout(ex, cancellationToken)
        || IsMalformedRecord(ex);

    /// <summary>
    ///     A store the connector holds that did not answer: its database failed
    ///     (<see cref="ConnectorStoreUnavailableException"/>) or the call timed out. A cancellation the
    ///     caller asked for through <paramref name="cancellationToken"/> is not one.
    /// </summary>
    public static bool IsStoreFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is ConnectorStoreUnavailableException || CallerCancellation.IsTimeout(ex, cancellationToken);

    /// <summary>
    ///     The elements of a vendor array a mapper can map. A <c>null</c> element is a malformed record
    ///     too, but dereferencing it raises <see cref="NullReferenceException"/>, which
    ///     <see cref="IsMalformedRecord"/> leaves to fail the run because the same exception also marks a
    ///     connector defect. Mappers drop null elements here, before the loop, instead.
    /// </summary>
    /// <returns>The non-null elements in order; empty when <paramref name="records"/> is <c>null</c>.</returns>
    public static IReadOnlyList<T> NonNullRecords<T>(
        IEnumerable<T?>? records,
        ILogger logger,
        string connectorSource,
        string recordType)
        where T : class
    {
        if (records == null)
            return [];

        var kept = new List<T>();
        var dropped = 0;
        foreach (var record in records)
        {
            if (record == null)
                dropped++;
            else
                kept.Add(record);
        }

        if (dropped > 0)
            logger.LogInformation(
                "[{ConnectorSource}] Dropped {Count} null {RecordType} records",
                connectorSource, dropped, recordType);

        return kept;
    }
}
