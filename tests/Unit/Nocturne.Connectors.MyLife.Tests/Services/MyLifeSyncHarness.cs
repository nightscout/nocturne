using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
/// A MyLife connector wired to stubbed SOAP endpoints, so a test drives the real sync flow from an
/// established session onwards.
/// </summary>
internal static class MyLifeSyncHarness
{
    public const string ServiceUrl = "https://svc.example";

    public static (MyLifeConnectorService Service, IConnectorTokenCache TokenCache,
        MyLifeAuthTokenProvider TokenProvider) BuildService(
        HttpClient http,
        Guid tenantId,
        Func<MyLifeSoapClient, MyLifeSyncService>? syncServiceFactory = null,
        IConnectorPublisher? publisher = null,
        TimeProvider? clock = null,
        ILogger<MyLifeConnectorService>? logger = null)
    {
        var resolver = new ConnectorServerResolver<MyLifeConnectorConfiguration>(null, null, null);

        var tenantAccessor = SettableTenantAccessor.Resolved(tenantId);

        var soapClient = new MyLifeSoapClient(http, NullLogger<MyLifeSoapClient>.Instance);
        var tokenCache = new ConnectorTokenCache(clock ?? TimeProvider.System);
        var tokenProvider = new MyLifeAuthTokenProvider(
            http,
            tokenCache,
            resolver,
            tenantAccessor,
            soapClient,
            NullLogger<MyLifeAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            clock ?? TimeProvider.System);
        var syncService = syncServiceFactory?.Invoke(soapClient)
            ?? new MyLifeSyncService(soapClient, NullLogger<MyLifeSyncService>.Instance);

        var service = new MyLifeConnectorService(
            http,
            resolver,
            logger ?? NullLogger<MyLifeConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            tokenProvider,
            new MyLifeEventProcessor(),
            syncService,
            clock ?? TimeProvider.System,
            publisher);

        return (service, tokenCache, tokenProvider);
    }
}

/// <summary>
/// Stubs the MyLife SOAP endpoints, routing by SOAPAction. Returns a valid location, login, and
/// single-patient list; events and pump-settings return no result element so the sync completes
/// with no data (and never reaches the archive-decryption path), unless <see cref="Answers"/> holds another body.
/// </summary>
internal sealed class SoapStubHandler(
    bool loginSucceeds, HttpStatusCode syncStatus = HttpStatusCode.OK) : HttpMessageHandler
{
    private static readonly XNamespace Service = "http://tempuri.org/";

    /// <summary>The patients the account can see, as the JSON mylife answers with.</summary>
    public string Patients { get; init; } = "[{\"OnlinePatientId\":\"patient-1\",\"EmailNewPatient\":\"user@example.com\"}]";

    /// <summary>The patient and the token that each request for the data of a patient named.</summary>
    public List<(string Operation, string PatientId, string AuthToken)> Asked { get; } = [];

    /// <summary>Runs before each request is answered, with its SOAPAction.</summary>
    public Func<string, Task>? BeforeAnswer { get; set; }

    /// <summary>The key of the pump settings in <see cref="Answers"/>.</summary>
    public const string PumpSettings = "pump-settings";

    /// <summary>The body to answer a month (yyyyMM) or the <see cref="PumpSettings"/> with.</summary>
    public Dictionary<string, string> Answers { get; } = [];

    /// <summary>The charset that <see cref="Answers"/> under these keys are said to be in.</summary>
    public Dictionary<string, string> Charsets { get; } = [];

    /// <summary>The months asked for, in order.</summary>
    public List<string> AskedMonths { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var action = request.Headers.TryGetValues("SOAPAction", out var values)
            ? values.FirstOrDefault() ?? string.Empty
            : string.Empty;

        var sent = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (sent.Descendants(Service + "patientId").SingleOrDefault() is { } patient)
            Asked.Add((patient.Parent!.Name.LocalName, patient.Value, patient.Parent.Element(Service + "authToken")!.Value));

        if (BeforeAnswer is { } before)
            await before(action);

        var (status, body) = Respond(action);
        var key = PumpSettings;
        if (action.EndsWith("/SyncEvents", StringComparison.Ordinal))
        {
            key = sent.Descendants(Service + "month").Single().Value;
            AskedMonths.Add(key);
        }

        if (action.Contains("SyncEvents") || action.Contains("SyncPumpSettings"))
            body = Answers.GetValueOrDefault(key, body);

        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml")
        };
        if (action.Contains("SyncEvents") || action.Contains("SyncPumpSettings"))
            response.Content.Headers.ContentType!.CharSet = Charsets.GetValueOrDefault(key, "utf-8");
        return response;
    }

    private (HttpStatusCode Status, string Body) Respond(string action)
    {
        if (action.Contains("GetUser20"))
            return (HttpStatusCode.OK, Envelope("GetUser20Result",
                $"{{\"Country20\":{{\"ServiceUrl\":\"{MyLifeSyncHarness.ServiceUrl}\",\"RestServiceUrl\":\"https://rest.example\"}}}}"));

        if (action.Contains("SyncPatientList"))
            return (HttpStatusCode.OK, Envelope("SyncPatientListResult", Patients));

        if (action.Contains("Login"))
            return loginSucceeds
                ? (HttpStatusCode.OK, Envelope("LoginResult", "{\"UserId\":\"user-1\",\"AuthToken\":\"tok-123\"}"))
                : (HttpStatusCode.Unauthorized, string.Empty);

        // SyncEvents / SyncPumpSettings: no result element → treated as "no data".
        return (syncStatus,
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>");
    }

    public static string Envelope(string element, string innerJson) =>
        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>"
        + $"<{element}>{innerJson}</{element}></s:Body></s:Envelope>";
}
