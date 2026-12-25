using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Notifications.External;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Notifications.External;

public class ExternalNotificationRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);

    private static ExternalNotificationRequest Valid() => new()
    {
        Key = "plan.renewal:2026-12",
        Title = "Your plan renews soon",
        Body = "It renews on 1 December.\nNo action is needed.",
    };

    private static string? Error(ExternalNotificationRequest request, params string[] domains) =>
        ExternalNotificationRules.Validate(request, domains, Now, out _)?.Error;

    [Fact]
    public void AValidNoticeExpiresInThirtyDays()
    {
        ExternalNotificationRules.Validate(Valid(), [], Now, out var expiresAt).Should().BeNull();
        expiresAt.Should().Be(Now.AddDays(30));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("slash/")]
    public void AKeyOutsideTheAlphabetIsRefused(string key)
    {
        var request = Valid();
        request.Key = key;
        Error(request).Should().Be("invalid_key");
    }

    [Fact]
    public void AKeyLongerThanAHundredIsRefused()
    {
        var request = Valid();
        request.Key = new string('k', 101);
        Error(request).Should().Be("invalid_key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    [InlineData("bell\u0007")]
    [InlineData("bidi‮")]
    public void ATitleThatIsNotOneLineOfTextIsRefused(string title)
    {
        var request = Valid();
        request.Title = title;
        Error(request).Should().Be("invalid_title");
    }

    [Fact]
    public void ABodyOverFiveHundredCharactersIsRefused()
    {
        var request = Valid();
        request.Body = new string('b', 501);
        Error(request).Should().Be("invalid_body");
    }

    [Fact]
    public void MarkupInTheBodyIsKeptAsText()
    {
        var request = Valid();
        request.Body = "<script>alert(1)</script>";
        Error(request).Should().BeNull("the tray shows it as text, never as markup");
    }

    [Theory]
    [InlineData("https://nocturne.run/plan")]
    [InlineData("https://billing.nocturne.run/plan?x=1")]
    [InlineData("https://BILLING.Nocturne.Run/plan")]
    public void ALinkOnAnAllowedDomainOrASubdomainPasses(string url)
    {
        var request = Valid();
        request.Link = new ExternalNotificationLink { Label = "See your plan", Url = url };
        Error(request, "nocturne.run").Should().BeNull();
    }

    [Theory]
    [InlineData("https://evil.example/plan")]
    [InlineData("https://nocturne.run.evil.example/plan")]
    [InlineData("https://evilnocturne.run/plan")]
    public void ALinkOffTheAllowedDomainsIsRefused(string url)
    {
        var request = Valid();
        request.Link = new ExternalNotificationLink { Label = "See your plan", Url = url };
        Error(request, "nocturne.run").Should().Be("link_domain_not_allowed");
    }

    [Fact]
    public void ASenderWithNoDomainMayNotLink()
    {
        var request = Valid();
        request.Link = new ExternalNotificationLink { Label = "See your plan", Url = "https://nocturne.run/plan" };
        Error(request).Should().Be("link_domain_not_allowed");
    }

    [Theory]
    [InlineData("http://nocturne.run/plan")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative")]
    [InlineData("https://user:pass@nocturne.run/plan")]
    public void ALinkThatIsNotPlainHttpsIsRefused(string url)
    {
        var request = Valid();
        request.Link = new ExternalNotificationLink { Label = "See your plan", Url = url };
        Error(request, "nocturne.run").Should().Be("invalid_link");
    }

    [Fact]
    public void ALinkWithNoLabelIsRefused()
    {
        var request = Valid();
        request.Link = new ExternalNotificationLink { Label = " ", Url = "https://nocturne.run/plan" };
        Error(request, "nocturne.run").Should().Be("invalid_link");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(91)]
    public void AnExpiryInThePastOrPastNinetyDaysIsRefused(int days)
    {
        var request = Valid();
        request.ExpiresAt = new DateTimeOffset(Now.AddDays(days));
        Error(request).Should().Be("invalid_expiry");
    }

    [Fact]
    public void AnExpiryOfNinetyDaysIsKept()
    {
        var request = Valid();
        request.ExpiresAt = new DateTimeOffset(Now.AddDays(90));
        ExternalNotificationRules.Validate(request, [], Now, out var expiresAt).Should().BeNull();
        expiresAt.Should().Be(Now.AddDays(90));
    }

    [Fact]
    public void AnAppLinksOnlyToTheHostsOfItsHttpsRedirectUris()
    {
        ExternalNotificationRules.AppLinkDomains(
            [
                "https://app.sugarmate.io/callback",
                "http://insecure.example/callback",
                "https://localhost:8443/callback",
                "https://127.0.0.1/callback",
                "sugarmate://callback",
            ])
            .Should().Equal("app.sugarmate.io");
    }

    [Fact]
    public void TheOperatorLinksToItsListedDomains()
    {
        new OperatorConfiguration
        {
            NotificationLinkDomains = ["nocturne.run", " "],
            Support = new OperatorSupportConfiguration
            {
                AccountPortal = new OperatorAccountPortalConfiguration { Url = "https://portal.example/" },
            },
        }.ResolveNotificationLinkDomains().Should().Equal("nocturne.run");
    }

    [Fact]
    public void WithNoListTheOperatorLinksToItsSupportDomains()
    {
        new OperatorConfiguration
        {
            Support = new OperatorSupportConfiguration
            {
                AccountBilling = new OperatorSupportChannelConfiguration { Url = "https://billing.example/help" },
                AccountPortal = new OperatorAccountPortalConfiguration { Url = "https://portal.example/" },
            },
        }.ResolveNotificationLinkDomains().Should().Equal("billing.example", "portal.example");
    }

    [Theory]
    [InlineData(null, ExternalNotificationUrgency.Info)]
    [InlineData(ExternalNotificationUrgency.Info, ExternalNotificationUrgency.Info)]
    [InlineData(ExternalNotificationUrgency.Warn, ExternalNotificationUrgency.Warn)]
    public void TheOperatorSendsInfoOrWarnAndInfoWhenItNamesNone(
        ExternalNotificationUrgency? requested, ExternalNotificationUrgency expected)
    {
        var sender = ExternalNotificationSender.Operator("Nocturne.run", []);

        ExternalNotificationRules.ValidateUrgency(requested, sender.HighestUrgency, out var urgency).Should().BeNull();
        urgency.Should().Be(expected);
    }

    [Fact]
    public void AnAppSendsOnlyInfo()
    {
        var sender = ExternalNotificationSender.App("client-1", "Sugarmate", null, []);

        ExternalNotificationRules.ValidateUrgency(null, sender.HighestUrgency, out _).Should().BeNull();
        ExternalNotificationRules.ValidateUrgency(ExternalNotificationUrgency.Info, sender.HighestUrgency, out _).Should().BeNull();
        var refusal = ExternalNotificationRules.ValidateUrgency(ExternalNotificationUrgency.Warn, sender.HighestUrgency, out var urgency);
        refusal!.StatusCode.Should().Be(400);
        refusal.Error.Should().Be("urgency_not_allowed");
        urgency.Should().Be(ExternalNotificationUrgency.Info);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(-1)]
    public void AnUrgencyThatNamesNoLevelIsRefused(int value)
    {
        var refusal = ExternalNotificationRules.ValidateUrgency(
            (ExternalNotificationUrgency)value, ExternalNotificationUrgency.Warn, out var urgency);

        refusal!.Error.Should().Be("invalid_urgency");
        urgency.Should().Be(ExternalNotificationUrgency.Info);
    }

    [Fact]
    public void NoExternalUrgencyIsStoredAboveWarn()
    {
        Enum.GetValues<ExternalNotificationUrgency>()
            .Select(u => ExternalNotificationService.Presentation(u).Urgency)
            .Should().BeEquivalentTo([NotificationUrgency.Info, NotificationUrgency.Warn],
                "hazard and urgent belong to glucose and pump alarms");
    }

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("""{"key":"k","title":"t","body":"b"}""", null)]
    [InlineData("""{"key":"k","title":"t","body":"b","urgency":null}""", null)]
    [InlineData("""{"key":"k","title":"t","body":"b","urgency":"info"}""", ExternalNotificationUrgency.Info)]
    [InlineData("""{"key":"k","title":"t","body":"b","urgency":"warn"}""", ExternalNotificationUrgency.Warn)]
    public void TheUrgencyIsReadFromItsLowercaseName(string json, ExternalNotificationUrgency? expected)
    {
        JsonSerializer.Deserialize<ExternalNotificationRequest>(json, Wire)!.Urgency.Should().Be(expected);
    }

    [Fact]
    public void TheUrgencyIsWrittenAsItsLowercaseName()
    {
        JsonSerializer.Serialize(new ExternalNotificationRequest { Urgency = ExternalNotificationUrgency.Warn }, Wire)
            .Should().Contain("\"urgency\":\"warn\"");
    }

    [Theory]
    [InlineData("\"hazard\"")]
    [InlineData("\"urgent\"")]
    [InlineData("\"Hazard\"")]
    [InlineData("\"Urgent\"")]
    [InlineData("\"\"")]
    [InlineData("true")]
    public void AnUrgencyNameThatIsNotInfoOrWarnDoesNotBind(string value)
    {
        var read = () => JsonSerializer.Deserialize<ExternalNotificationRequest>(
            $$"""{"key":"k","title":"t","body":"b","urgency":{{value}}}""", Wire);

        read.Should().Throw<JsonException>();
    }

    private static ExternalNotificationRequest Read(string title, string body = "\"b\"", string label = "\"l\"") =>
        JsonSerializer.Deserialize<ExternalNotificationRequest>(
            $$$"""{"key":"k","title":{{{title}}},"body":{{{body}}},"link":{"label":{{{label}}},"url":"https://nocturne.run"}}""", Wire)!;

    [Theory]
    [InlineData("""{"en":"A"}""")]
    [InlineData("""{"en":"A","pt-BR":"B","zh-Hans":"C"}""")]
    [InlineData("\"A\"")]
    public void ATextOrATextForEachLanguageIsAllowedInEveryField(string text)
    {
        Error(Read(text, text, text), "nocturne.run").Should().BeNull();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"en":""}""")]
    [InlineData("""{"en":"A","de":" "}""")]
    [InlineData("""{"en":"A","de":"bell\u0007"}""")]
    [InlineData("""{"en":"A","EN":"B"}""")]
    [InlineData("""{"en":"A","en":"B"}""")]
    [InlineData("""{"en":"A","":"B"}""")]
    [InlineData("""{"en":"A","english":"B"}""")]
    [InlineData("""{"en":"A","de\n":"B"}""")]
    public void AnObjectWithoutOneGoodTextForEachLanguageCodeIsRefused(string text)
    {
        Error(Read(text), "nocturne.run").Should().Be("invalid_title");
        Error(Read("\"t\"", body: text), "nocturne.run").Should().Be("invalid_body");
        Error(Read("\"t\"", label: text), "nocturne.run").Should().Be("invalid_link");
    }

    [Fact]
    public void TheLengthLimitAppliesToEachLanguage()
    {
        static string Texts(int length) => $$"""{"en":"A","de":"{{new string('x', length)}}"}""";

        Error(Read(Texts(120), Texts(500), Texts(40)), "nocturne.run").Should().BeNull();
        Error(Read(Texts(121)), "nocturne.run").Should().Be("invalid_title");
        Error(Read("\"t\"", body: Texts(501)), "nocturne.run").Should().Be("invalid_body");
        Error(Read("\"t\"", label: Texts(41)), "nocturne.run").Should().Be("invalid_link");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("[\"a\"]")]
    [InlineData("""{"en":1}""")]
    [InlineData("""{"en":null}""")]
    [InlineData("""{"en":{"de":"a"}}""")]
    public void AValueThatIsNoTextDoesNotBind(string text)
    {
        var read = () => Read(text);

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("\"A\"")]
    [InlineData("""{"en":"A","de":"B"}""")]
    public void ATextIsWrittenAsItWasSent(string text)
    {
        JsonSerializer.Serialize(Read(text).Title, Wire).Should().Be(text);
    }

    [Fact]
    public void WithNothingConfiguredTheOperatorLinksNowhere()
    {
        new OperatorConfiguration().ResolveNotificationLinkDomains().Should().BeEmpty();
    }
}
