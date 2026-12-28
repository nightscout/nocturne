using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Helpers;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A treatment first uploaded with an <c>_id</c> and a <c>syncIdentifier</c>, as a copy from another
/// Nightscout is, and then sent by an app with the <c>syncIdentifier</c> alone, is one treatment.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class V1SyncIdentifierResendIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string At = DateTimeOffset.UtcNow.AddHours(-2).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public enum Resend
    {
        Post,
        PostInOneBatch,
        Put,
    }

    public static TheoryData<string, Resend> Kinds()
    {
        var data = new TheoryData<string, Resend>();
        foreach (var eventType in Fields.Keys)
            foreach (var resend in Enum.GetValues<Resend>())
                data.Add(eventType, resend);
        return data;
    }

    private static readonly Dictionary<string, Dictionary<string, object?>> Fields = new()
    {
        ["Correction Bolus"] = new() { ["insulin"] = 2.0 },
        ["Meal Bolus"] = new() { ["insulin"] = 3.0, ["carbs"] = 30 },
        ["Carb Correction"] = new() { ["carbs"] = 15 },
        ["BG Check"] = new() { ["glucose"] = 120, ["glucoseType"] = "Finger", ["units"] = "mg/dl" },
        ["Note"] = new(),
        ["Site Change"] = new(),
        ["Temp Basal"] = new() { ["absolute"] = 0.8, ["duration"] = 30 },
        ["Temporary Target"] = new() { ["duration"] = 45, ["targetTop"] = 140, ["targetBottom"] = 140, ["units"] = "mg/dl" },
        ["Temporary Override"] = new() { ["duration"] = 60, ["reason"] = "Running", ["insulinNeedsScaleFactor"] = 0.8 },
        ["Profile Switch"] = new() { ["profile"] = "Default", ["duration"] = 60 },
    };

    private static Dictionary<string, object?> Treatment(string eventType, string notes) => new(Fields[eventType])
    {
        ["eventType"] = eventType,
        ["created_at"] = At,
        ["enteredBy"] = "Loop",
        ["notes"] = notes,
        ["syncIdentifier"] = "5e1f0c9a7d",
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_resend_by_its_syncIdentifier_alone_replaces_the_treatment(string eventType, Resend resend)
    {
        var copied = Treatment(eventType, "copied");
        copied["_id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        var sent = Treatment(eventType, "sent again");

        if (resend == Resend.PostInOneBatch)
        {
            await SendAsync(HttpMethod.Post, new[] { copied, sent });
        }
        else
        {
            await SendAsync(HttpMethod.Post, copied);
            await SendAsync(resend == Resend.Put ? HttpMethod.Put : HttpMethod.Post, sent);
        }

        (await ServedAsync()).Should().ContainSingle().Which.GetProperty("notes").GetString().Should().Be("sent again");
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(3.0)]
    public async Task A_dose_resent_by_its_syncIdentifier_alone_counts_once_with_the_amount_sent_last(double insulin)
    {
        var copied = Treatment("Correction Bolus", "copied");
        copied["_id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        await SendAsync(HttpMethod.Post, copied);
        var sent = Treatment("Correction Bolus", "sent again");
        sent["insulin"] = insulin;

        await SendAsync(HttpMethod.Post, sent);
        await SendAsync(HttpMethod.Post, sent);

        (await ServedAsync()).Should().ContainSingle().Which.GetProperty("insulin").GetDouble().Should().Be(insulin);
    }

    [Theory]
    [InlineData("loop", Resend.Post)]
    [InlineData("mylife-connector", Resend.Post)]
    [InlineData("tandem-connector", Resend.Put)]
    [InlineData("tandem-connector", Resend.PostInOneBatch)]
    public async Task A_dose_hidden_behind_another_sources_copy_and_resent_counts_once(string source, Resend resend)
    {
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
        {
            Timestamp = DateTimeOffset.Parse(At).UtcDateTime,
            LegacyId = "pump-bolus",
            DataSource = source,
            Insulin = 2,
            BolusType = BolusType.Normal,
        }, WriteOrigin.Live));
        var copied = Treatment("Correction Bolus", "copied");
        copied.Remove("notes");
        var sent = new Dictionary<string, object?>(copied);
        copied["_id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        sent["insulinType"] = "sent again";

        if (resend == Resend.PostInOneBatch)
        {
            await SendAsync(HttpMethod.Post, new[] { copied, sent });
        }
        else
        {
            await SendAsync(HttpMethod.Post, copied);
            (await ServedAsync()).Should().ContainSingle("reads serve one copy of a dose two sources report");
            await SendAsync(resend == Resend.Put ? HttpMethod.Put : HttpMethod.Post, sent);
        }

        (await ServedAsync()).Should().ContainSingle().Which.GetProperty("insulin").GetDouble().Should().Be(2);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.AsNoTracking().Select(b => new { b.LegacyId, b.InsulinType }).ToListAsync()).Should().BeEquivalentTo(
            [new { LegacyId = "pump-bolus", InsulinType = (string?)null }, new { LegacyId = "aaaaaaaaaaaaaaaaaaaaaaaa", InsulinType = (string?)"sent again" }]);
    }

    [Fact]
    public async Task A_refused_resend_in_the_batch_of_its_dose_leaves_the_dose()
    {
        var copied = Treatment("Correction Bolus", "copied");
        copied["_id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        var refused = Treatment("Correction Bolus", "refused");
        refused["data_source"] = new string('p', 400);

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { copied, refused });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Select(t => t.TryGetProperty(TreatmentEcho.RefusalMember, out _)).Should().Equal(false, true);
        (await ServedAsync()).Should().ContainSingle().Which.GetProperty("notes").GetString().Should().Be("copied");
    }

    [Fact]
    public async Task An_override_a_connector_stored_with_the_same_syncIdentifier_is_not_written_over()
    {
        var connectors = Treatment("Temporary Override", "connector");
        connectors["_id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        connectors["data_source"] = "nocturne-remote-connector";
        await SendAsync(HttpMethod.Post, connectors);

        await SendAsync(HttpMethod.Post, Treatment("Temporary Override", "sent again"));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.AsNoTracking().Select(s => s.LegacyId).ToListAsync())
            .Should().BeEquivalentTo("aaaaaaaaaaaaaaaaaaaaaaaa", "5e1f0c9a7d");
    }

    private async Task SendAsync(HttpMethod method, object body)
    {
        var response = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(method, "/api/v1/treatments") { Content = JsonContent.Create(body) });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<List<JsonElement>> ServedAsync() =>
        [.. (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/treatments?count=20")).EnumerateArray()];
}
