using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The treatment pages the API reads on one connection (<see cref="OneConnectionProjectionService"/>) are, for each kind
/// of reader, the ones <see cref="V4ToLegacyProjectionService"/> reads with a connection per query.
/// </summary>
/// <remarks>
/// A table whose read fails counts as empty, so a read broken by the shared connection would lose its treatments and not
/// fail. The two are therefore compared over every kind of treatment, and none may be missing.
/// </remarks>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TreatmentPageOnOneConnectionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Rounds = 30;

    private static readonly string[] Kinds =
        ["Meal Bolus", "Correction Bolus", "Carb Correction", "Temp Basal", "Note", "Site Change", "BG Check", "Temporary Target", "Profile Switch"];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var uploads = Enumerable.Range(0, Rounds * Kinds.Length).Select(i => Upload(Kinds[i % Kinds.Length], _now.AddMinutes(-10 * (i + 1)))).ToArray();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments.json", uploads)).EnsureSuccessStatusCode();
    }

    private static Dictionary<string, object> Upload(string kind, DateTimeOffset at)
    {
        var upload = new Dictionary<string, object>
        {
            ["eventType"] = kind, ["enteredBy"] = "uploader", ["notes"] = $"{kind} note",
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        };
        if (kind is "Meal Bolus" or "Correction Bolus")
            upload["insulin"] = 2.5;
        if (kind is "Meal Bolus" or "Carb Correction")
            upload["carbs"] = 30;
        if (kind == "Temp Basal")
            (upload["absolute"], upload["duration"]) = (0.8, 9);
        if (kind == "BG Check")
            (upload["glucose"], upload["glucoseType"], upload["units"]) = (110, "Finger", "mg/dl");
        if (kind == "Temporary Target")
            (upload["targetTop"], upload["targetBottom"], upload["duration"], upload["units"]) = (140, 140, 9, "mg/dl");
        if (kind == "Profile Switch")
            (upload["profile"], upload["duration"]) = ("Default", 0);
        return upload;
    }

    private static readonly Dictionary<string, Action<ICategoryReadContext>> Readers = new()
    {
        ["member"] = _ => { },
        ["clamped member"] = context => context.ClampMemberHistory(),
        ["share of treatments"] = context =>
        {
            context.MarkShare();
            context.SetVisibleCategories(Scope.TreatmentsRead);
            context.SetFullHistory(true);
        },
        ["share of glucose"] = context =>
        {
            context.MarkShare();
            context.SetVisibleCategories(Scope.GlucoseRead);
            context.SetFullHistory(true);
        },
    };

    public static TheoryData<string> ReaderNames => new(Readers.Keys);

    [Theory]
    [MemberData(nameof(ReaderNames))]
    public async Task EachReaderGetsTheSamePagesOnOneConnection(string reader)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        Readers[reader](scope.ServiceProvider.GetRequiredService<ICategoryReadContext>());
        var shared = scope.ServiceProvider.GetRequiredService<IV4ToLegacyProjectionService>();
        var separate = scope.ServiceProvider.GetRequiredService<V4ToLegacyProjectionService>();
        shared.Should().BeOfType<OneConnectionProjectionService>();

        foreach (var limit in new[] { 20, 200, int.MaxValue })
        {
            var range = new LegacyTreatmentRange(null, null, limit, Descending: true);
            var page = Served(await shared.GetProjectedTreatmentsAsync(range));
            page.Should().Equal(Served(await separate.GetProjectedTreatmentsAsync(range)), "a page of {0} is the same", limit);
        }

        var history = Served(await shared.GetProjectedTreatmentsModifiedSinceAsync(0, 1000));
        history.Should().Equal(Served(await separate.GetProjectedTreatmentsModifiedSinceAsync(0, 1000)));

        var kinds = (await shared.GetProjectedTreatmentsAsync(new LegacyTreatmentRange(null, null, int.MaxValue, true)))
            .CountBy(t => t.EventType).ToDictionary();
        if (reader == "share of glucose")
            kinds.Keys.Should().Equal("BG Check");
        else if (reader != "share of treatments")
            kinds.Keys.Should().BeEquivalentTo(Kinds);
        if (reader == "clamped member")
            kinds.Values.Sum().Should().BeInRange(1, 24 * 6);
        if (reader == "member")
            kinds.Values.Should().AllBeEquivalentTo(Rounds);
    }

    private static List<string> Served(IEnumerable<Treatment> treatments) => [.. treatments.Select(t => JsonSerializer.Serialize(t))];

    [Theory]
    [InlineData("/api/v1/treatments.json?count=250")]
    [InlineData("/api/v3/treatments/history/1?limit=250")]
    public async Task APageOpensFewConnections(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var id = ContextOpenLog.Tag(request);

        (await AuthenticatedClient.SendAsync(request)).EnsureSuccessStatusCode();

        var opens = Fixture.Services.GetRequiredService<ContextOpenLog>().ConnectionOpensOf(id);
        Output.WriteLine($"{path}: {opens.Count} connection opens");
        opens.Count.Should().BeInRange(1, 15);
    }
}
