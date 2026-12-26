using System.Security;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations.Constants;
using Nocturne.Connectors.MyLife.Models;

namespace Nocturne.Connectors.MyLife.Services;

public class MyLifeSoapClient(HttpClient httpClient, ILogger<MyLifeSoapClient> logger)
{
    public async Task<MyLifeLocation?> GetUserLocationAsync(string login, CancellationToken cancellationToken)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body>" +
            "<GetUser20 xmlns=\"http://tempuri.org/\">" +
            $"<login>{SecurityElement.Escape(login)}</login>" +
            "</GetUser20>" +
            "</s:Body>" +
            "</s:Envelope>";

        var response = await PostSoapAsync(
            MyLifeConstants.UserLocationServiceUrl,
            MyLifeConstants.SoapActions.GetUser20,
            body,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(response)) return null;

        var payload = ExtractSoapResult(response, "GetUser20Result");
        if (string.IsNullOrWhiteSpace(payload)) return null;

        return JsonSerializer.Deserialize<MyLifeLocation>(payload);
    }

    public async Task<MyLifeLoginResult?> LoginAsync(
        string serviceUrl,
        int appPlatform,
        int appVersion,
        string user,
        string password,
        CancellationToken cancellationToken)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body>" +
            "<Login xmlns=\"http://tempuri.org/\">" +
            $"<appPlatform>{appPlatform}</appPlatform>" +
            $"<appVersion>{appVersion}</appVersion>" +
            $"<user>{SecurityElement.Escape(user)}</user>" +
            $"<password>{SecurityElement.Escape(password)}</password>" +
            "</Login>" +
            "</s:Body>" +
            "</s:Envelope>";

        var url = CombineUrl(serviceUrl, MyLifeConstants.ServicePaths.AuthService);

        var response = await PostSoapAsync(
            url,
            MyLifeConstants.SoapActions.Login,
            body,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(response)) return null;

        var payload = ExtractSoapResult(response, "LoginResult");
        return string.IsNullOrWhiteSpace(payload) ? null : JsonSerializer.Deserialize<MyLifeLoginResult>(payload);
    }

    public async Task<IReadOnlyList<MyLifePatient>> SyncPatientListAsync(
        string serviceUrl,
        string authToken,
        CancellationToken cancellationToken)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body>" +
            "<SyncPatientList xmlns=\"http://tempuri.org/\">" +
            "<patientsToDelete xmlns:d4p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" />" +
            "<patientIds xmlns:d4p1=\"http://schemas.microsoft.com/2003/10/Serialization/Arrays\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\" />" +
            $"<authToken>{SecurityElement.Escape(authToken)}</authToken>" +
            "</SyncPatientList>" +
            "</s:Body>" +
            "</s:Envelope>";

        var url = CombineUrl(serviceUrl, MyLifeConstants.ServicePaths.SyncService);

        var response = await PostSoapAsync(
            url,
            MyLifeConstants.SoapActions.SyncPatientList,
            body,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(response)) return Array.Empty<MyLifePatient>();

        var payload = ExtractSoapResult(response, "SyncPatientListResult");
        if (string.IsNullOrWhiteSpace(payload)) return Array.Empty<MyLifePatient>();

        var result = JsonSerializer.Deserialize<List<MyLifePatient>>(payload);
        if (result == null) return Array.Empty<MyLifePatient>();
        return result;
    }

    public async Task<string?> SyncEventsAsync(
        string serviceUrl,
        string patientId,
        string authToken,
        string month,
        CancellationToken cancellationToken)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body>" +
            "<SyncEvents xmlns=\"http://tempuri.org/\">" +
            $"<patientId>{SecurityElement.Escape(patientId)}</patientId>" +
            $"<month>{SecurityElement.Escape(month)}</month>" +
            $"<authToken>{SecurityElement.Escape(authToken)}</authToken>" +
            "</SyncEvents>" +
            "</s:Body>" +
            "</s:Envelope>";

        return await PostSyncAsync(
            serviceUrl, MyLifeConstants.SoapActions.SyncEvents, body, "SyncEventsResult", cancellationToken);
    }

    public async Task<string?> SyncPumpSettingsAsync(
        string serviceUrl,
        string patientId,
        string authToken,
        CancellationToken cancellationToken)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
            "<s:Body>" +
            "<SyncPumpSettings xmlns=\"http://tempuri.org/\">" +
            $"<patientId>{SecurityElement.Escape(patientId)}</patientId>" +
            $"<authToken>{SecurityElement.Escape(authToken)}</authToken>" +
            "</SyncPumpSettings>" +
            "</s:Body>" +
            "</s:Envelope>";

        return await PostSyncAsync(
            serviceUrl, MyLifeConstants.SoapActions.SyncPumpSettings, body, "SyncPumpSettingsResult", cancellationToken);
    }

    private async Task<string> PostSoapAsync(
        string url,
        string action,
        string body,
        CancellationToken cancellationToken)
    {
        var response = await SendSoapAsync(url, action, body, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        ThrowIfFailed(response, action);
        return content;
    }

    private async Task<HttpResponseMessage> SendSoapAsync(
        string url, string action, string body, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            logger.LogError("SOAP request rejected: URL must use HTTPS. Got scheme {Scheme}", Uri.TryCreate(url, UriKind.Absolute, out var rejected) ? rejected.Scheme : "invalid");
            throw new UnusableConnectorAddressException(
                $"MyLife service URL for {action} is unusable; it must be an absolute HTTPS URL");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("SOAPAction", action);
        request.Content = new StringContent(body, Encoding.UTF8, "text/xml");

        return await httpClient.SendAsync(request, cancellationToken);
    }

    private void ThrowIfFailed(HttpResponseMessage response, string action)
    {
        if (response.IsSuccessStatusCode) return;

        logger.LogWarning("MyLife SOAP request failed {StatusCode}", response.StatusCode);

        // An empty return means "this call returned nothing", which cannot express why. Callers have
        // to tell a rejected token, a refused request and a sick server apart — to drop the token, to
        // stop asking, or to try again — so every failed status leaves as an exception carrying it.
        throw new HttpRequestException(
            $"MyLife rejected the {action} request with HTTP {(int)response.StatusCode}",
            null,
            response.StatusCode);
    }

    private string? ExtractSoapResult(string xml, string elementName)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var element = doc.Descendants().FirstOrDefault(x => x.Name.LocalName == elementName);
            return element?.Value;
        }
        catch (XmlException ex)
        {
            logger.LogWarning(ex, "Failed to parse SOAP XML response for element {ElementName}", elementName);
            return null;
        }
    }

    /// <returns>The text of the result element, or null when mylife holds nothing to send.</returns>
    /// <exception cref="InvalidDataException">The answer is no SOAP envelope, or is a SOAP fault.</exception>
    private async Task<string?> PostSyncAsync(
        string serviceUrl, string action, string body, string resultElement, CancellationToken cancellationToken)
    {
        var response = await SendSoapAsync(
            CombineUrl(serviceUrl, MyLifeConstants.ServicePaths.SyncService), action, body, cancellationToken);
        ThrowIfFailed(response, action);

        string content;
        try
        {
            content = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // How HttpContent refuses to read text in a charset .NET does not know.
            throw new InvalidDataException("its charset is not known", ex);
        }

        return string.IsNullOrWhiteSpace(content) ? null : ReadSoapResult(content, resultElement);
    }

    private static string? ReadSoapResult(string xml, string elementName)
    {
        XElement? envelope;
        try
        {
            envelope = XDocument.Parse(xml).Root;
        }
        catch (XmlException ex)
        {
            // The message of the inner exception would quote names out of the answer, and it is logged.
            throw new InvalidDataException($"it is not XML (line {ex.LineNumber}, position {ex.LinePosition})");
        }

        if (envelope?.Name.LocalName != "Envelope")
            throw new InvalidDataException("it is not a SOAP envelope");

        if (envelope.Elements().Elements().Any(element => element.Name.LocalName == "Fault"))
            throw new InvalidDataException("it is a SOAP fault");

        return envelope.Descendants().FirstOrDefault(element => element.Name.LocalName == elementName)?.Value;
    }

    private static string CombineUrl(string serviceUrl, string path)
    {
        var baseUrl = serviceUrl.TrimEnd('/');
        var suffix = path.TrimStart('/');
        return $"{baseUrl}/{suffix}";
    }
}