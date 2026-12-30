using System.Collections.Specialized;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using SocketIOClient;
using SocketIOClient.Common;
using SocketIOClient.Exceptions;
using SocketIOClient.Protocol.WebSocket;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>
///     <see cref="IGlookoXtDataClient"/> over the real Socket.IO endpoint: websocket transport only,
///     Engine.IO v4, the JWT in the handshake query, no auto-reconnect. A sync opens a session,
///     drains its windows and closes it, and a dropped socket is a failed sync to retry next cycle
///     rather than a background reconnect loop per tenant. The socket connects only through the
///     <see cref="GlookoXtConstants.RealtimeHttpClientName"/> connector client
///     (<see cref="ConnectorClientHandler.Guarded"/>): with any other under that name, the connect
///     fails before a request leaves.
/// </summary>
public class GlookoXtSocketDataClient(
    IHttpClientFactory clients,
    IHttpMessageHandlerFactory handlers,
    ILogger<GlookoXtSocketDataClient> logger) : IGlookoXtDataClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IGlookoXtSession> ConnectAsync(string serverUrl, string token, CancellationToken ct)
    {
        var options = new SocketIOOptions
        {
            Transport = TransportProtocol.WebSocket,
            AutoUpgrade = false,
            EIO = EngineIO.V4,
            Reconnection = false,
            ConnectionTimeout = GlookoXtConstants.RequestTimeout,
            Query = new NameValueCollection { ["token"] = token },
        };

        var socket = NewClient(new Uri(serverUrl), options, clients, handlers);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GlookoXtConstants.RequestTimeout);
            await socket.ConnectAsync(timeout.Token);
            return new Session(socket, logger);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            if (!CallerCancellation.IsNot(ex, ct))
                throw;

            // The socket and its client each wrap it, and those who record it know it only by its own type.
            if (ex.GetBaseException() is var origin && ConnectorFaults.IsFinalRefusal(origin))
                ExceptionDispatchInfo.Throw(origin);

            var refused = RefusesTheToken(ex);
            logger.LogWarning(
                "Glooko XT opened no session (refused: {Refused}): {Answer}", refused,
                FoldedText.Capped(ex.GetBaseException().Message.Replace(token, "(token)", StringComparison.Ordinal), 200));
            throw refused
                ? new GlookoXtSessionException(
                    ConnectorSyncReason.SignInReconnectRequired, "Glooko XT refused the session, so its token is not valid now.", ex)
                : new GlookoXtSessionException(
                    ConnectorSyncReason.SignInUnavailable, "Glooko XT did not open a session.", ex);
        }
    }

    /// <summary>
    ///     Whether the server itself refused the session: over the open connection, which is the one failure with no
    ///     inner exception, or with a 401 in place of it.
    /// </summary>
    private static bool RefusesTheToken(Exception ex) =>
        ex is ConnectionException
        && (ex.InnerException is null
            || ex.GetBaseException() is WebSocketException refusal && refusal.Message.Contains("'401'", StringComparison.Ordinal));

    /// <summary>
    ///     A Socket.IO client whose WebSocket and any polling request go through the handlers of the
    ///     <see cref="GlookoXtConstants.RealtimeHttpClientName"/> connector client, with its default
    ///     headers (<see cref="ConnectorClientWebSocket"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The client under that name is not a connector client; thrown when the socket connects.
    /// </exception>
    internal static SocketIO NewClient(
        Uri server,
        SocketIOOptions options,
        IHttpClientFactory clients,
        IHttpMessageHandlerFactory handlers) =>
        new(server, options, services =>
        {
            services.AddSingleton(_ => ConnectorClientHandler.GuardedClient(
                clients, handlers, GlookoXtConstants.RealtimeHttpClientName));
            services.AddScoped<IWebSocketClient>(provider => new ConnectorClientWebSocket(
                handlers,
                GlookoXtConstants.RealtimeHttpClientName,
                provider.GetRequiredService<HttpClient>().DefaultRequestHeaders));
        });

    /// <summary>
    ///     The records of a <c>GET_COLLECTED_DATA</c> answer, which has arrived as an object with
    ///     <c>collected_data</c>, as a bare array, and as either of those in a JSON string.
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     Any other answer. It must not read as a window with no records: what is stored there would count as gone.
    /// </exception>
    public static IReadOnlyList<GlookoXtRecord> ParseCollectedData(JsonElement element)
    {
        var data = Unwrapped(element, GlookoXtConstants.Events.GetCollectedData);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("collected_data", out var records))
            data = records;
        return data.ValueKind == JsonValueKind.Array
            ? data.Deserialize<List<GlookoXtRecord>>(Json)!
            : throw Unexpected(GlookoXtConstants.Events.GetCollectedData);
    }

    /// <summary>The CSV text of an <c>EXPORT_RECORDS</c> answer: the <c>export</c> of an object, or the text alone.</summary>
    /// <exception cref="InvalidDataException">Any other answer.</exception>
    public static string ParseExportCsv(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String && element.GetString()!.TrimStart() is var text && !text.StartsWith('{'))
            return text;

        var data = Unwrapped(element, GlookoXtConstants.Events.ExportRecords);
        return data.ValueKind == JsonValueKind.Object
               && data.TryGetProperty("export", out var export) && export.ValueKind == JsonValueKind.String
            ? export.GetString()!
            : throw Unexpected(GlookoXtConstants.Events.ExportRecords);
    }

    private static JsonElement Unwrapped(JsonElement element, string eventName)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            using var nested = JsonDocument.Parse(element.GetString()!);
            element = nested.RootElement.Clone();
        }

        return element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null
            ? throw new InvalidDataException($"Glooko XT answered {eventName} with an error.")
            : element;
    }

    private static InvalidDataException Unexpected(string eventName) =>
        new($"Glooko XT answered {eventName} with something that does not read.");

    /// <summary>The catalogue entries of a <c>GET_PRODUCTS</c> answer, flattened across brands; same shapes as <see cref="ParseCollectedData"/>.</summary>
    public static IReadOnlyList<GlookoXtProduct> ParseProducts(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (string.IsNullOrWhiteSpace(text)) return [];
            using var nested = JsonDocument.Parse(text);
            return ParseProducts(nested.RootElement.Clone());
        }

        if (element.ValueKind != JsonValueKind.Object) return [];

        var response = element.Deserialize<GlookoXtProductsResponse>(Json);
        return response?.Brands?
            .SelectMany(b => (b.Products ?? []).Select(p =>
            {
                if (!string.IsNullOrWhiteSpace(b.Name) && !string.IsNullOrWhiteSpace(p.Name)
                    && !p.Name.Contains(b.Name, StringComparison.OrdinalIgnoreCase))
                    p.Name = $"{b.Name} {p.Name}";
                return p;
            }))
            .Where(p => p.Id is not null && !string.IsNullOrWhiteSpace(p.Name))
            .ToList() ?? [];
    }

    /// <summary>ISO-8601 UTC with milliseconds, the exact shape the app formats <c>recorded_at</c> in.</summary>
    public static string FormatUtc(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Session(SocketIO socket, ILogger logger) : IGlookoXtSession
    {
        public async Task<IReadOnlyList<GlookoXtRecord>> GetCollectedDataAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct)
        {
            var payload = new Dictionary<string, string>
            {
                ["start_time"] = FormatUtc(fromUtc),
                ["end_time"] = FormatUtc(toUtc),
            };

            var element = await EmitAsync(GlookoXtConstants.Events.GetCollectedData, payload, ct);
            var records = ParseCollectedData(element);
            logger.LogDebug("Glooko XT returned {Count} records for {From:O}..{To:O}", records.Count, fromUtc, toUtc);
            return records;
        }

        /// <summary>One request/acknowledgement round trip, bounded by <see cref="GlookoXtConstants.RequestTimeout"/>.</summary>
        private async Task<JsonElement> EmitAsync(string eventName, object payload, CancellationToken ct)
        {
            var ack = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnDisconnected(object? _, string reason) =>
                ack.TrySetException(new InvalidOperationException($"Glooko XT closed the connection: {reason}"));

            socket.OnDisconnected += OnDisconnected;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(GlookoXtConstants.RequestTimeout);
                using var registration = timeout.Token.Register(() => ack.TrySetCanceled(timeout.Token));

                await socket.EmitAsync(eventName, [payload], message =>
                {
                    try
                    {
                        ack.TrySetResult(message.GetValue<JsonElement>(0).Clone());
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
                    {
                        ack.TrySetException(ex);
                    }

                    return Task.CompletedTask;
                }, timeout.Token);

                return await ack.Task;
            }
            catch (OperationCanceledException ex) when (CallerCancellation.IsTimeout(ex, ct))
            {
                throw new TimeoutException(
                    $"Glooko XT did not answer {eventName} within {GlookoXtConstants.RequestTimeout.TotalSeconds:0} seconds.");
            }
            finally
            {
                socket.OnDisconnected -= OnDisconnected;
            }
        }

        public async Task<IReadOnlyList<GlookoXtProduct>> GetProductsAsync(string productType, CancellationToken ct)
        {
            var element = await EmitAsync(GlookoXtConstants.Events.GetProducts,
                new Dictionary<string, string> { ["product_type"] = productType }, ct);
            return ParseProducts(element);
        }

        public async Task<GlookoXtExport> ExportRecordsAsync(
            DateOnly firstDay, DateOnly lastDay, string? accountZone, CancellationToken ct)
        {
            var element = await EmitAsync(GlookoXtConstants.Events.ExportRecords, new Dictionary<string, string>
            {
                ["start_date"] = firstDay.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["end_date"] = lastDay.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            }, ct);

            var csv = ParseExportCsv(element);
            var export = GlookoXtExportParser.Parse(csv, accountZone);
            logger.LogDebug("Glooko XT export returned {Count} rows for {From}..{To}", export.Rows.Count, firstDay, lastDay);
            return export;
        }

        public async Task<GlookoXtAccount?> GetAccountAsync(CancellationToken ct)
        {
            var element = await EmitAsync(GlookoXtConstants.Events.GetUserData, new Dictionary<string, string>(), ct);
            return GlookoXtAccount.TryParse(element);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (socket.Connected)
                    await socket.DisconnectAsync();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Glooko XT socket did not close cleanly");
            }
            finally
            {
                socket.Dispose();
            }
        }
    }
}
