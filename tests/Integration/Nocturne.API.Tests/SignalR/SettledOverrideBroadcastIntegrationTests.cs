using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.SignalR;

/// <summary>
/// An override uploaded with no duration runs until the next one starts, so a write of the next one moves its end. A
/// client of the legacy <c>treatments</c> collection is told of that end, and one of the v4 care collection of the span,
/// whatever the write was. Write-back is told only of the treatment written.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class SettledOverrideBroadcastIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Running = "running";
    private const string Next = "next";
    private static readonly DateTime Start = new(2026, 3, 3, 8, 0, 0, DateTimeKind.Utc);

    private readonly ConcurrentQueue<(string Reason, double? Duration)> _treatments = new();
    private readonly ConcurrentQueue<(string OriginalId, DateTime? End)> _spans = new();

    public enum Write
    {
        Create,
        Edit,
        Delete,
        DeleteWindow,
        DeleteBySource,
        Reclassify,
    }

    [Theory]
    [InlineData(Write.Create, 60)]
    [InlineData(Write.Edit, 120)]
    [InlineData(Write.Delete, null)]
    [InlineData(Write.DeleteWindow, null)]
    [InlineData(Write.DeleteBySource, null)]
    [InlineData(Write.Reclassify, null)]
    public async Task AClientIsToldOfTheNewEndOfTheOverrideBeforeTheOneWritten(Write write, int? minutes)
    {
        var running = await PostAsync(Running, Start);
        (string Key, string Id)? next = write == Write.Create ? null : await PostAsync(Next, Start.AddHours(1));
        await ListenAsync();
        var sinks = Fixture.Services.GetRequiredService<BroadcastLog>();
        sinks.Clear();

        await WriteAsync(write, next);

        (await Eventually.HoldsWithinAsync(
            () => _treatments.Any(t => t.Reason == Running) && _spans.Any(s => s.OriginalId == running.Key),
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(50))).Should().BeTrue();
        // Without an end, a treatment stored as a span is served with no duration of its own.
        _treatments.Should().ContainSingle(t => t.Reason == Running)
            .Which.Duration.GetValueOrDefault().Should().Be(minutes ?? 0);
        _spans.Should().ContainSingle(s => s.OriginalId == running.Key)
            .Which.End.Should().Be(minutes is { } m ? Start.AddMinutes(m) : null);
        sinks.Sent.Where(sent => !sent.StartsWith("{\"Type\":", StringComparison.Ordinal))
            .Should().NotContain(sent => sent.Contains($"\"{Running}\""), "no sink is told of the override that was not written");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABackfillTellsNoClientOfTheEndItMoves(bool reclassifies)
    {
        await PostAsync(Running, Start);
        if (reclassifies)
            await PostAsync(Next, Start.AddHours(1));
        await ListenAsync();

        await StoreAsync(
            reclassifies
                ? new Treatment { EventType = "Note", Notes = Next }
                : new Treatment { EventType = "Temporary Override", Reason = Next },
            Start.AddHours(1), WriteOrigin.Backfill);

        (await Eventually.HoldsWithinAsync(
            () => !_treatments.IsEmpty || !_spans.IsEmpty, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50))).Should().BeFalse();
    }

    /// <summary>
    /// The write of a history-clamped writer deletes the span under the reader of no one, and is announced as the writer
    /// reads: the override it opens is told of while it runs, and not when it ends again before the writer's window.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClampedWritersReclassify_TellsOfTheOverrideItOpens_OnlyWhenTheWriterCanReadIt(bool endsBeforeTheWindow)
    {
        var now = DateTime.UtcNow;
        var running = await PostAsync(Running, now.AddHours(-40));
        var next = await PostAsync(Next, now.AddHours(-30));
        if (endsBeforeTheWindow)
            await PostAsync("later", now.AddHours(-28));
        var clamped = await CreateHistoryClampedClientAsync();
        await ListenAsync();
        var note = new JsonObject
        {
            ["_id"] = next.Key,
            ["eventType"] = "Note",
            ["created_at"] = Iso(now.AddHours(-30)),
            ["notes"] = Next,
            ["data_source"] = Uploader,
        };

        var response = await clamped.PostAsJsonAsync("/api/v1/treatments", new[] { note });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await EndOfAsync(running.Key)).Should().Be(endsBeforeTheWindow ? await StartOfAsync(Key("later")) : null);
        (await Eventually.HoldsWithinAsync(
            () => _treatments.Any(t => t.Reason == Running) && _spans.Any(s => s.OriginalId == running.Key),
            TimeSpan.FromSeconds(endsBeforeTheWindow ? 1 : 10), TimeSpan.FromMilliseconds(50))).Should().Be(!endsBeforeTheWindow);
        if (endsBeforeTheWindow)
        {
            _treatments.Should().NotContain(t => t.Reason == Running);
            _spans.Should().NotContain(s => s.OriginalId == running.Key);
        }
    }

    private Task<DateTime?> EndOfAsync(string key) => SpanAsync(key, span => span.EndTimestamp);

    private Task<DateTime?> StartOfAsync(string key) => SpanAsync(key, span => span.StartTimestamp);

    private Task<DateTime?> SpanAsync(string key, Func<StateSpan, DateTime?> read) =>
        WithTenantScopeAsync(async services =>
            read((await services.GetRequiredService<Nocturne.Core.Contracts.Glucose.IStateSpanService>().GetStateSpanByIdAsync(key))!));

    private readonly string _run = Guid.NewGuid().ToString("N");

    private string Uploader => $"uploader-{_run}";

    private string Key(string reason) => $"{reason}-{_run}";

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<(string Key, string Id)> PostAsync(string reason, DateTime at)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { Override(reason, at) });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (Key(reason), (await response.Content.ReadFromJsonAsync<JsonArray>())!.Single()!["_id"]!.GetValue<string>());
    }

    private JsonObject Override(string reason, DateTime at) => new()
    {
        ["_id"] = Key(reason),
        ["eventType"] = "Temporary Override",
        ["created_at"] = Iso(at),
        ["reason"] = reason,
        ["data_source"] = Uploader,
    };

    /// <summary>Stores <paramref name="treatment"/> under the key of the next override.</summary>
    private Task StoreAsync(Treatment treatment, DateTime at, WriteOrigin origin)
    {
        treatment.Id = Key(Next);
        treatment.CreatedAt = Iso(at);
        treatment.Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        treatment.DataSource = Uploader;
        return WithTenantScopeAsync(services =>
            services.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync([treatment], origin));
    }

    private async Task WriteAsync(Write write, (string Key, string Id)? next)
    {
        var client = AuthenticatedClient;
        switch (write)
        {
            case Write.Create:
                await PostAsync(Next, Start.AddHours(1));
                return;
            case Write.Edit:
                var edited = Override(Next, Start.AddHours(2));
                edited["_id"] = next!.Value.Id;
                (await client.PutAsJsonAsync("/api/v1/treatments", edited)).EnsureSuccessStatusCode();
                return;
            case Write.Delete:
                (await client.DeleteAsync($"/api/v1/treatments/{next!.Value.Id}")).EnsureSuccessStatusCode();
                return;
            case Write.DeleteWindow:
                (await client.DeleteAsync(
                    $"/api/v1/treatments?find[created_at][$gte]={Iso(Start.AddMinutes(30))}&find[created_at][$lte]={Iso(Start.AddHours(3))}"))
                    .EnsureSuccessStatusCode();
                return;
            case Write.DeleteBySource:
                await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>()
                    .DeleteFromSourceAsync(Uploader, new HashSet<string> { next!.Value.Key }));
                return;
            case Write.Reclassify:
                await StoreAsync(new Treatment { EventType = "Note", Notes = Next }, Start.AddHours(1), WriteOrigin.Live);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    private async Task ListenAsync()
    {
        var connection = await CreateDataHubConnectionAsync();
        connection.On<JsonElement>("update", Receive);
        await connection.StartAsync();
        await AuthorizeConnectionAsync(connection);
        await SubscribeToCollectionsAsync(connection, [RealtimeCategories.Treatments, RealtimeCategories.Care]);
    }

    private void Receive(JsonElement sent)
    {
        var doc = sent.GetProperty("doc");
        if (sent.GetProperty("colName").GetString() == RealtimeCategories.Treatments)
        {
            _treatments.Enqueue((
                doc.GetProperty("reason").GetString()!,
                doc.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() : null));
        }
        else if (doc.TryGetProperty("originalId", out var originalId))
        {
            _spans.Enqueue((
                originalId.GetString()!,
                doc.TryGetProperty("endTimestamp", out var end) && end.ValueKind == JsonValueKind.String ? end.GetDateTime() : null));
        }
    }
}
