using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.V4;

namespace Nocturne.Services.Demo.Services;

/// <summary>
/// HTTP client that communicates with the Nocturne API. Historical backfill is
/// seeded server-side through the demo admin endpoint; the realtime tick posts
/// the current entry, treatments, and device status through the V4 API,
/// exactly like a native uploader. Admin endpoints handle tenant provisioning
/// and lifecycle.
/// </summary>
public sealed class DemoApiClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<DemoApiClient> _logger;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The named client <see cref="ResetAsync"/> goes through, with a timeout of its own.</summary>
    internal const string ResetClient = "DemoReset";

    /// <summary>
    /// How long a reset may take: 15 s locally for a 365-day host, about four minutes at the fifteen times slower
    /// production runs. One given up while it deletes the history keeps what it deleted, so the next goes on from there.
    /// Shorter than the 600 s after which PostgreSQL ends a session idle in a transaction
    /// (<c>IdleInTransactionTimeoutSeconds</c>), because the transaction that holds the reset's lock is idle throughout.
    /// </summary>
    internal static readonly TimeSpan ResetTimeout = TimeSpan.FromMinutes(8);

    /// <summary>How often a seed is polled while it runs.</summary>
    internal static readonly TimeSpan SeedPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The failed status reads in a row after which a seed being followed is given up.</summary>
    internal const int SeedPollFailures = 12;

    public DemoApiClient(IHttpClientFactory httpClientFactory, TimeProvider time, ILogger<DemoApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Provisions the demo tenant via the internal admin endpoint.
    /// This is idempotent — if the tenant already exists, it returns the existing state.
    /// </summary>
    public async Task<DemoTenantState?> ProvisionAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        try
        {
            var response = await client.PostAsync("api/v4/admin/demo/provision", null, ct);
            response.EnsureSuccessStatusCode();
            var state = await response.Content.ReadFromJsonAsync<DemoTenantState>(SerializerOptions, ct);
            _logger.LogInformation("Demo tenant provisioned successfully");
            return state;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to provision demo tenant");
            return null;
        }
    }

    /// <summary>
    /// Gets current demo tenant status from the admin endpoint.
    /// </summary>
    public async Task<DemoTenantState?> GetStatusAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        try
        {
            var response = await client.GetAsync("api/v4/admin/demo/status", ct);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadFromJsonAsync<DemoTenantState>(SerializerOptions, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get demo tenant status");
            return null;
        }
    }

    /// <summary>
    /// Posts the current CGM entry to the V4 sensor-glucose endpoint, routed to
    /// the demo tenant via Host header.
    /// </summary>
    public async Task PostCurrentEntryAsync(Entry entry, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoTenant");
        var payload = new[]
        {
            new
            {
                timestamp = DateTimeOffset.FromUnixTimeMilliseconds(entry.Mills),
                device = entry.Device,
                dataSource = entry.DataSource,
                mgdl = entry.GlucoseMgdl(),
                direction = Enum.TryParse<GlucoseDirection>(entry.Direction, out var dir) ? (int?)dir : null,
                delta = entry.Delta,
                noise = entry.Noise,
                filtered = entry.Filtered,
                unfiltered = entry.Unfiltered,
            },
        };
        var response = await client.PostAsJsonAsync("api/v4/glucose/sensor/bulk", payload, SerializerOptions, ct);
        response.EnsureSuccessStatusCode();
        _logger.LogDebug("Posted current entry via V4 API");
    }

    /// <summary>
    /// Posts the tick's treatments through the per-type V4 endpoints
    /// (temp basals, boluses, carb intakes).
    /// </summary>
    public async Task PostCurrentTreatmentsAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoTenant");
        foreach (var treatment in treatments)
        {
            var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(treatment.Mills);

            if (treatment.EventType == TreatmentTypes.TempBasal && treatment.Rate is { } rate)
            {
                var payload = new[]
                {
                    new
                    {
                        timestamp,
                        rate,
                        durationMinutes = treatment.Duration,
                        origin = (int)TempBasalOrigin.Algorithm,
                        device = DemoDeviceStatusGenerator.DeviceName,
                        dataSource = treatment.DataSource,
                    },
                };
                var response = await client.PostAsJsonAsync("api/v4/insulin/temp-basals/bulk", payload, SerializerOptions, ct);
                response.EnsureSuccessStatusCode();
            }
            else if (treatment.Insulin is > 0)
            {
                var response = await client.PostAsJsonAsync("api/v4/insulin/boluses", new
                {
                    timestamp,
                    insulin = treatment.Insulin.Value,
                    kind = (int)(treatment.EventType == TreatmentTypes.Smb ? BolusKind.Algorithm : BolusKind.Manual),
                    automatic = treatment.EventType == TreatmentTypes.Smb,
                    device = DemoDeviceStatusGenerator.DeviceName,
                    dataSource = treatment.DataSource,
                }, SerializerOptions, ct);
                response.EnsureSuccessStatusCode();
            }
            else if (treatment.Carbs is > 0)
            {
                var response = await client.PostAsJsonAsync("api/v4/nutrition/carbs", new
                {
                    timestamp,
                    carbs = treatment.Carbs.Value,
                    dataSource = treatment.DataSource,
                }, SerializerOptions, ct);
                response.EnsureSuccessStatusCode();
            }
        }

        if (treatments.Count > 0)
            _logger.LogDebug("Posted {Count} treatments via V4 API", treatments.Count);
    }

    /// <summary>
    /// Posts the tick's device status as the V4 APS/pump/uploader snapshot
    /// triple, correlated like a decomposed legacy upload.
    /// </summary>
    public async Task PostDeviceStatusAsync(DeviceStatus status, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoTenant");
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(status.Mills);
        var correlationId = Guid.CreateVersion7();
        var suggested = status.OpenAps?.Suggested;
        var enacted = status.OpenAps?.Enacted;

        var apsPayload = new[]
        {
            new
            {
                timestamp,
                device = status.Device,
                dataSource = DataSources.DemoService,
                syncIdentifier = $"demo-aps-{status.Mills}",
                correlationId,
                aidAlgorithm = (int)AidAlgorithm.Trio,
                aidVersion = status.OpenAps?.Version,
                iob = status.OpenAps?.Iob?.Iob,
                bolusIob = status.OpenAps?.Iob?.BolusIob,
                basalIob = status.OpenAps?.Iob?.BasalIob,
                cob = status.OpenAps?.Cob,
                currentBg = suggested?.Bg,
                eventualBg = suggested?.EventualBG,
                targetBg = suggested?.TargetBG,
                recommendedBolus = suggested?.InsulinReq,
                sensitivityRatio = suggested?.SensitivityRatio,
                enacted = enacted is not null,
                enactedRate = enacted?.Rate,
                enactedDuration = enacted?.Duration,
                suggestedJson = Serialize(suggested),
                enactedJson = Serialize(enacted),
                predictedIobJson = Serialize(suggested?.PredBGs?.IOB),
                predictedZtJson = Serialize(suggested?.PredBGs?.ZT),
                predictedCobJson = Serialize(suggested?.PredBGs?.COB),
                predictedUamJson = Serialize(suggested?.PredBGs?.UAM),
                predictedStartTimestamp = timestamp,
            },
        };
        var apsResponse = await client.PostAsJsonAsync("api/v4/device-status/aps", apsPayload, SerializerOptions, ct);
        apsResponse.EnsureSuccessStatusCode();

        var pumpPayload = new[]
        {
            new
            {
                timestamp,
                device = status.Device,
                dataSource = DataSources.DemoService,
                syncIdentifier = $"demo-pump-{status.Mills}",
                correlationId,
                manufacturer = status.Pump?.Manufacturer,
                model = status.Pump?.Model,
                reservoir = status.Pump?.Reservoir,
                batteryPercent = status.Pump?.Battery?.Percent,
                bolusing = status.Pump?.Status?.Bolusing ?? false,
                suspended = status.Pump?.Status?.Suspended ?? false,
                pumpStatus = status.Pump?.Status?.Status,
                clock = status.Pump?.Clock,
            },
        };
        var pumpResponse = await client.PostAsJsonAsync("api/v4/device-status/pump", pumpPayload, SerializerOptions, ct);
        pumpResponse.EnsureSuccessStatusCode();

        var uploaderPayload = new[]
        {
            new
            {
                timestamp,
                device = status.Device,
                dataSource = DataSources.DemoService,
                syncIdentifier = $"demo-uploader-{status.Mills}",
                correlationId,
                battery = status.Uploader?.Battery,
                isCharging = status.Uploader?.IsCharging,
            },
        };
        var uploaderResponse = await client.PostAsJsonAsync("api/v4/device-status/uploader", uploaderPayload, SerializerOptions, ct);
        uploaderResponse.EnsureSuccessStatusCode();

        _logger.LogDebug("Posted device status triple via V4 API");
    }

    /// <summary>
    /// The demo tenant's oldest and newest sensor-glucose readings. Throws when the API cannot
    /// answer, so a failed read is never taken for an empty tenant.
    /// </summary>
    public async Task<GlucoseHistory> GetGlucoseHistoryAsync(CancellationToken ct)
    {
        var newest = await GetEdgeReadingAsync("timestamp_desc", ct);
        return newest is null
            ? GlucoseHistory.Empty
            : new GlucoseHistory(await GetEdgeReadingAsync("timestamp_asc", ct), newest);
    }

    private async Task<GlucoseReading?> GetEdgeReadingAsync(string sort, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoTenant");
        var response = await client.GetAsync($"api/v4/glucose/sensor?limit=1&sort={sort}", ct);
        response.EnsureSuccessStatusCode();

        var page = await response.Content.ReadFromJsonAsync<SensorGlucosePage>(SerializerOptions, ct);
        return page?.Data is [{ Mgdl: > 0 } reading, ..]
            ? new GlucoseReading(reading.Mgdl, reading.Timestamp.UtcDateTime)
            : null;
    }

    /// <summary>
    /// Resets the demo tenant via the admin endpoint, clearing its data and every
    /// configuration change a visitor made and returning it to a freshly provisioned
    /// state. The tenant keeps its id, slug and share token.
    /// </summary>
    public async Task ResetAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(ResetClient);
        var response = await client.PostAsync("api/v4/admin/demo/reset", null, ct);
        response.EnsureSuccessStatusCode();
        _logger.LogInformation("Reset demo tenant (data + configuration) via API");
    }

    /// <summary>
    /// Returns the clinic persona's saved views and flag rules to their seeds via the admin endpoint. The persona's
    /// sessions keep working.
    /// </summary>
    public async Task ResetVisitorStateAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        var response = await client.PostAsync("api/v4/admin/demo/visitor-reset", null, ct);
        response.EnsureSuccessStatusCode();
        _logger.LogInformation("Reset the clinic persona's views and rules via API");
    }

    /// <summary>
    /// Updates the demo tenant status (next reset time, last reset time, active state, next visitor reset time).
    /// </summary>
    public async Task UpdateStatusAsync(
        DateTime? nextResetAt = null,
        DateTime? lastResetAt = null,
        bool? isActive = null,
        DateTime? nextVisitorResetAt = null,
        CancellationToken ct = default)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        var payload = new DemoStatusPatchDto(nextResetAt, lastResetAt, isActive, nextVisitorResetAt);
        var response = await client.PatchAsJsonAsync("api/v4/admin/demo/status", payload, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Requests the seed of the host's full sample set server-side through the admin endpoint (glucose, treatments,
    /// device status, therapy profile, and every lifestyle type). The API's seed job runs it, newest day first;
    /// <see cref="WaitForNewestDayAsync"/> and <see cref="WaitForSeedAsync"/> follow it.
    /// </summary>
    /// <returns>Where the seed stands once requested.</returns>
    public Task<DemoSeedStatus> RequestSeedAsync(int days, CancellationToken ct) => RequestAsync(new { days }, ct);

    /// <summary>
    /// Seeds one person of the demo clinic from their archetype, returning once the API's seed job has finished. The
    /// API leaves a person who is already seeded as they are.
    /// </summary>
    /// <param name="person">The <see cref="DemoClinicPerson.Key"/> of the person.</param>
    /// <param name="days">The days of history to seed.</param>
    /// <param name="ct">Cancels the request and the wait, not the seed.</param>
    /// <exception cref="DemoSeedFailedException">The job gave the seed up (<see cref="DemoSeedStatus.GaveUp"/>).</exception>
    public async Task SeedPersonAsync(string person, int days, CancellationToken ct)
    {
        await WaitForSeedAsync(person, await RequestAsync(new { days, person }, ct), ct);
        _logger.LogInformation("Seeded demo clinic person {Person} via API", person);
    }

    /// <summary>Where the seed of the host, or of the clinic person <paramref name="person"/> names, stands.</summary>
    public async Task<DemoSeedStatus> GetSeedStatusAsync(string? person, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        var query = person is null ? "" : $"?person={Uri.EscapeDataString(person)}";
        return await client.GetFromJsonAsync<DemoSeedStatus>($"api/v4/admin/demo/seed-status{query}", SerializerOptions, ct)
            ?? throw new HttpRequestException("The seed status came back empty.");
    }

    /// <summary>
    /// Returns once the seed <paramref name="status"/> describes has finished (<see cref="DemoSeedStatus.Finished"/>).
    /// A status with no row behind it, as when a reset deleted the row, has not: it is read again until a row
    /// finishes, or until <paramref name="ct"/> stops the wait.
    /// </summary>
    /// <inheritdoc cref="SeedPersonAsync" path="/exception"/>
    public Task WaitForSeedAsync(string? person, DemoSeedStatus status, CancellationToken ct) =>
        WaitAsync(person, status, s => Task.FromResult(s.Finished), ct);

    /// <summary>
    /// Returns once the host holds a reading, which its seed writes in its first, newest day, or once the seed
    /// <paramref name="status"/> describes is no longer running, so a reset that deleted its row never holds the
    /// caller.
    /// </summary>
    /// <inheritdoc cref="SeedPersonAsync" path="/exception"/>
    public Task WaitForNewestDayAsync(DemoSeedStatus status, CancellationToken ct) =>
        WaitAsync(person: null, status, async s => !s.Pending || await HoldsReadingsAsync(ct), ct);

    /// <summary>
    /// Reads the seed's status again every <see cref="SeedPollInterval"/> until <paramref name="done"/>, or until the
    /// job gives the seed up. A read that fails is tried again at the next poll, up to <see cref="SeedPollFailures"/>
    /// in a row.
    /// </summary>
    private async Task WaitAsync(
        string? person, DemoSeedStatus status, Func<DemoSeedStatus, Task<bool>> done, CancellationToken ct)
    {
        var failedPolls = 0;
        while (true)
        {
            if (status.GaveUp)
                throw new DemoSeedFailedException(person, status);
            if (await done(status))
                return;

            await Task.Delay(SeedPollInterval, _time, ct);
            try
            {
                status = await GetSeedStatusAsync(person, ct);
                failedPolls = 0;
            }
            catch (HttpRequestException ex) when (++failedPolls < SeedPollFailures)
            {
                _logger.LogWarning(ex, "Failed to read the demo seed status, reading it again");
            }
        }
    }

    private async Task<bool> HoldsReadingsAsync(CancellationToken ct)
    {
        try
        {
            return await GetEdgeReadingAsync("timestamp_desc", ct) is not null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to read the demo glucose history while waiting on its seed");
            return false;
        }
    }

    private async Task<DemoSeedStatus> RequestAsync(object request, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("DemoAdmin");
        var response = await client.PostAsJsonAsync("api/v4/admin/demo/seed-extras", request, SerializerOptions, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DemoSeedStatus>(SerializerOptions, ct)
            ?? throw new HttpRequestException("The seed request came back without its status.");
    }

    private static string? Serialize<T>(T? value) =>
        value is null ? null : JsonSerializer.Serialize(value, SerializerOptions);
}

/// <summary>Minimal projection of the V4 paginated sensor-glucose response.</summary>
internal sealed class SensorGlucosePage
{
    public List<SensorGlucoseItem>? Data { get; set; }
}

internal sealed class SensorGlucoseItem
{
    public double Mgdl { get; set; }
    public DateTimeOffset Timestamp { get; set; }
}

/// <summary>Where a demo tenant's seed stands, as the API's seed job's ledger row holds it.</summary>
/// <param name="Pending">Whether the seed is still to run or running.</param>
/// <param name="GaveUp">Whether the job gave the seed up after <see cref="DemoClinic.SeedAttempts"/> failed runs.</param>
/// <param name="Attempts">How many runs in a row have failed.</param>
/// <param name="LastError">The last failed run's error.</param>
/// <param name="LastCompletedAt">
/// When a seed last finished; null while the tenant has no seed row. A given-up seed keeps the time of an earlier one.
/// </param>
public sealed record DemoSeedStatus(bool Pending, bool GaveUp, int Attempts, string? LastError, DateTimeOffset? LastCompletedAt)
{
    /// <summary>
    /// Whether a seed finished. A given-up seed failed rather than finished, and a tenant with no seed row is neither
    /// running one nor finished.
    /// </summary>
    public bool Finished => !Pending && !GaveUp && LastCompletedAt is not null;
}

/// <summary>The API's seed job gave the seed up after <see cref="DemoClinic.SeedAttempts"/> failed runs in a row.</summary>
public sealed class DemoSeedFailedException(string? person, DemoSeedStatus status)
    : Exception($"The demo seed of {person ?? "the host"} failed {status.Attempts} times: {status.LastError}");

/// <summary>A stored sensor-glucose reading of the demo tenant.</summary>
public sealed record GlucoseReading(double Mgdl, DateTime TimestampUtc);

/// <summary>
/// The two ends of the demo tenant's stored sensor-glucose history. Both are null when it has none.
/// </summary>
public sealed record GlucoseHistory(GlucoseReading? Oldest, GlucoseReading? Newest)
{
    public static GlucoseHistory Empty { get; } = new(null, null);
}

/// <summary>
/// Represents the state of the demo tenant as returned by the admin API.
/// </summary>
public sealed class DemoTenantState
{
    public string? TenantId { get; set; }
    public string? Hostname { get; set; }
    public bool IsActive { get; set; }
    public DateTime? NextResetAt { get; set; }
    public DateTime? LastResetAt { get; set; }
    public DateTime? NextVisitorResetAt { get; set; }
}
