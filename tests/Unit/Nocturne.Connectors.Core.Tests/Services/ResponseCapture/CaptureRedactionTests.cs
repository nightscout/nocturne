using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services.ResponseCapture;

public class CaptureRedactionTests
{
    private const string Email = "pat.person@example.com";
    private const string UserName = "patperson77";
    private static readonly string[] Account = [Email, UserName];

    [Fact]
    public void A_json_body_loses_its_credentials_at_any_depth_and_keeps_its_readings()
    {
        const string body = """
            {
              "access_token": "eyJ.access",
              "refresh_token": "r-123",
              "token_type": "Bearer",
              "client_secret": "cs-456",
              "Authorization": "Bearer eyJ.header",
              "Cookie": "session=abc",
              "set-cookie": "sid=def; HttpOnly",
              "user": { "password": "hunter2", "apiKey": "k-789", "sessionId": "s-1" },
              "lastSG": { "sg": 143, "datetime": "2026-12-01T10:15:00.000Z", "trend": "UP" },
              "markers": [ { "type": "TEMP_BASAL", "rate": 0.35, "duration": 30, "idToken": "x" } ]
            }
            """;

        var redacted = JsonDocument.Parse(CaptureRedaction.RedactBody(body, "application/json", [])).RootElement;

        foreach (var name in new[] { "access_token", "refresh_token", "token_type", "client_secret", "Authorization", "Cookie", "set-cookie" })
            redacted.GetProperty(name).GetString().Should().Be(CaptureRedaction.Mask, name);
        redacted.GetProperty("user").GetProperty("password").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("user").GetProperty("apiKey").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("user").GetProperty("sessionId").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("markers")[0].GetProperty("idToken").GetString().Should().Be(CaptureRedaction.Mask);

        var reading = redacted.GetProperty("lastSG");
        reading.GetProperty("sg").GetRawText().Should().Be("143");
        reading.GetProperty("datetime").GetString().Should().Be("2026-12-01T10:15:00.000Z");
        reading.GetProperty("trend").GetString().Should().Be("UP");
        var marker = redacted.GetProperty("markers")[0];
        marker.GetProperty("rate").GetRawText().Should().Be("0.35");
        marker.GetProperty("duration").GetRawText().Should().Be("30");
        marker.GetProperty("type").GetString().Should().Be("TEMP_BASAL");
    }

    [Fact]
    public void A_json_body_loses_the_accounts_email_and_user_name_by_name_and_by_value()
    {
        var body = $$"""
            { "email": "someone@else.example", "username": "other", "patient": { "displayLabel": "{{Email}}", "note": "for {{UserName.ToUpperInvariant()}}" }, "sg": 101 }
            """;

        var text = CaptureRedaction.RedactBody(body, "application/json", Account);
        var redacted = JsonDocument.Parse(text).RootElement;

        redacted.GetProperty("email").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("username").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("patient").GetProperty("displayLabel").GetString().Should().Be(CaptureRedaction.Mask);
        redacted.GetProperty("patient").GetProperty("note").GetString().Should().Be($"for {CaptureRedaction.Mask}");
        redacted.GetProperty("sg").GetRawText().Should().Be("101");
        text.Should().NotContainEquivalentOf(Email).And.NotContainEquivalentOf(UserName);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData(null)]
    public void A_body_that_is_one_bare_json_string_is_masked_whole(string? mediaType) =>
        CaptureRedaction.RedactBody("\"3f2a9c1e-session\"", mediaType, []).Should().Be($"\"{CaptureRedaction.Mask}\"");

    [Fact]
    public void A_form_body_loses_its_credentials_and_account_and_keeps_the_rest_as_sent()
    {
        var body = $"grant_type=refresh_token&refresh_token=r-123&client_secret=cs&password=hunter2&remember&={UserName}" +
            $"&username={Uri.EscapeDataString(Email)}&login_hint={Uri.EscapeDataString(Email)}" +
            "&from=2026-12-01T00%3A00%3A00Z&count=288";

        var redacted = CaptureRedaction.RedactBody(body, "application/x-www-form-urlencoded", Account);

        var fields = redacted.Split('&').Where(f => f.Contains('=')).Select(f => f.Split('='))
            .ToDictionary(f => f[0], f => Uri.UnescapeDataString(f[1]));
        redacted.Split('&').Should().Contain("remember");
        fields[""].Should().Be(CaptureRedaction.Mask);
        fields["refresh_token"].Should().Be(CaptureRedaction.Mask);
        fields["client_secret"].Should().Be(CaptureRedaction.Mask);
        fields["password"].Should().Be(CaptureRedaction.Mask);
        fields["username"].Should().Be(CaptureRedaction.Mask);
        fields["login_hint"].Should().Be(CaptureRedaction.Mask);
        fields["grant_type"].Should().Be("refresh_token");
        redacted.Should().Contain("from=2026-12-01T00%3A00%3A00Z").And.Contain("count=288");
    }

    [Fact]
    public void An_xml_body_loses_its_secret_elements_and_account()
    {
        var body = $"<soap:Envelope><soap:Body><LoginResult><AuthToken>t-1</AuthToken><Password>p</Password>" +
            "<ns:SessionToken kind=\"long\">t-2</ns:SessionToken>" +
            $"<UserEmail>{Email}</UserEmail><Glucose>154</Glucose></LoginResult></soap:Body></soap:Envelope>";

        var redacted = CaptureRedaction.RedactBody(body, "text/xml", Account);

        redacted.Should().Contain($"<AuthToken>{CaptureRedaction.Mask}</AuthToken>")
            .And.Contain($"<Password>{CaptureRedaction.Mask}</Password>")
            .And.Contain($"<ns:SessionToken kind=\"long\">{CaptureRedaction.Mask}</ns:SessionToken>")
            .And.Contain("<Glucose>154</Glucose>")
            .And.NotContain(Email);
    }

    /// <summary>MyLife's SOAP sign-in answers its auth token as JSON text inside <c>LoginResult</c>.</summary>
    [Theory]
    [InlineData("""{"UserId":4021,"AuthToken":"tok-5f1e","Status":0}""")]
    [InlineData("{&quot;UserId&quot;:4021,&quot;AuthToken&quot;:&quot;tok-5f1e&quot;,&quot;Status&quot;:0}")]
    public void Json_held_in_an_xml_element_loses_its_credentials(string payload)
    {
        var body = "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" +
            $"<LoginResponse xmlns=\"http://tempuri.org/\"><LoginResult encoding=\"json\">{payload}</LoginResult></LoginResponse>" +
            "</s:Body></s:Envelope>";

        var redacted = CaptureRedaction.RedactBody(body, "text/xml", Account);

        redacted.Should().NotContain("tok-5f1e").And.Contain("4021").And.Contain("<LoginResult encoding=\"json\">");
        var result = System.Xml.Linq.XDocument.Parse(redacted).Descendants().Single(e => e.Name.LocalName == "LoginResult");
        JsonDocument.Parse(result.Value).RootElement.GetProperty("AuthToken").GetString().Should().Be(CaptureRedaction.Mask);
    }

    [Fact]
    public void A_numeric_account_value_is_replaced_only_as_a_whole_number()
    {
        const string body = """<Result>{"PatientId":"4021","EventTime":"40211234","sg":140210}</Result> 4021""";

        var redacted = CaptureRedaction.RedactBody(body, "text/xml", ["4021"]);

        redacted.Should().Contain($"&quot;PatientId&quot;:&quot;{CaptureRedaction.Mask}&quot;")
            .And.Contain("&quot;EventTime&quot;:&quot;40211234&quot;").And.Contain("140210")
            .And.EndWith($"</Result> {CaptureRedaction.Mask}");
    }

    [Fact]
    public void A_string_in_an_xml_element_is_kept_as_sent() =>
        CaptureRedaction.RedactBody("<Comment>\"Hi\"</Comment>", "text/xml", Account)
            .Should().Be("<Comment>\"Hi\"</Comment>");

    [Fact]
    public void A_json_string_redaction_cannot_read_is_not_kept() =>
        CaptureRedaction.RedactBody("""{"note":"ab\ud83d","sg":120}""", "application/json", Account)
            .Should().Be(CaptureRedaction.Unredactable);

    [Fact]
    public void An_xml_element_whose_json_has_nothing_to_redact_is_kept_as_sent()
    {
        const string body = "<Result>{\"sg\":120,\"at\":\"2026-12-01T10:15:00Z\"}</Result>";

        CaptureRedaction.RedactBody(body, "text/xml", Account).Should().Be(body);
    }

    [Fact]
    public void A_json_object_that_repeats_a_name_is_redacted_under_each()
    {
        const string body = """{"sg":118,"sg":121,"access_token":"t-first","access_token":"t-second"}""";

        var redacted = CaptureRedaction.RedactBody(body, "application/json", Account);

        redacted.Should().Be($$"""{"sg":118,"sg":121,"access_token":"{{CaptureRedaction.Mask}}","access_token":"{{CaptureRedaction.Mask}}"}""");
    }

    [Fact]
    public void A_json_value_that_is_not_redacted_is_kept_as_the_upstream_wrote_it()
    {
        const string body = """{"note":"café \/ bolus","rate":1.50,"at":"2026-12-01T10:15:00+01:00"}""";

        CaptureRedaction.RedactBody(body, "application/json", Account).Should().Be(body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    public void A_json_array_is_redacted_whatever_its_media_type(string? mediaType)
    {
        var redacted = CaptureRedaction.RedactBody("""  [{"token":"t-1","sg":120}]""", mediaType, []);

        var item = JsonDocument.Parse(redacted).RootElement[0];
        item.GetProperty("token").GetString().Should().Be(CaptureRedaction.Mask);
        item.GetProperty("sg").GetRawText().Should().Be("120");
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("42")]
    public void A_body_with_nothing_to_redact_is_kept_as_sent(string body) =>
        CaptureRedaction.RedactBody(body, "application/json", Account).Should().Be(body);

    [Fact]
    public void An_account_value_of_three_characters_is_replaced_and_one_of_two_is_not()
    {
        CaptureRedaction.RedactBody("pat ab", "text/plain", ["pat", "ab"]).Should().Be($"{CaptureRedaction.Mask} ab");
    }

    [Fact]
    public void Text_that_is_not_json_loses_the_account_values()
    {
        var redacted = CaptureRedaction.RedactBody($"Welcome back, {UserName}", "text/html", Account);

        redacted.Should().Be($"Welcome back, {CaptureRedaction.Mask}");
    }

    [Fact]
    public void A_url_loses_its_user_information_secret_query_values_and_account()
    {
        var uri = new Uri(
            $"https://user:pw@carelink.example/patient/{UserName}/by/{Uri.EscapeDataString(Email)}/data?token=abc&api_key=k&username={Uri.EscapeDataString(Email)}" +
            "&startDate=2026-12-01T00:00:00Z&limit=10");

        var redacted = CaptureRedaction.RedactUrl(uri, Account);

        redacted.Should().NotContain("user:pw").And.NotContain("abc").And.NotContain("=k&")
            .And.NotContain(UserName).And.NotContain(Uri.EscapeDataString(Email)).And.NotContain(Email);
        redacted.Should().Contain("startDate=2026-12-01T00:00:00Z").And.Contain("limit=10");
    }

    [Theory]
    [InlineData("access_token")]
    [InlineData("X-Auth-Token")]
    [InlineData("client.secret")]
    [InlineData("PASSWORD")]
    [InlineData("set-cookie")]
    [InlineData("email")]
    [InlineData("Email_Address")]
    [InlineData("mail")]
    [InlineData("userName")]
    [InlineData("login")]
    [InlineData("loginName")]
    [InlineData("patientUsername")]
    [InlineData("Session")]
    public void A_credential_or_identity_name_is_secret(string name) =>
        CaptureRedaction.IsSecretName(name).Should().BeTrue();

    [Theory]
    [InlineData("sg")]
    [InlineData("datetime")]
    [InlineData("rate")]
    [InlineData("state")]
    [InlineData("code")]
    [InlineData("sessionStart")]
    [InlineData("medicalDeviceTime")]
    public void A_clinical_or_status_name_is_not_secret(string name) =>
        CaptureRedaction.IsSecretName(name).Should().BeFalse();
}
