using System.Net.Sockets;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The limit every outbound alert delivery call shares. Delivery is awaited inside the evaluation
/// pass, so a target that never answers holds the pass, and past the owed lease a second pass can
/// send the same opening again. The client does not retry: a second POST of an alert is not idempotent.
/// </summary>
internal static class AlertDeliveryClient
{
    /// <summary>How long one delivery call may take before it counts as failed.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static IHttpClientBuilder AddAlertDeliveryClient(this IServiceCollection services, string name) =>
        services.AddHttpClient(name, client => client.Timeout = Timeout);

    /// <summary>
    /// Why a call got no answer, for a log line or a delivery's error. The message of the exception names
    /// the host and the port it was for, so it is not shown.
    /// </summary>
    public static string FaultOf(Exception failure) => failure switch
    {
        HttpRequestException { InnerException: SocketException socket } http => $"{http.HttpRequestError} ({socket.SocketErrorCode})",
        HttpRequestException { InnerException: { } inner } http => $"{http.HttpRequestError} ({inner.GetType().Name})",
        HttpRequestException http => http.HttpRequestError.ToString(),
        _ => failure.GetType().Name,
    };
}
