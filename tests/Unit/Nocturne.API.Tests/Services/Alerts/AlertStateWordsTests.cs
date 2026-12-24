using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Contracts.Auth;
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

    [Fact]
    public void A_rule_saved_as_it_was_read_keeps_delivered_and_an_edit_is_taken()
    {
        const string stored = """{"alert_id":"a","state":"delivered"}""";
        const string older = """{"alert_id":"a","state":"firing"}""";

        AlertStateWords.Restore(stored, older, """{ "state":"firing", "alert_id":"a" }""").Should().Be(stored);
        AlertStateWords.Restore(stored, older, """{"alert_id":"b","state":"firing"}""").Should().Contain("\"b\"");
    }
}
