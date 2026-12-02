using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>The <c>entries</c> collection, which upstream's socket inserts with no dedup of its own.</summary>
public sealed class EntrySocketCollection(IEntryService entries, IDocumentProcessingService processing)
    : LegacySocketCollection<Entry>
{
    public override string Name => "entries";

    protected override Entry Read(JsonObject document) => processing.ProcessEntry(base.Read(document));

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

    protected override Food Read(JsonObject document)
    {
        var food = base.Read(document);
        food.ApplyUnitAndGiDefaults();
        return food;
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

/// <summary>The <c>activity</c> collection, stored through the v1 activity endpoints' service.</summary>
public sealed class ActivitySocketCollection(IActivityService activities) : LegacySocketCollection<Activity>
{
    public override string Name => "activity";

    protected override async Task<Activity?> GetAsync(string id, CancellationToken cancellationToken) =>
        (await activities.GetStoredActivitiesAsync(id, cancellationToken)).FirstOrDefault();

    protected override async Task<IReadOnlyList<Activity>> CreateAsync(
        Activity record, CancellationToken cancellationToken) =>
        [.. await activities.CreateActivitiesAsync([record], cancellationToken)];

    protected override Task<bool> UpdateAsync(string id, Activity record, CancellationToken cancellationToken) =>
        Accepted(activities.UpdateActivityAsync(id, record, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        activities.DeleteActivityAsync(id, cancellationToken);

    protected override void SetId(Activity record, string id) => record.Id = id;
}
