using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Seeding;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests;

/// <summary>
/// A tenant seeded through <see cref="SampleDataHistoryWriter"/>, newest day first and by array inserts, reads the same,
/// and stores the same rows, as one seeded in the same seeder order but with its whole generated history and activity
/// written through the upload services in time order, 500 records a batch, once the seeder completes the history.
/// Both arms suspend the pump for a while on the second day, so the pump-mode spans the bulk arm folds only when it
/// completes are compared too.
/// </summary>
/// <remarks>
/// Row ids, correlation ids and write times are minted per write and so left out. A device id is minted per tenant,
/// so a row's device is compared by what it names: its category, manufacturer, model and serial. A stored row is
/// compared without any value that is an id, and without its write times.
/// </remarks>
[Collection(ApiIntegrationShards.Five)]
public sealed partial class SampleDataBulkSeedEquivalenceTests(
    ApiIntegrationTestFixture fixture,
    ITestOutputHelper output) : ApiIntegrationTestBase(fixture, output)
{
    private const int Days = 3;
    private const string Actor = "test:seed-equivalence";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T12:02:00Z", CultureInfo.InvariantCulture);

    private static readonly HashSet<string> DeviceKeys = new(StringComparer.OrdinalIgnoreCase) { "deviceId", "patientDeviceId" };

    private static readonly HashSet<string> Unrepeatable = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "_id", "identifier", "correlationId", "correlation_id",
        "srvCreated", "srvModified", "srv_created", "srv_modified", "sysCreatedAt", "sysUpdatedAt",
        "createdAt", "updatedAt", "modifiedAt", "openedArrival", "timeOfAnalysis",
    };

    private static readonly HashSet<string> WriteTimes = new(StringComparer.Ordinal)
    {
        "sys_created_at", "sys_updated_at", "created_at", "updated_at", "opened_arrival",
    };

    private static readonly DateTime SuspendedFrom = Now.UtcDateTime.AddDays(-2);
    private static readonly DateTime SuspendedTo = SuspendedFrom.AddMinutes(90);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_bulk_seeded_tenant_reads_as_one_seeded_through_the_upload_services()
    {
        var bulk = new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);
        var reference = await CreateTenantAsync("seed-reference");

        await SeedAsync(bulk, reference: false);
        await SeedAsync(reference, reference: true);

        var bulkReads = await ReadAsync(bulk);
        var referenceReads = await ReadAsync(reference);

        bulkReads.Keys.Should().BeEquivalentTo(referenceReads.Keys, "both seeds store rows in the same tables");
        var differences = referenceReads
            .Select(read => Difference(read.Key, bulkReads[read.Key], read.Value))
            .OfType<string>()
            .ToList();
        differences.Should().BeEmpty();
        referenceReads.Should().AllSatisfy(read => read.Value.Should().NotBeEmpty($"the seed writes {read.Key}"));
    }

    private async Task<TenantContext> CreateTenantAsync(string slug)
    {
        using var apex = Fixture.CreateApexClient();
        using var created = await apex.PostAsJsonAsync(
            "/api/v4/dev-only/admin/seed-tenant", new DevSeedTenantRequest(slug, "Seed reference", $"{slug}-owner"));
        created.EnsureSuccessStatusCode();
        var tenant = (await created.Content.ReadFromJsonAsync<DevSeedTenantResponse>())!;
        return new TenantContext(tenant.TenantId, slug, "Seed reference", true, false);
    }

    private async Task SeedAsync(TenantContext tenant, bool reference)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, Actor);
        var time = new FakeTimeProvider(Now);
        ISampleDataHistoryWriter writer = reference
            ? new UploadServicesWriter(scope.ServiceProvider)
            : ActivatorUtilities.CreateInstance<SampleDataHistoryWriter>(scope.ServiceProvider);
        var seeder = ActivatorUtilities.CreateInstance<SampleDataSeeder>(
            scope.ServiceProvider, time, (ISampleDataHistoryWriter)new SuspendingWriter(writer));
        await seeder.SeedAsync(tenant, Days, ownerSubjectId: null);
    }

    private async Task<Dictionary<string, List<string>>> ReadAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, Actor);
        var services = scope.ServiceProvider;
        var from = Now.UtcDateTime.AddDays(-Days - 1);
        var to = Now.UtcDateTime;
        var reads = new Dictionary<string, List<JsonNode?>>();

        reads["sensor glucose, every stream"] = Nodes(await services.GetRequiredService<ISensorGlucoseRepository>()
            .GetAsync(from, to, device: null, source: null, limit: 10_000, offset: 0, descending: false));
        reads["entries"] = Nodes(await services.GetRequiredService<IEntryService>().GetEntriesAsync(find: null, count: 10_000, skip: 0));
        reads["treatments"] = Nodes(await services.GetRequiredService<ITreatmentService>().GetTreatmentsAsync(find: null, count: 10_000, skip: 0));
        reads["device statuses"] = Nodes(await services.GetRequiredService<IDeviceStatusService>()
            .GetDeviceStatusesAsync(FindQuery.Empty, 10_000, 0, CancellationToken.None));
        reads["aps snapshots"] = Nodes(await services.GetRequiredService<IApsSnapshotRepository>()
            .GetAsync(from, to, device: null, source: null, limit: 10_000, offset: 0, descending: false));
        reads["pump snapshots"] = Nodes(await services.GetRequiredService<IPumpSnapshotRepository>()
            .GetAsync(from, to, device: null, source: null, limit: 10_000, offset: 0, descending: false));
        reads["state spans"] = Nodes(await services.GetRequiredService<IStateSpanService>()
            .GetStateSpansAsync(from: from, to: to.AddDays(1), count: 10_000));
        var patientDevices = (await services.GetRequiredService<IPatientDeviceRepository>().GetAllAsync()).ToList();
        reads["devices"] = Nodes(patientDevices.Select(d => new { d.DeviceCategory, d.Manufacturer, d.Model, d.SerialNumber }));

        var iob = services.GetRequiredService<IIobCobReader>();
        var totals = new List<object>();
        for (var at = Now.AddDays(-Days); at <= Now; at = at.AddHours(1))
        {
            var reading = await iob.ReadTotalAsync(at.ToUnixTimeMilliseconds(), live: false);
            totals.Add(new { at, reading.Iob, reading.Cob });
        }
        reads["iob and cob, hourly"] = Nodes(totals);

        reads["range analytics"] = Nodes([await services.GetRequiredService<RangeAnalyticsReader>()
            .ReadAsync(Now.UtcDateTime.AddDays(-Days), to, DiabetesPopulation.Type1Adult, null, CancellationToken.None)]);

        var named = patientDevices.ToDictionary(
            d => d.Id.ToString(), d => $"patient device {d.DeviceCategory} {d.Manufacturer} {d.Model} {d.SerialNumber}");
        var deviceRepository = services.GetRequiredService<IDeviceRepository>();
        foreach (var id in reads.Values.SelectMany(rows => rows).SelectMany(DeviceIds).Distinct().Where(id => !named.ContainsKey(id)))
        {
            named[id] = await deviceRepository.GetByIdAsync(Guid.Parse(id)) is { } device
                ? $"device {device.Category} {device.Type} {device.Serial}"
                : $"no stored device";
        }

        var compared = reads.ToDictionary(
            read => read.Key,
            read => read.Value.Select(row => Scrubbed(row, named)?.ToJsonString() ?? "null").Order(StringComparer.Ordinal).ToList());
        foreach (var (table, rows) in await StoredRowsAsync(services))
            compared[$"stored {table}"] = rows;
        return compared;
    }

    /// <summary>
    /// Every row the tenant holds in the tables a history writer writes, without ids and write times: the V4 records,
    /// their duplicate links, the state spans and the activity series.
    /// </summary>
    private static async Task<Dictionary<string, List<string>>> StoredRowsAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        Type[] written =
        [
            .. V4RecordTables.All.Select(t => t.Entity),
            typeof(LinkedRecordEntity), typeof(StateSpanEntity), typeof(HeartRateEntity), typeof(StepCountEntity),
        ];
        var tables = written
            .Select(type => db.Model.FindEntityType(type)!.GetTableName()!)
            .Distinct()
            .Order(StringComparer.Ordinal);
        var stored = new Dictionary<string, List<string>>();
        foreach (var table in tables)
        {
#pragma warning disable EF1002 // The table names come from the EF model.
            var rows = await db.Database.SqlQueryRaw<string>($"SELECT to_jsonb(t)::text AS \"Value\" FROM {table} t").ToListAsync();
#pragma warning restore EF1002
            if (rows.Count > 0)
                stored[table] = [.. rows.Select(row => WithoutIds(JsonNode.Parse(row))?.ToJsonString() ?? "null").Order(StringComparer.Ordinal)];
        }

        return stored;
    }

    private static JsonNode? WithoutIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (Masked(obj["original_id"]) is not null
                    && (string?)obj["legacy_id_hash"] == MongoObjectId.HashOf((string?)obj["original_id"]))
                    obj.Remove("legacy_id_hash");
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (WriteTimes.Contains(key) || IsId(obj[key]))
                        obj.Remove(key);
                    else if (Masked(obj[key]) is { } masked)
                        obj[key] = masked;
                    else
                        WithoutIds(obj[key]);
                }
                break;
            case JsonArray array:
                for (var i = array.Count - 1; i >= 0; i--)
                {
                    if (IsId(array[i]))
                        array.RemoveAt(i);
                    else if (Masked(array[i]) is { } masked)
                        array[i] = masked;
                    else
                        WithoutIds(array[i]);
                }
                break;
        }

        return node;
    }

    private static bool IsId(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out _);

    /// <summary>A text holding an id among other words (<c>pump-suspended:{id}</c>), with the id masked.</summary>
    private static JsonValue? Masked(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && EmbeddedId().IsMatch(text)
            ? JsonValue.Create(EmbeddedId().Replace(text, "{id}"))
            : null;

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex EmbeddedId();

    private static string? Difference(string read, List<string> bulk, List<string> reference)
    {
        var onlyBulk = bulk.Except(reference).ToList();
        var onlyReference = reference.Except(bulk).ToList();
        if (onlyBulk.Count == 0 && onlyReference.Count == 0 && bulk.Count == reference.Count)
            return null;
        return $"{read}: {bulk.Count} bulk rows, {reference.Count} reference rows; {onlyBulk.Count} only bulk, "
            + $"{onlyReference.Count} only reference. First only bulk: {onlyBulk.FirstOrDefault()} "
            + $"First only reference: {onlyReference.FirstOrDefault()}";
    }

    private static List<JsonNode?> Nodes<T>(IEnumerable<T> rows) => [.. rows.Select(row => JsonSerializer.SerializeToNode(row))];

    private static IEnumerable<string> DeviceIds(JsonNode? node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => DeviceKeys.Contains(p.Key) && p.Value is JsonValue value
            && value.TryGetValue<string>(out var id) ? [id] : DeviceIds(p.Value)),
        JsonArray array => array.SelectMany(DeviceIds),
        _ => [],
    };

    /// <summary>
    /// <paramref name="node"/> without its unrepeatable fields, each device id replaced by what
    /// <paramref name="named"/> names it.
    /// </summary>
    private static JsonNode? Scrubbed(JsonNode? node, IReadOnlyDictionary<string, string> named)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (Unrepeatable.Contains(key))
                        obj.Remove(key);
                    else if (DeviceKeys.Contains(key) && obj[key] is JsonValue value && value.TryGetValue<string>(out var id))
                        obj[key] = named[id];
                    else if (Masked(obj[key]) is { } masked)
                        obj[key] = masked;
                    else
                        Scrubbed(obj[key], named);
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (Masked(array[i]) is { } masked)
                        array[i] = masked;
                    else
                        Scrubbed(array[i], named);
                }
                break;
        }

        return node;
    }

    /// <summary>Marks the pump suspended in the statuses from <see cref="SuspendedFrom"/> to <see cref="SuspendedTo"/>.</summary>
    private sealed class SuspendingWriter(ISampleDataHistoryWriter inner) : ISampleDataHistoryWriter
    {
        public Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct)
        {
            foreach (var status in chunk.Statuses)
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(status.Mills).UtcDateTime;
                if (at >= SuspendedFrom && at < SuspendedTo && status.Pump?.Status is { } pump)
                    pump.Suspended = true;
            }

            return inner.WriteAsync(chunk, dataSource, ct);
        }

        public Task CompleteAsync(CancellationToken ct) => inner.CompleteAsync(ct);

        public Task WriteActivityAsync(IReadOnlyList<HeartRate> heartRates, IReadOnlyList<StepCount> steps, CancellationToken ct) =>
            inner.WriteActivityAsync(heartRates, steps, ct);
    }

    /// <summary>
    /// The reference arm: every chunk kept until the seeder completes the history, after the parts it writes between
    /// its two passes, then the whole history through the upload services in time order, 500 records a batch.
    /// </summary>
    private sealed class UploadServicesWriter(IServiceProvider services) : ISampleDataHistoryWriter
    {
        private const int BatchSize = 500;
        private readonly SampleDataChunk _all = new();
        private string _dataSource = "";

        public Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct)
        {
            _dataSource = dataSource;
            _all.Entries.AddRange(chunk.Entries);
            _all.Treatments.AddRange(chunk.Treatments);
            _all.Statuses.AddRange(chunk.Statuses);
            return Task.CompletedTask;
        }

        public async Task CompleteAsync(CancellationToken ct)
        {
            var entryService = services.GetRequiredService<IEntryService>();
            var treatmentService = services.GetRequiredService<ITreatmentService>();
            var statusService = services.GetRequiredService<IDeviceStatusService>();
            List<Entry> entries = [];
            List<Treatment> treatments = [];
            List<DeviceStatus> statuses = [];

            // Each type flushed as its batch fills, walking the records in time order, as a seed's
            // single pass over the timeline did.
            var timeline = _all.Entries.Select(e => (e.Mills, Kind: 0, Record: (object)e))
                .Concat(_all.Treatments.Select(t => (t.Mills, Kind: 1, Record: (object)t)))
                .Concat(_all.Statuses.Select(s => (s.Mills, Kind: 2, Record: (object)s)))
                .OrderBy(r => r.Mills).ThenBy(r => r.Kind);
            foreach (var (_, _, record) in timeline)
            {
                switch (record)
                {
                    case Entry entry: entries.Add(entry); break;
                    case Treatment treatment: treatments.Add(treatment); break;
                    case DeviceStatus status: statuses.Add(status); break;
                }

                await FlushAsync(BatchSize);
            }

            await FlushAsync(1);

            async Task FlushAsync(int atLeast)
            {
                if (entries.Count >= atLeast)
                {
                    await entryService.CreateEntriesAsync([.. entries], WriteOrigin.Backfill, ct);
                    entries.Clear();
                }

                if (treatments.Count >= atLeast)
                {
                    await treatmentService.ImportTreatmentsAsync([.. treatments], ct);
                    treatments.Clear();
                }

                if (statuses.Count >= atLeast)
                {
                    await statusService.ImportDeviceStatusesAsync([.. statuses], _dataSource, ct);
                    statuses.Clear();
                }
            }
        }

        public async Task WriteActivityAsync(
            IReadOnlyList<HeartRate> heartRates, IReadOnlyList<StepCount> steps, CancellationToken ct)
        {
            foreach (var batch in heartRates.Chunk(BatchSize))
                await services.GetRequiredService<IHeartRateService>().CreateHeartRatesAsync(batch, WriteOrigin.Backfill, ct);
            foreach (var batch in steps.Chunk(BatchSize))
                await services.GetRequiredService<IStepCountService>().CreateStepCountsAsync(batch, WriteOrigin.Backfill, ct);
        }
    }
}
