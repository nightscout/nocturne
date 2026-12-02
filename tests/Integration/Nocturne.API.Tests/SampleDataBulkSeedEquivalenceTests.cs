using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Seeding;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests;

/// <summary>
/// A tenant seeded through <see cref="SampleDataHistoryWriter"/>, newest day first, reads the same as one seeded in the
/// same seeder order but with its whole generated history written through the upload services in time order, 500
/// records a batch, once the seeder completes the history.
/// </summary>
/// <remarks>
/// Row ids, correlation ids and write times are minted per write and so left out. A device id is minted per tenant,
/// so a row's device is compared by what it names: its category, manufacturer, model and serial.
/// </remarks>
[Collection(ApiIntegrationShards.Five)]
public sealed class SampleDataBulkSeedEquivalenceTests(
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
        var seeder = reference
            ? ActivatorUtilities.CreateInstance<SampleDataSeeder>(
                scope.ServiceProvider, time, (ISampleDataHistoryWriter)new UploadServicesWriter(scope.ServiceProvider))
            : ActivatorUtilities.CreateInstance<SampleDataSeeder>(scope.ServiceProvider, time);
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

        return reads.ToDictionary(
            read => read.Key,
            read => read.Value.Select(row => Scrubbed(row, named)?.ToJsonString() ?? "null").Order(StringComparer.Ordinal).ToList());
    }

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
                    else
                        Scrubbed(obj[key], named);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    Scrubbed(item, named);
                break;
        }

        return node;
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
    }
}
