using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The delete of a whole source over HTTP: v1 and v3 clients are told of its treatments in force, and AAPS neither hears
/// of the doses it recorded itself nor finds their delete in its change list.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class SourceDeleteBroadcastIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    private BroadcastLog Log => Fixture.Services.GetRequiredService<BroadcastLog>();

    [Theory]
    [InlineData(null, false)]
    [InlineData("AAPS", true)]
    public async Task A_deleted_source_is_told_of_and_a_loops_own_dose_is_not_told_to_it(string? app, bool withheld)
    {
        await UploadAsync("rig", app, 2.5, _at);
        await UploadAsync("rig", app, 4, _at.AddDays(-20));
        await UploadAsync("other", null, 2.5, _at.AddSeconds(10));
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await Task.Delay(20);
        Log.Clear();

        (await AuthenticatedClient.DeleteAsync("/api/v4/services/data-sources/rig")).StatusCode.Should().Be(HttpStatusCode.OK);

        Log.Served.Select(s => (s.Action, s.Treatment.DataSource)).Should().Equal(("delete", "rig"), ("create", "other"));
        Log.Served.Should().OnlyContain(s => s.Treatment.WithheldFromLoops == withheld);
        Log.Served.Should().NotContain(s => s.Treatment.Insulin == 4, "a client reads the older doses again");
        var history = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v3/treatments/history/{before}");
        var listed = history.GetProperty("result").EnumerateArray().Count();
        (listed == 0).Should().Be(withheld);
    }

    private async Task UploadAsync(string source, string? app, double insulin, DateTimeOffset at)
    {
        var body = new Dictionary<string, object?>
        {
            ["eventType"] = TreatmentTypes.CorrectionBolus,
            ["insulin"] = insulin,
            ["created_at"] = at.ToString("O"),
            ["data_source"] = source,
        };
        if (app is not null)
            body["app"] = app;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { body })).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
