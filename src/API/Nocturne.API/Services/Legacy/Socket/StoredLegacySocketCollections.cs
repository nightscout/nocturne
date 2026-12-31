using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Authorization;
using Nocturne.API.Helpers;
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

    protected override void Merge(
        Entry record, IReadOnlyCollection<string> named, IReadOnlyCollection<string> unset, Action merge)
    {
        var storedType = record.Type;
        base.Merge(record, named, unset, merge);
        EntryTypePatch.SettleCalibration(record, storedType, named.Contains("isCalibration"));
    }

    protected override void PrepareChange(Entry record, IReadOnlyCollection<string> named, bool retimed)
    {
        if (retimed)
            processing.ProcessTimestamp(record);
        processing.SanitizeNamed(record, named);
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

    protected override void Retime(Entry record) => LegacyRetime.Release(record);

    protected override async Task<IReadOnlyList<Entry>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await entries.GetEntryByIdAsync(id, cancellationToken));

    protected override async Task<IReadOnlyList<Entry>> GetUploadedAsync(
        Entry record, string id, CancellationToken cancellationToken)
    {
        await entries.SettleServedIdsAsync([record], cancellationToken);
        return NoneOrOne(await entries.GetUploadedEntryAsync(record.Id ?? id, cancellationToken));
    }

    protected override async Task<IReadOnlyList<Entry>> CreateAsync(Entry record, CancellationToken cancellationToken) =>
        Stored(await entries.CreateEntriesAsync([record], cancellationToken: cancellationToken));

    protected override Task<bool> UpdateAsync(string id, Entry record, CancellationToken cancellationToken) =>
        Accepted(entries.UpdateEntryAsync(id, record, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        entries.DeleteEntryAsync(id, cancellationToken);

    protected override void SetId(Entry record, string id) => record.Id = id;
}

/// <summary>The <c>food</c> collection, stored under the rules the v1 food endpoints use.</summary>
public sealed class FoodSocketCollection(IFoodService foods, IDocumentProcessingService processing) : LegacySocketCollection<Food>
{
    public override string Name => "food";

    protected override Food Prepare(Food record)
    {
        record.ApplyUnitAndGiDefaults();
        return record;
    }

    /// <remarks>The merge sets a removed number to 0, which would state it.</remarks>
    protected override void Merge(
        Food record, IReadOnlyCollection<string> named, IReadOnlyCollection<string> unset, Action merge)
    {
        base.Merge(record, named, unset, merge);
        foreach (var amount in Food.Amounts.Where(amount => unset.Contains(amount.Name)))
            amount.Set(record, null);
    }

    protected override void PrepareChange(Food record, IReadOnlyCollection<string> named, bool retimed)
    {
        processing.SanitizeNamed(record, named);
        if (named.Contains("unit") || named.Contains("gi"))
            record.ApplyUnitAndGiDefaults();
    }

    protected override async Task<IReadOnlyList<Food>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await foods.GetFoodByIdAsync(id, cancellationToken));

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
    protected override bool Permits(
        IReadOnlyList<Activity> stored, JsonObject? document, IReadOnlySet<string> writeScopes) =>
        document is null
            ? Scope.Satisfies(writeScopes, Scope.FullAccess)
            : ActivityWriteScopeGuard.FindMissingScope([Read(document), .. stored], decomposer, writeScopes) is null;

    protected override void PrepareChange(Activity record, IReadOnlyCollection<string> named, bool retimed) =>
        LegacyRetime.ToCreatedAt(record, named);

    protected override Task<IReadOnlyList<Activity>> GetAsync(string id, CancellationToken cancellationToken) =>
        activities.GetStoredActivitiesAsync(id, cancellationToken);

    protected override async Task<IReadOnlyList<Activity>> CreateAsync(
        Activity record, CancellationToken cancellationToken) =>
        Stored(await activities.CreateActivitiesAsync([record], WriteOrigin.Live, cancellationToken));

    protected override Task<bool> UpdateAsync(string id, Activity record, CancellationToken cancellationToken) =>
        Accepted(activities.UpdateActivityAsync(id, record, WriteOrigin.Live, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        activities.DeleteActivityAsync(id, WriteOrigin.Live, cancellationToken);

    protected override void SetId(Activity record, string id) => record.Id = id;
}
