using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Polly.CircuitBreaker;
using Polly.Timeout;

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
    ///     The cause <paramref name="ex"/> names, by its kind, its status code or those of an exception
    ///     inside it, or null when none names one. A caller that catches a failure stores this rather than
    ///     <see cref="ConnectorSyncReason.Failed"/> or <see cref="ConnectorSyncReason.FetchFailed"/>.
    /// </summary>
    /// <remarks>
    ///     A failure of a store names nothing about the source, although it can hold the same socket
    ///     failure a request does, so the search ends there. A cancellation names no cause unless it holds
    ///     the <see cref="TimeoutException"/> an <see cref="HttpClient"/> timeout does: Nocturne stops runs
    ///     itself, and not always through the token the catch knows.
    /// </remarks>
    public static ConnectorSyncReason? ReasonOf(Exception? ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is ConnectorStoreUnavailableException or DbException)
                return null;
            if (OwnReasonOf(cause) is { } reason)
                return reason;
        }

        return null;
    }

    /// <summary>
    ///     The status number of the source's answer, from the exception <see cref="ReasonOf(Exception)"/> takes
    ///     the cause from, or null when that failure is not a refused request.
    /// </summary>
    public static int? StatusOf(Exception? ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is ConnectorStoreUnavailableException or DbException)
                return null;
            if (cause is INamesSyncReason named)
                return named.Status;
            if (cause is HttpRequestException { StatusCode: { } status })
                return (int)status;
            if (OwnReasonOf(cause) is not null)
                return null;
        }

        return null;
    }

    private static ConnectorSyncReason? OwnReasonOf(Exception ex) => ex switch
    {
        INamesSyncReason named => named.Reason,
        OutboundRefusedException refusal => refusal.IsFinal ? ReasonOf(refusal) : ConnectorSyncReason.SourceUnreachable,
        UnusableConnectorAddressException or UriFormatException => ConnectorSyncReason.RequestRefused,
        HttpRequestException { StatusCode: { } status } => ReasonOf(status),
        HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => ConnectorSyncReason.AnswerUnreadable,
        HttpRequestException { HttpRequestError: not HttpRequestError.Unknown }
            or HttpIOException or SocketException or TimeoutException or TimeoutRejectedException =>
            ConnectorSyncReason.SourceUnreachable,
        BrokenCircuitException => ConnectorSyncReason.SourceUnavailable,
        JsonException or InvalidDataException => ConnectorSyncReason.AnswerUnreadable,
        _ => null,
    };

    /// <summary>What a request that was not sent names, whether or not a later one can be sent.</summary>
    public static ConnectorSyncReason ReasonOf(OutboundRefusedException refusal) =>
        refusal.IsPrivateAddress ? ConnectorSyncReason.PrivateAddressNotAllowed : ConnectorSyncReason.RequestRefused;

    /// <summary>The cause a refused request's <paramref name="status"/> names, or null when it names none.</summary>
    public static ConnectorSyncReason? ReasonOf(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ConnectorSyncReason.AccessRefused,
        HttpStatusCode.TooManyRequests => ConnectorSyncReason.RateLimited,
        HttpStatusCode.RequestTimeout => ConnectorSyncReason.SourceUnavailable,
        >= HttpStatusCode.InternalServerError => ConnectorSyncReason.SourceUnavailable,
        _ => null,
    };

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
