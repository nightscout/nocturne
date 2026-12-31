using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A duplicate group of treatment-written state spans is served through one member. When a delete or a
/// restore changes which member that is, the group goes to v3 history under the new member's id, without
/// the span's edit time moving.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public partial class StateSpanGroupHistoryIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static string MinutesAgo(int minutes) =>
        DateTime.UtcNow.AddMinutes(-minutes).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private sealed record Group(Guid Primary, Guid Copy, Guid Other);

    private async Task<Group> UploadGroupAsync(HttpClient client)
    {
        var treatments = new[] { 90, 60, 30 }.Select(minutes => new
        {
            eventType = "Temporary Override",
            created_at = MinutesAgo(minutes),
            enteredBy = "Loop",
            reason = "Running",
            duration = 20,
            targetTop = 140,
            targetBottom = 120,
        });
        var response = await client.PostAsJsonAsync("/api/v1/treatments", treatments);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await WithTenantScopeAsync(async sp =>
        {
            await using var db = await sp.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            var spans = await db.StateSpans.OrderBy(s => s.StartTimestamp).Select(s => s.Id).ToListAsync();
            spans.Should().HaveCount(3);
            await db.LinkedRecords.Where(l => spans.Contains(l.RecordId)).ExecuteDeleteAsync();
            // The links carry one time, so the copy of the lower id is promoted first.
            Guid[] copies = [.. spans.Skip(1).Order()];
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, spans[0], copies);
            return new Group(spans[0], copies[0], copies[1]);
        });
    }

    private Task<T> InContextAsync<T>(Func<NocturneDbContext, Task<T>> action) =>
        WithTenantScopeAsync(async sp =>
        {
            await using var db = await sp.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            return await action(db);
        });

    private Task<StateSpanEntity> SpanAsync(Guid id) =>
        InContextAsync(db => db.StateSpans.IncludingDeleted().AsNoTracking().SingleAsync(s => s.Id == id));

    private async Task<long> CursorPastTheGroupAsync(Group group)
    {
        var newest = await InContextAsync(db => db.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.Id == group.Primary || s.Id == group.Copy || s.Id == group.Other)
            .MaxAsync(s => s.SysUpdatedAt));
        return new DateTimeOffset(newest).ToUnixTimeMilliseconds() + 1;
    }

    private async Task<(List<JsonElement> Docs, long Cursor)> HistoryAsync(HttpClient client, long since)
    {
        await SettleHistoryAsync();
        var response = await client.GetAsync($"/api/v3/treatments/history/{since}?limit=100");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var docs = body.GetProperty("result").EnumerateArray().ToList();
        return docs.Count == 0
            ? (docs, since)
            : (docs, long.Parse(CursorPattern().Match(response.Headers.ETag!.ToString()).Groups[1].Value));
    }

    private static bool IsTombstone(JsonElement doc) =>
        doc.TryGetProperty("isValid", out var valid) && valid.ValueKind == JsonValueKind.False;

    [Fact]
    public async Task Deleting_the_member_that_serves_a_group_sends_the_promoted_member_to_history_without_moving_its_edit_time()
    {
        var client = CreateAuthenticatedClient();
        var group = await UploadGroupAsync(client);
        var (served, _) = await HistoryAsync(client, 0);
        var cursor = await CursorPastTheGroupAsync(group);
        served.Should().ContainSingle("a group is served through its primary")
            .Which.GetProperty("identifier").GetString().Should().Be(MongoObjectId.FromGuid(group.Primary));
        var editedAt = (await SpanAsync(group.Copy)).UpdatedAt;

        await InContextAsync(db => db.AuditedSoftDeleteAsync(
            db.StateSpans.Where(s => s.Id == group.Primary), null, "test"));

        var (next, _) = await HistoryAsync(client, cursor);
        next.Should().Contain(doc => doc.GetProperty("identifier").GetString() == MongoObjectId.FromGuid(group.Primary) && IsTombstone(doc));
        var promoted = next.Should().ContainSingle(doc => doc.GetProperty("identifier").GetString() == MongoObjectId.FromGuid(group.Copy),
            "the member that now serves the group is sent under its own id").Subject;
        IsTombstone(promoted).Should().BeFalse();
        promoted.GetProperty("srvModified").GetInt64().Should().BeGreaterThan(cursor);
        (await SpanAsync(group.Copy)).UpdatedAt.Should().Be(editedAt, "a promotion is not an edit");
    }

    [Fact]
    public async Task Restoring_a_member_that_leaves_a_live_copy_to_serve_the_group_sends_that_copy_to_history()
    {
        var client = CreateAuthenticatedClient();
        var group = await UploadGroupAsync(client);
        foreach (var (id, minutes) in new[] { (group.Primary, 2), (group.Other, 1) })
        {
            var deletedAt = DateTime.UtcNow.AddMinutes(-minutes);
            await InContextAsync(db => db.StateSpans.Where(s => s.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, deletedAt)));
        }

        var cursor = await CursorPastTheGroupAsync(group);
        var editedAt = (await SpanAsync(group.Copy)).UpdatedAt;

        await InContextAsync(db => db.RestoreDeletedGroupAsync<StateSpanEntity>(group.Other, "state span"));

        var (next, _) = await HistoryAsync(client, cursor);
        var serving = next.Should().ContainSingle(
            doc => !IsTombstone(doc) && doc.GetProperty("identifier").GetString() == MongoObjectId.FromGuid(group.Copy),
            "the live copy the group is repointed onto is sent under its own id").Subject;
        serving.GetProperty("srvModified").GetInt64().Should().BeGreaterThan(cursor);
        (await SpanAsync(group.Copy)).UpdatedAt.Should().Be(editedAt, "a promotion is not an edit");
    }

    [Fact]
    public async Task An_ordinary_edit_moves_both_stamps_and_reaches_history()
    {
        var client = CreateAuthenticatedClient();
        var group = await UploadGroupAsync(client);
        var cursor = await CursorPastTheGroupAsync(group);
        var before = await SpanAsync(group.Primary);
        await Task.Delay(20);

        var patch = await client.PatchAsJsonAsync($"/api/v3/treatments/{MongoObjectId.FromGuid(group.Primary)}", new { reason = "Edited" });
        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());

        var after = await SpanAsync(group.Primary);
        after.UpdatedAt.Should().BeAfter(before.UpdatedAt);
        after.SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt);
        var (next, _) = await HistoryAsync(client, cursor);
        next.Should().ContainSingle(doc => doc.GetProperty("identifier").GetString() == MongoObjectId.FromGuid(group.Primary));
    }

    [Fact]
    public async Task A_span_a_later_arrival_ends_moves_both_stamps()
    {
        var open = DateTime.UtcNow.AddMinutes(-90);
        var first = await WithTenantScopeAsync(sp => sp.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            new StateSpan { Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = open, Source = "it" }, WriteOrigin.Live));
        var before = await SpanAsync(Guid.Parse(first.Id!));
        await Task.Delay(20);

        await WithTenantScopeAsync(sp => sp.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            new StateSpan { Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = open.AddMinutes(60), Source = "it" }, WriteOrigin.Live));

        var after = await SpanAsync(Guid.Parse(first.Id!));
        after.EndTimestamp.Should().NotBeNull("the later span ends it");
        after.SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt, "ending a span is a change a history client has to be sent");
        after.UpdatedAt.Should().BeAfter(before.UpdatedAt, "ending a span is an edit");
    }

    [Fact]
    public async Task Deleting_the_span_that_ended_a_span_whose_end_was_since_edited_moves_the_edited_spans_history_stamp()
    {
        var start = DateTime.UtcNow.AddMinutes(-90);
        var first = await WithTenantScopeAsync(sp => sp.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            new StateSpan { Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = start, Source = "it" }, WriteOrigin.Live));
        var second = await WithTenantScopeAsync(sp => sp.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(
            new StateSpan { Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = start.AddMinutes(60), Source = "it" }, WriteOrigin.Live));
        var firstId = Guid.Parse(first.Id!);
        var secondId = Guid.Parse(second.Id!);
        var editedEnd = start.AddMinutes(30);
        await InContextAsync(db => db.StateSpans.Where(s => s.Id == firstId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndTimestamp, editedEnd)));
        var before = await SpanAsync(firstId);
        before.SupersededById.Should().Be(secondId, "the edit left the pointer to the span that ended it");
        await Task.Delay(20);

        await InContextAsync(db => db.AuditedSoftDeleteAsync(db.StateSpans.Where(s => s.Id == secondId), null, "test"));

        var after = await SpanAsync(firstId);
        after.SupersededById.Should().BeNull();
        after.SysUpdatedAt.Should().BeAfter(before.SysUpdatedAt, "releasing a span is a change a history client has to be sent");
    }

    [GeneratedRegex("\"(\\d+)\"")]
    private static partial Regex CursorPattern();
}
