using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>An app that evaluates rules itself never gets a state its engine cannot read.</summary>
[Trait("Category", "Unit")]
public class AlertStateWordsTests
{
    private const string Client = "client";

    private static Task<bool> NeedOlderAsync(string? clientId, string? softwareId, string? header)
    {
        var clients = new Mock<IOAuthClientRepository>();
        clients.Setup(c => c.FindByClientIdAsync(Client, It.IsAny<CancellationToken>())).ReturnsAsync(new OAuthClientRecord(
            Guid.NewGuid(), Guid.NewGuid(), Client, softwareId, null, null, null, null, null, false, [], default, default));
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(clients.Object).BuildServiceProvider(),
        };
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, ClientId = clientId };
        if (header is not null)
            http.Request.Headers["Nocturne-Alert-States"] = header;
        return AlertStateWords.NeedOlderAsync(http, CancellationToken.None);
    }

    [Theory]
    [InlineData(Client, "dev.nocturne.prelude", null, true)]
    [InlineData(Client, "dev.nocturne.prelude", "other", true)]
    [InlineData(Client, "dev.nocturne.prelude", "delivered", false)]
    [InlineData(Client, "dev.nocturne.prelude", "other, delivered", false)]
    [InlineData(Client, "another.app", null, false)]
    [InlineData(null, null, null, false)]
    public async Task Prelude_gets_the_older_words_until_it_says_that_it_knows_delivered(
        string? clientId, string? softwareId, string? header, bool older) =>
        (await NeedOlderAsync(clientId, softwareId, header)).Should().Be(older);

    [Fact]
    public void Delivered_reads_as_firing_at_any_depth_and_nothing_else_changes()
    {
        const string body = """
            {"schema_version":2,"operator":"and","delivered":"delivered","conditions":[
              {"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"a","state":"delivered"} } } },
              {"type":"alert_state","alert_state":{"alert_id":"a","state":"acknowledged"} }]}
            """;

        var older = AlertStateWords.OlderBody(AlertConditionType.Composite, body);

        ConditionTreeEquality.Same(older, body.Replace("\"state\":\"delivered\"", "\"state\":\"firing\"")).Should().BeTrue(older);
        AlertStateWords.OlderBody(AlertConditionType.AlertState, """{"alert_id":"a","state":"delivered"}""")
            .Should().Be("""{"alert_id":"a","state":"firing"}""");
        AlertStateWords.OlderNodes("""{"snooze":{"conditions":[{"type":"alert_state","alert_state":{"state":"delivered"}}]}}""")
            .Should().Be("""{"snooze":{"conditions":[{"type":"alert_state","alert_state":{"state":"firing"}}]}}""");
        AlertStateWords.OlderNodes(null).Should().BeNull();
    }

    private static string Alert(string state, string id = "a") =>
        $$$"""{"type":"alert_state","alert_state":{"alert_id":"{{{id}}}","state":"{{{state}}}"} }""";

    private static string Not(string child) => $$$"""{"type":"not","not":{"child":{{{child}}} } }""";

    private static string Low(int value) => $$$"""{"type":"threshold","threshold":{"operator":"<","value":{{{value}}} } }""";

    private static string All(params string[] children) =>
        $$$"""{"schema_version":2,"operator":"and","conditions":[{{{string.Join(',', children)}}}]}""";

    private static string Snooze(int minutes, string condition) =>
        $$$"""{"minutes":{{{minutes}}},"snooze":{"conditions":[{{{condition}}}]} }""";

    private static readonly AlertRuleSnapshot Stored = new(
        Guid.NewGuid(), Guid.NewGuid(), "Low backup", AlertConditionType.Composite,
        All(Low(70), Not(Alert("delivered")), Alert("delivered", "b")), AlertRuleSeverity.Critical,
        Snooze(1, Alert("delivered")), 0, true, Alert("delivered"));

    private static void ShouldRestore(
        AlertConditionType type, string body, string autoResolve, string configuration,
        string expectedBody, string expectedAutoResolve, string expectedConfiguration)
    {
        var restored = AlertStateWords.Restore(Stored, type, body, autoResolve, configuration);

        ConditionTreeEquality.Same(expectedBody, restored.Body).Should().BeTrue(restored.Body);
        ConditionTreeEquality.Same(expectedAutoResolve, restored.AutoResolve).Should().BeTrue(restored.AutoResolve);
        ConditionTreeEquality.Same(expectedConfiguration, restored.ClientConfiguration).Should().BeTrue(restored.ClientConfiguration);
    }

    [Fact]
    public void A_rule_saved_as_it_was_read_is_the_stored_one() =>
        ShouldRestore(
            AlertConditionType.Composite,
            All(Low(70), Not(Alert("firing")), Alert("firing", "b")), Alert("firing"), Snooze(1, Alert("firing")),
            Stored.ConditionParams, Stored.AutoResolveParams!, Stored.ClientConfiguration);

    [Fact]
    public void An_edited_rule_still_waits_for_the_delivery_and_is_closed_by_nothing_less() =>
        ShouldRestore(
            AlertConditionType.Composite,
            All(Low(65), Not(Alert("firing")), Alert("firing", "b"), Not(Alert("firing", "c"))),
            Not(Not(Alert("firing"))), Snooze(2, Alert("firing")),
            All(Low(65), Not(Alert("delivered")), Alert("firing", "b"), Not(Alert("firing", "c"))),
            Not(Not(Alert("delivered"))), Snooze(2, Alert("delivered")));

    [Fact]
    public void A_wait_keeps_the_delivery_when_the_kind_of_the_rule_changes() =>
        ShouldRestore(
            AlertConditionType.Not,
            $$$"""{"schema_version":2,"child":{{{Alert("firing")}}} }""", Not(Alert("firing")), "{}",
            $$$"""{"schema_version":2,"child":{{{Alert("delivered")}}} }""", Not(Alert("firing")), "{}");

    [Fact]
    public void A_new_auto_resolve_on_the_alert_the_rule_waits_for_asks_for_the_delivery_too()
    {
        var older = AlertStateWords.OlderBody(AlertConditionType.Composite, Stored.ConditionParams);

        var restored = AlertStateWords.Restore(
            Stored with { AutoResolveParams = null }, AlertConditionType.Composite, older, Alert("firing"), null);

        ConditionTreeEquality.Same(Alert("delivered"), restored.AutoResolve).Should().BeTrue(restored.AutoResolve);
    }

    [Fact]
    public void An_edit_that_turns_the_wait_into_an_escalation_asks_for_firing()
    {
        var restored = AlertStateWords.Restore(
            Stored, AlertConditionType.Composite, All(Low(70), Alert("firing")), null, null);

        ConditionTreeEquality.Same(All(Low(70), Alert("firing")), restored.Body).Should().BeTrue(restored.Body);
        restored.AutoResolve.Should().BeNull();
    }
}
