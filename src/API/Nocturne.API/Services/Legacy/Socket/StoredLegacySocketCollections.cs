using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Health;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>The <c>entries</c> collection, which upstream's socket inserts with no dedup of its own.</summary>
public sealed class EntrySocketCollection(IEntryService entries, IDocumentProcessingService processing)
    : LegacySocketCollection<Entry>
{
    public override string Name => "entries";

    protected override Entry Prepare(Entry record) => processing.ProcessEntry(record);

    protected override void PrepareChange(Entry record, IReadOnlyCollection<string> named, bool retimed)
    {
        if (retimed)
            processing.ProcessTimestamp(record);
        SanitizeNamed(record, named, processing);
    }

    protected override JsonElement PatchOf(JsonObject set)
    {
        var patch = base.PatchOf(set);
        if (!EntryTypePatch.KeepsStoredType(patch))
            return patch;
        var withoutType = (JsonObject)set.DeepClone();
        withoutType.Remove("type");
        return JsonSerializer.SerializeToElement(withoutType);
    }

    protected override void Retime(Entry record)
    {
        record.DateMills = record.DateMills;
        record.DateString = record.DateString;
        record.Mills = 0;
    }

    protected override Task<Entry?> GetAsync(string id, CancellationToken cancellationToken) =>
        entries.GetEntryByIdAsync(id, cancellationToken);

    protected override async Task<IReadOnlyList<Entry>> CreateAsync(Entry record, CancellationToken cancellationToken) =>
        Stored(await entries.CreateEntriesAsync([record], cancellationToken: cancellationToken));

    protected override Task<bool> UpdateAsync(string id, Entry record, CancellationToken cancellationToken) =>
        Accepted(entries.UpdateEntryAsync(id, record, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        entries.DeleteEntryAsync(id, cancellationToken);

    protected override void SetId(Entry record, string id) => record.Id = id;
}

/// <summary>The <c>food</c> collection, stored under the rules the v1 food endpoints use.</summary>
public sealed class FoodSocketCollection(IFoodService foods) : LegacySocketCollection<Food>
{
    public override string Name => "food";

    protected override Food Prepare(Food record)
    {
        record.ApplyUnitAndGiDefaults();
        return record;
    }

    protected override void PrepareChange(Food record, IReadOnlyCollection<string> named, bool retimed)
    {
        if (named.Contains("unit") || named.Contains("gi"))
            record.ApplyUnitAndGiDefaults();
    }

    protected override Task<Food?> GetAsync(string id, CancellationToken cancellationToken) =>
        foods.GetFoodByIdAsync(id, cancellationToken);

    protected override async Task<IReadOnlyList<Food>> CreateAsync(Food record, CancellationToken cancellationToken) =>
        Stored(await foods.CreateFoodAsync([record], FoodWriteMode.Legacy, cancellationToken));

    protected override Task<bool> UpdateAsync(string id, Food record, CancellationToken cancellationToken) =>
        Accepted(foods.UpdateFoodAsync(id, record, FoodWriteMode.Legacy, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        foods.DeleteFoodAsync(id, cancellationToken);

    protected override void SetId(Food record, string id) => record.Id = id;
}

/// <summary>
/// The <c>activity</c> collection, stored through the v1 activity endpoints' service and gated as they
/// gate it.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: upstream lets any <c>api:*:create,update,delete</c> socket write an activity.
/// Nocturne stores heart rate, steps and sleep under their own write scopes, which that set does not
/// hold, and deletes an activity only for full access, so a socket is refused what the same credential
/// is refused over v1 REST.
/// </remarks>
public sealed class ActivitySocketCollection(IActivityService activities, IActivityDecomposer decomposer)
    : LegacySocketCollection<Activity>
{
    public override string Name => "activity";

    /// <summary>
    /// <see cref="ActivityWriteScopeGuard"/> over the document and every activity its id names, as the
    /// v1 save checks them; full access for a delete, as the v1 DELETE asks.
    /// </summary>
    public override async Task<bool> PermitsAsync(
        string? id, JsonObject? document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken)
    {
        if (document is null)
            return Scope.Satisfies(writeScopes, Scope.FullAccess);

        var records = new List<Activity> { Read(document) };
        if (id is not null)
            records.AddRange(await activities.GetStoredActivitiesAsync(id, cancellationToken));
        return ActivityWriteScopeGuard.FindMissingScope(records, decomposer, writeScopes) is null;
    }

    protected override async Task<Activity?> GetAsync(string id, CancellationToken cancellationToken) =>
        (await activities.GetStoredActivitiesAsync(id, cancellationToken)).FirstOrDefault();

    protected override async Task<IReadOnlyList<Activity>> CreateAsync(
        Activity record, CancellationToken cancellationToken) =>
        [.. await activities.CreateActivitiesAsync([record], WriteOrigin.Live, cancellationToken)];

    protected override Task<bool> UpdateAsync(string id, Activity record, CancellationToken cancellationToken) =>
        Accepted(activities.UpdateActivityAsync(id, record, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        activities.DeleteActivityAsync(id, cancellationToken);

    protected override void SetId(Activity record, string id) => record.Id = id;
}
