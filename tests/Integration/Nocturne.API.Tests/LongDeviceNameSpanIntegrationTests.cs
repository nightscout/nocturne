using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A state span holds less of a name than an uploader may send (<see cref="StateSpan.StoredSource"/>), so an upload
/// is stored with the name cut, and every read and delete by the whole name still finds its spans.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class LongDeviceNameSpanIntegrationTests : ApiIntegrationTestBase
{
    public LongDeviceNameSpanIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public enum UploadPath
    {
        V1,
        V3,
        Socket,
    }

    private static readonly DateTime Now = RecordTime.AtMillisecond(DateTime.UtcNow);

    private static DateTime At(int minutesAgo) => Now.AddMinutes(-minutesAgo);

    private static string LongDevice() => $"loop://{Guid.NewGuid():N}-".PadRight(80, 'x');

    private static JsonObject Status(string device, int minutesAgo, string? overrideName)
    {
        var at = At(minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        return new JsonObject
        {
            ["app"] = "Loop",
            ["device"] = device,
            ["created_at"] = at,
            ["date"] = new DateTimeOffset(At(minutesAgo)).ToUnixTimeMilliseconds(),
            ["loop"] = new JsonObject { ["name"] = "Loop", ["timestamp"] = at },
            ["override"] = overrideName is null
                ? new JsonObject { ["active"] = false, ["timestamp"] = at }
                : new JsonObject { ["active"] = true, ["name"] = overrideName, ["multiplier"] = 0.8, ["timestamp"] = at },
        };
    }

    private async Task UploadAsync(UploadPath path, JsonObject status)
    {
        switch (path)
        {
            case UploadPath.V1:
                var v1 = await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", status);
                v1.StatusCode.Should().Be(HttpStatusCode.OK, await v1.Content.ReadAsStringAsync());
                break;
            case UploadPath.V3:
                var v3 = await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", status);
                v3.StatusCode.Should().Be(HttpStatusCode.Created, await v3.Content.ReadAsStringAsync());
                break;
            default:
                var stored = await WithTenantScopeAsync(services =>
                    services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "devicestatus")
                        .AddAsync(status, CancellationToken.None));
                stored.Should().ContainSingle().Which.Written.Should().BeTrue();
                break;
        }
    }

    private Task<T> WithDbAsync<T>(Func<NocturneDbContext, Task<T>> read) => WithTenantScopeAsync(async services =>
    {
        await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        return await read(db);
    });

    /// <summary>The spans stored under the cut of <paramref name="device"/>, deleted ones included.</summary>
    private Task<List<StateSpanEntity>> StoredSpansAsync(string device)
    {
        var source = device[..ColumnLengths.StateSpan.Source];
        return WithDbAsync(db => db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => s.Source == source).ToListAsync());
    }

    [Theory]
    [InlineData(UploadPath.V1)]
    [InlineData(UploadPath.V3)]
    [InlineData(UploadPath.Socket)]
    public async Task A_status_of_a_long_device_name_starts_changes_and_ends_an_override(UploadPath path)
    {
        var device = LongDevice();

        await UploadAsync(path, Status(device, 20, "Exercise"));
        await UploadAsync(path, Status(device, 15, "Exercise"));
        await UploadAsync(path, Status(device, 10, "Sleep"));
        await UploadAsync(path, Status(device, 5, null));

        var spans = await WithTenantScopeAsync(async services =>
            (await services.GetRequiredService<IStateSpanService>().GetStateSpansAsync(
                category: StateSpanCategory.Override, source: device, descending: false)).ToList());
        spans.Select(s => (s.Metadata.TryReadString("name"), s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            ("Exercise", At(20), At(10)),
            ("Sleep", At(10), At(5)));
        spans.Should().OnlyContain(s => s.Source == device.Substring(0, 50));
        (await WithDbAsync(db => db.ApsSnapshots.CountAsync(a => a.Device == device))).Should().Be(4);
    }

    [Fact]
    public async Task Deleting_a_source_with_a_long_name_deletes_its_override()
    {
        var device = LongDevice();
        await UploadAsync(UploadPath.V1, Status(device, 20, "Exercise"));
        await UploadAsync(UploadPath.V1, Status(device, 10, null));

        var listed = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/services/data-sources"))!.AsArray();
        var sources = listed.Where(s => device.StartsWith(s!["deviceId"]!.GetValue<string>(), StringComparison.Ordinal)).ToList();
        var source = sources.Should().ContainSingle("the cut name is not a source of its own").Subject!;
        source["deviceId"]!.GetValue<string>().Should().Be(device);

        var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/services/data-sources/{source["id"]!.GetValue<string>()}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());

        (await StoredSpansAsync(device)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
        (await WithDbAsync(db => db.ApsSnapshots.AnyAsync(a => a.Device == device))).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permanent_delete_erases_the_override_unless_another_status_of_its_time_holds_it(bool another)
    {
        var device = LongDevice();
        var id = MongoObjectId.NewObjectId();
        var status = Status(device, 20, "Exercise");
        status["_id"] = id;
        await UploadAsync(UploadPath.V1, status);
        if (another)
        {
            var second = Status(device, 20, "Exercise");
            second["_id"] = MongoObjectId.NewObjectId();
            await UploadAsync(UploadPath.V1, second);
        }

        var erased = await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{id}?permanent=true");
        erased.StatusCode.Should().Be(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());

        (await StoredSpansAsync(device)).Should().HaveCount(another ? 1 : 0);
    }

    [Fact]
    public async Task An_activity_with_a_long_type_is_stored()
    {
        var enteredBy = LongDevice();
        var type = $"Climbing {Guid.NewGuid():N} ".PadRight(120, 'y');

        var post = await AuthenticatedClient.PostAsJsonAsync("/api/v1/activity", new[]
        {
            new { type, enteredBy, created_at = At(30).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), duration = 10 },
        });

        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        var state = type[..ColumnLengths.StateSpan.State];
        (await WithDbAsync(db => db.StateSpans.CountAsync(s => s.State == state))).Should().Be(1);
    }
}
