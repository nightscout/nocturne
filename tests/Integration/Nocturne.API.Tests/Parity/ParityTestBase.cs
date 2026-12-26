using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity;

/// <summary>
/// Base class for API parity tests.
/// Provides helpers for seeding identical data to both systems and comparing responses.
///
/// Key behaviors:
/// - Seeds same data to both Nightscout and Nocturne
/// - Compares responses with strict null vs missing handling
/// - Ignores field order (JSON comparison is unordered)
/// - Handles dynamic fields (IDs, timestamps) appropriately
/// </summary>
[Trait("Category", "Parity")]
[Parity]
public abstract class ParityTestBase : IAsyncLifetime
{
    protected readonly ParityTestFixture Fixture;
    protected readonly ITestOutputHelper Output;
    protected readonly ResponseComparer Comparer;

    /// <summary>
    /// Nightscout client for V1/V2 API (uses api-secret header)
    /// </summary>
    protected virtual HttpClient NightscoutClient => Fixture.NightscoutClient;

    /// <summary>
    /// Nightscout client for V3 API (uses JWT Bearer token)
    /// </summary>
    protected HttpClient NightscoutV3Client => Fixture.NightscoutV3Client;

    protected HttpClient NocturneClient => Fixture.NocturneClient;

    protected ParityTestBase(ParityTestFixture fixture, ITestOutputHelper output)
    {
        Fixture = fixture;
        Output = output;
        Comparer = new ResponseComparer(GetComparisonOptions());
    }

    /// <summary>
    /// Override to customize comparison options per test class
    /// </summary>
    protected virtual ComparisonOptions GetComparisonOptions() => ComparisonOptions.Default;

    /// <summary>
    /// Gets the appropriate Nightscout client based on the API path.
    /// V3 paths use JWT Bearer authentication, V1/V2 use api-secret header.
    /// </summary>
    protected HttpClient GetNightscoutClientForPath(string path)
    {
        return path.StartsWith("/api/v3", StringComparison.OrdinalIgnoreCase)
            ? NightscoutV3Client
            : NightscoutClient;
    }

    public virtual async Task InitializeAsync()
    {
        await Fixture.CleanupDataAsync();
    }

    // The next test's setup clears what this one leaves.
    public virtual Task DisposeAsync() => Task.CompletedTask;

    #region Data Seeding Helpers

    /// <summary>
    /// Seeds entries to both Nightscout and Nocturne.
    /// Uses TestDataFactory for consistent data generation.
    /// </summary>
    protected async Task SeedEntriesAsync(params Entry[] entries)
    {
        foreach (var entry in entries)
        {
            // Convert to dictionary for Nightscout - only include non-null values
            // This matches real-world behavior where clients only send fields they have
            var nsEntry = new Dictionary<string, object?>
            {
                ["type"] = entry.Type,
                ["device"] = entry.Device,
                ["date"] = entry.Mills,
                ["dateString"] = entry.DateString,
            };

            // Only include optional fields if they have values
            if (entry.Sgv.HasValue) nsEntry["sgv"] = entry.Sgv.Value;
            if (entry.Direction is not null) nsEntry["direction"] = entry.Direction;
            if (entry.Mbg.HasValue) nsEntry["mbg"] = entry.Mbg.Value;
            if (entry.Slope.HasValue) nsEntry["slope"] = entry.Slope.Value;
            if (entry.Intercept.HasValue) nsEntry["intercept"] = entry.Intercept.Value;
            if (entry.Scale.HasValue) nsEntry["scale"] = entry.Scale.Value;
            if (entry.Noise.HasValue) nsEntry["noise"] = entry.Noise.Value;
            if (entry.Filtered.HasValue) nsEntry["filtered"] = entry.Filtered.Value;
            if (entry.Unfiltered.HasValue) nsEntry["unfiltered"] = entry.Unfiltered.Value;
            if (entry.Rssi.HasValue) nsEntry["rssi"] = entry.Rssi.Value;
            if (entry.Delta.HasValue) nsEntry["delta"] = entry.Delta.Value;

            var nsResponse = await NightscoutClient.PostAsJsonAsync("/api/v1/entries", new[] { nsEntry });
            nsResponse.EnsureSuccessStatusCode();

            var nocResponse = await NocturneClient.PostAsJsonAsync("/api/v1/entries", new[] { entry });
            nocResponse.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Seeds treatments to both systems.
    /// Uses a dictionary to avoid sending default values that might affect behavior.
    /// </summary>
    protected async Task SeedTreatmentsAsync(params Treatment[] treatments)
    {
        foreach (var treatment in treatments)
        {
            // Convert to dictionary for both systems - only include non-null values
            // This matches real-world behavior where clients only send fields they have
            var treatmentData = new Dictionary<string, object?>
            {
                ["eventType"] = treatment.EventType,
                ["created_at"] = treatment.CreatedAt,
            };

            // Only include optional fields if they have values
            if (treatment.Insulin.HasValue) treatmentData["insulin"] = treatment.Insulin.Value;
            if (treatment.Carbs.HasValue) treatmentData["carbs"] = treatment.Carbs.Value;
            if (!string.IsNullOrEmpty(treatment.Notes)) treatmentData["notes"] = treatment.Notes;
            if (!string.IsNullOrEmpty(treatment.EnteredBy)) treatmentData["enteredBy"] = treatment.EnteredBy;
            if (treatment.Glucose.HasValue) treatmentData["glucose"] = treatment.Glucose.Value;
            if (!string.IsNullOrEmpty(treatment.GlucoseType)) treatmentData["glucoseType"] = treatment.GlucoseType;
            // Only include duration if non-zero (0 is default and means not explicitly set for seeding purposes)
            if (treatment.Duration > 0) treatmentData["duration"] = treatment.Duration.Value;

            var nsResponse = await NightscoutClient.PostAsJsonAsync("/api/v1/treatments", treatmentData);
            nsResponse.EnsureSuccessStatusCode();

            var nocResponse = await NocturneClient.PostAsJsonAsync("/api/v1/treatments", treatmentData);
            nocResponse.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Seeds device status to both systems, the same body to each. A status needs content
    /// (here an uploader battery): Nocturne stores a devicestatus by what it reports, so a bare
    /// <c>{device, created_at}</c> is accepted and stores nothing.
    /// </summary>
    protected async Task SeedDeviceStatusAsync(params DeviceStatus[] statuses)
    {
        foreach (var status in statuses)
        {
            var body = new Dictionary<string, object?>
            {
                ["device"] = status.Device,
                ["created_at"] = status.CreatedAt,
            };
            if (status.Uploader?.Battery is { } battery)
                body["uploader"] = new Dictionary<string, object?> { ["battery"] = battery };

            var nsResponse = await NightscoutClient.PostAsJsonAsync("/api/v1/devicestatus", body);
            nsResponse.EnsureSuccessStatusCode();

            var nocResponse = await NocturneClient.PostAsJsonAsync("/api/v1/devicestatus", body);
            nocResponse.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Seeds a <see cref="TestDataFactory.CreateProfile"/> profile to both systems, then has Nightscout
    /// reload once the profile is stored.
    /// </summary>
    /// <remarks>
    /// Nightscout requests its reload for a profile before it stores the profile (<c>create</c> in
    /// <c>lib/server/profile.js</c>), and that reload runs at once when no write came in the second
    /// before, or when its 5-second limit falls due, so it can read the profiles before this one is
    /// in. With no later write, no other reload starts until the minute heartbeat. A treatment delete
    /// requests its reload after the delete, so deleting a treatment that does not exist writes
    /// nothing and reloads with the profile stored.
    /// </remarks>
    protected async Task SeedProfileForTestAsync(bool flat = false)
    {
        var profile = TestDataFactory.CreateProfile(flat: flat);
        var nsProfile = new
        {
            defaultProfile = profile.DefaultProfile,
            startDate = profile.StartDate,
            mills = profile.Mills,
            units = profile.Units,
            store = profile.Store
        };

        (await NightscoutClient.PostAsJsonAsync("/api/v1/profile", nsProfile)).EnsureSuccessStatusCode();
        (await NocturneClient.PostAsJsonAsync("/api/v1/profile", profile)).EnsureSuccessStatusCode();
        (await NightscoutClient.DeleteAsync("/api/v1/treatments/000000000000000000000000")).EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Creates and seeds a sequence of test entries using TestDataFactory, the newest at
    /// <paramref name="startTime"/> (<see cref="TestTimeProvider.BaseTestTime"/> when null)
    /// </summary>
    protected async Task SeedEntrySequenceAsync(int count = 5, int intervalMinutes = 5, DateTimeOffset? startTime = null)
    {
        var entries = TestDataFactory.CreateEntrySequence(count, intervalMinutes, startTime);
        await SeedEntriesAsync(entries);
    }

    /// <summary>
    /// Ten seconds before the real clock, so a record seeded at it is already in the past on both
    /// servers. <see cref="TestTimeProvider.BaseTestTime"/> is fixed when the test process starts, so a
    /// record dated from it is as much older as the shard has run, and a value that depends on its age
    /// (insulin on board, a reading's or device status's recency) changes with the test order.
    /// </summary>
    protected static DateTimeOffset Recently() => DateTimeOffset.UtcNow.AddSeconds(-10);

    /// <summary>
    /// A bolus of <paramref name="units"/> given <paramref name="secondsEarlier"/> before
    /// <see cref="Recently"/>, for a test that compares the insulin on board it leaves. Keep the
    /// insulin a test has on board to 1 U or less, and give two boluses different times: the last
    /// bolus of two at one time is a tie the servers break differently.
    /// </summary>
    /// <remarks>
    /// Nightscout computes its properties when a reload finishes and Nocturne computes them at the
    /// request, a second or two later, or 20 seconds and more when the reload wait times out, and the
    /// two are compared exactly. So the insulin on board must not cross a rounding step in that time:
    /// 0.001 U, to which Nightscout rounds it and from which the bolus wizard preview's effect,
    /// outcome and estimate are computed. Nightscout's curve (<c>calcTreatment</c> in
    /// <c>lib/plugins/iob.js</c>, DIA 3) leaves <c>1 - 0.001852·x·(x - 1)</c> of each unit, where
    /// <c>x</c> is the bolus's age in minutes over 5, plus 1, so a fresh bolus loses almost nothing at
    /// first: <c>B</c> units still round to <c>B</c> while <c>B·0.001852·x·(x - 1) &lt; 0.0005</c>,
    /// which is 66 seconds for 1 U. Late in the curve the insulin on board and its slope reach zero
    /// together, so no bolus with insulin left holds still there: 5 U at 165 minutes has 0.04 U on
    /// board and loses 0.001 U every 9 seconds.
    /// </remarks>
    protected static Treatment FreshBolus(string eventType, double units, int secondsEarlier = 0) =>
        TestDataFactory.CreateTreatment(
            eventType: eventType, insulin: units, timestamp: Recently().AddSeconds(-secondsEarlier));

    /// <summary>
    /// Waits until the summary Nightscout serves at <paramref name="path"/> lists the seeded
    /// <paramref name="sgvs"/> and <paramref name="treatments"/>, and a profile when
    /// <paramref name="withProfile"/> is set, after the reload
    /// <see cref="WaitForNightscoutBodyAsync"/> waits for. Returns on timeout and leaves the
    /// assertion to report the difference.
    /// </summary>
    protected Task WaitForNightscoutReloadAsync(
        string path,
        int sgvs,
        int treatments = 0,
        bool withProfile = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WaitForNightscoutBodyAsync(
            path,
            body => body?["sgvs"]?.AsArray().Count == sgvs
                && body?["treatments"]?["treatments"]?.AsArray().Count == treatments
                && (!withProfile || body?["profile"] is JsonObject { Count: > 0 }),
            timeout,
            cancellationToken);

    /// <summary>
    /// Waits as <see cref="WaitForNightscoutBodyAsync"/> does until Nightscout's in-memory data
    /// (<c>/api/v2/ddata/at</c>) holds no entries, treatments, device statuses or profiles, for a
    /// test that compares that data without writing first. Returns on timeout and leaves the
    /// assertion to report the difference.
    /// </summary>
    protected Task WaitForNightscoutEmptyAsync(CancellationToken cancellationToken = default) =>
        WaitForNightscoutBodyAsync(
            "/api/v2/ddata/at",
            body => body is JsonObject
                && new[] { "sgvs", "mbgs", "treatments", "devicestatus", "profiles", "sitechangeTreatments" }
                    .All(key => body[key] is JsonArray { Count: 0 }),
            cancellationToken: cancellationToken);

    /// <summary>
    /// Waits until Nightscout has finished a reload of its in-memory data that started after this
    /// call, and <paramref name="ready"/> accepts the body it then serves at <paramref name="path"/>.
    /// A test that writes calls it once, after its last write. Returns on timeout and leaves the
    /// assertion to report the difference.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nightscout serves summary, properties and <c>ddata</c> reads from memory it reloads from
    /// Mongo when a write arrives: at once for the first write, again a second after the last of
    /// any later writes, and at least every 5 seconds while they keep arriving
    /// (<c>UPDATE_DEBOUNCE_WAIT</c> and <c>UPDATE_MAX_WAIT</c> in its <c>lib/server/bootevent.js</c>),
    /// and also on its heartbeat, once a minute. Until the reload that reads the last write, the
    /// previous test's data can still be served and satisfy <paramref name="ready"/>. A reload that
    /// started after this call reads every write before it, the cleanup's included, so one wait after
    /// the writes covers both. With no write after the previous wait, only the heartbeat starts such
    /// a reload, so a test waits once, for every condition it needs.
    /// </para>
    /// <para>
    /// The reload stamps <c>lastUpdated</c> (on <c>/api/v2/ddata/at</c>) when it starts, clears
    /// entries, treatments and device statuses, and fills each collection as its Mongo query
    /// answers; sgvs, profiles and the derived treatment lists hold the previous values until then,
    /// and the properties and the summary's profile change only after the last one. Nothing it
    /// serves marks the end, so a read counts only from <see cref="ReloadSettleTime"/> after the
    /// stamp, by Nightscout's own clock, and only if no later reload has started by the time the read
    /// has been answered.
    /// </para>
    /// </remarks>
    protected async Task WaitForNightscoutBodyAsync(
        string path,
        Func<JsonNode?, bool> ready,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        var since = await NightscoutClockAsync(cancellationToken);

        while (true)
        {
            var poll = TimeSpan.FromMilliseconds(250);
            if (await NightscoutReloadStartAsync(cancellationToken) is { } started && started >= since)
            {
                var settling = started + (long)ReloadSettleTime.TotalMilliseconds - await NightscoutClockAsync(cancellationToken);
                if (settling > 0)
                {
                    poll = TimeSpan.FromMilliseconds(settling);
                }
                else if (ready(await GetNightscoutJsonAsync(path, cancellationToken))
                    && await NightscoutReloadStartAsync(cancellationToken) == started)
                {
                    return;
                }
            }

            if (DateTime.UtcNow >= deadline)
                return;

            await Task.Delay(poll, cancellationToken);
        }
    }

    /// <summary>
    /// How long after a reload starts <see cref="WaitForNightscoutBodyAsync"/> takes it to have
    /// finished. Nightscout's log shows the reloads of these tests finishing 5 to 20 ms after they
    /// start.
    /// </summary>
    private static readonly TimeSpan ReloadSettleTime = TimeSpan.FromSeconds(1);

    private async Task<long> NightscoutClockAsync(CancellationToken cancellationToken) =>
        (await GetNightscoutJsonAsync("/api/v1/status.json", cancellationToken))?["serverTimeEpoch"]?.GetValue<long>()
        ?? throw new InvalidOperationException("Nightscout's status has no serverTimeEpoch.");

    private async Task<long?> NightscoutReloadStartAsync(CancellationToken cancellationToken) =>
        (await GetNightscoutJsonAsync("/api/v2/ddata/at", cancellationToken))?["lastUpdated"]?.GetValue<long>();

    private async Task<JsonNode?> GetNightscoutJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await NightscoutClient.GetAsync(path, cancellationToken);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    #endregion

    #region Parity Assertion Helpers

    /// <summary>
    /// Asserts that GET requests to both systems return equivalent responses.
    /// Automatically uses V3 JWT client for /api/v3/* paths.
    /// </summary>
    protected async Task AssertGetParityAsync(
        string path,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        Output.WriteLine($"Testing GET {path}");

        var nsClient = GetNightscoutClientForPath(path);
        var nsTask = nsClient.GetAsync(path, cancellationToken);
        var nocTask = NocturneClient.GetAsync(path, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        var nsResponse = await nsTask;
        var nocResponse = await nocTask;

        await AssertResponseParityAsync(nsResponse, nocResponse, $"GET {path}", options, test, cancellationToken);
    }

    /// <summary>As <see cref="AssertGetParityAsync"/>, with no credential on either request.</summary>
    protected async Task AssertAnonymousGetParityAsync(string path, [CallerMemberName] string test = "")
    {
        var (nightscout, nocturne) = Fixture.CreateAnonymousClients();
        using (nightscout)
        using (nocturne)
        {
            var nsResponse = await nightscout.GetAsync(path);
            var nocResponse = await nocturne.GetAsync(path);
            await AssertResponseParityAsync(nsResponse, nocResponse, $"GET {path}", options: null, test, CancellationToken.None);
        }
    }

    /// <summary>
    /// Asserts that POST requests to both systems return equivalent responses.
    /// Automatically uses V3 JWT client for /api/v3/* paths.
    /// </summary>
    protected async Task AssertPostParityAsync<T>(
        string path,
        T body,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        Output.WriteLine($"Testing POST {path}");

        var nsClient = GetNightscoutClientForPath(path);
        var nsTask = nsClient.PostAsJsonAsync(path, body, cancellationToken);
        var nocTask = NocturneClient.PostAsJsonAsync(path, body, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        var nsResponse = await nsTask;
        var nocResponse = await nocTask;

        await AssertResponseParityAsync(nsResponse, nocResponse, $"POST {path}", options, test, cancellationToken);
    }

    /// <summary>
    /// Asserts that PUT requests to both systems return equivalent responses.
    /// Automatically uses V3 JWT client for /api/v3/* paths.
    /// </summary>
    protected async Task AssertPutParityAsync<T>(
        string path,
        T body,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        Output.WriteLine($"Testing PUT {path}");

        var nsClient = GetNightscoutClientForPath(path);
        var nsTask = nsClient.PutAsJsonAsync(path, body, cancellationToken);
        var nocTask = NocturneClient.PutAsJsonAsync(path, body, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        var nsResponse = await nsTask;
        var nocResponse = await nocTask;

        await AssertResponseParityAsync(nsResponse, nocResponse, $"PUT {path}", options, test, cancellationToken);
    }

    /// <summary>
    /// Creates <paramref name="document"/> in a v3 collection on both systems, then asserts that
    /// each answers its own identifier with an equivalent document.
    /// </summary>
    protected async Task AssertReadByIdParityAsync<T>(
        string collection,
        T document,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        var path = $"/api/v3/{collection}";
        var nsCreated = await GetNightscoutClientForPath(path).PostAsJsonAsync(path, document, cancellationToken);
        var nocCreated = await NocturneClient.PostAsJsonAsync(path, document, cancellationToken);
        var nsIdentifier = await IdentifierOfAsync(nsCreated, cancellationToken);
        var nocIdentifier = await IdentifierOfAsync(nocCreated, cancellationToken);

        var nsResponse = await GetNightscoutClientForPath(path).GetAsync($"{path}/{nsIdentifier}", cancellationToken);
        var nocResponse = await NocturneClient.GetAsync($"{path}/{nocIdentifier}", cancellationToken);

        await AssertResponseParityAsync(nsResponse, nocResponse, $"GET {path}/{{id}}", options, test, cancellationToken);
    }

    /// <summary>
    /// Creates <paramref name="stored"/> in a v3 collection on both systems, then writes to it on both with
    /// <paramref name="write"/> (given each system's own identifier for it) and asserts that the answers are
    /// equivalent: a PUT to its identifier, or a POST that matches it.
    /// </summary>
    protected async Task AssertWriteToStoredParityAsync<TStored, TWrite>(
        string collection,
        TStored stored,
        bool put,
        Func<string, TWrite> write,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        var path = $"/api/v3/{collection}";
        var nsClient = GetNightscoutClientForPath(path);
        var nsIdentifier = await IdentifierOfAsync(await nsClient.PostAsJsonAsync(path, stored, cancellationToken), cancellationToken);
        var nocIdentifier = await IdentifierOfAsync(await NocturneClient.PostAsJsonAsync(path, stored, cancellationToken), cancellationToken);

        var nsResponse = put
            ? await nsClient.PutAsJsonAsync($"{path}/{nsIdentifier}", write(nsIdentifier), cancellationToken)
            : await nsClient.PostAsJsonAsync(path, write(nsIdentifier), cancellationToken);
        var nocResponse = put
            ? await NocturneClient.PutAsJsonAsync($"{path}/{nocIdentifier}", write(nocIdentifier), cancellationToken)
            : await NocturneClient.PostAsJsonAsync(path, write(nocIdentifier), cancellationToken);

        await AssertResponseParityAsync(
            nsResponse, nocResponse, $"{(put ? "PUT" : "POST")} {path} of a stored document", options, test, cancellationToken);
    }

    private static async Task<string> IdentifierOfAsync(HttpResponseMessage created, CancellationToken cancellationToken)
    {
        var body = await created.Content.ReadAsStringAsync(cancellationToken);
        created.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("identifier").GetString()!;
    }

    /// <summary>
    /// Asserts that DELETE requests to both systems return equivalent responses.
    /// Automatically uses V3 JWT client for /api/v3/* paths.
    /// </summary>
    protected async Task AssertDeleteParityAsync(
        string path,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        Output.WriteLine($"Testing DELETE {path}");

        var nsClient = GetNightscoutClientForPath(path);
        var nsTask = nsClient.DeleteAsync(path, cancellationToken);
        var nocTask = NocturneClient.DeleteAsync(path, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        var nsResponse = await nsTask;
        var nocResponse = await nocTask;

        await AssertResponseParityAsync(nsResponse, nocResponse, $"DELETE {path}", options, test, cancellationToken);
    }

    /// <summary>
    /// Asserts parity for arbitrary HTTP requests with headers.
    /// Automatically uses V3 JWT client for /api/v3/* paths.
    /// </summary>
    protected async Task AssertParityAsync(
        HttpMethod method,
        string path,
        HttpContent? content = null,
        Dictionary<string, string>? headers = null,
        ComparisonOptions? options = null,
        CancellationToken cancellationToken = default,
        [CallerMemberName] string test = "")
    {
        Output.WriteLine($"Testing {method} {path}");

        var nsClient = GetNightscoutClientForPath(path);
        var nsRequest = CreateRequest(method, path, content, headers);
        var nocRequest = CreateRequest(method, path, content, headers);

        var nsTask = nsClient.SendAsync(nsRequest, cancellationToken);
        var nocTask = NocturneClient.SendAsync(nocRequest, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        var nsResponse = await nsTask;
        var nocResponse = await nocTask;

        await AssertResponseParityAsync(nsResponse, nocResponse, $"{method} {path}", options, test, cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        HttpContent? content,
        Dictionary<string, string>? headers)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };

        if (headers != null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        return request;
    }

    private async Task AssertResponseParityAsync(
        HttpResponseMessage nsResponse,
        HttpResponseMessage nocResponse,
        string context,
        ComparisonOptions? options,
        string test,
        CancellationToken cancellationToken)
    {
        var divergence = ParityDivergences.Find(
            $"{GetType().Namespace![(GetType().Namespace!.LastIndexOf('.') + 1)..]}.{GetType().Name}.{test}",
            context.Split('?')[0]);
        if (divergence is { IgnoredPaths: null })
        {
            await AssertDivergenceAsync(nocResponse, context, divergence, cancellationToken);
            return;
        }

        if (divergence is not null)
        {
            Output.WriteLine($"{context}: compared with Nightscout except {string.Join(", ", divergence.IgnoredPaths!)}. {divergence.Reason}");
            options = (options ?? GetComparisonOptions()).WithIgnoredPaths(divergence.IgnoredPaths!);
        }

        var comparer = options != null ? new ResponseComparer(options) : Comparer;
        var result = await comparer.CompareAsync(nsResponse, nocResponse, context, cancellationToken);

        if (!result.IsMatch)
        {
            Output.WriteLine(result.ToString());

            // Output raw responses for debugging
            Output.WriteLine("--- Nightscout Response ---");
            Output.WriteLine($"Status: {(int)nsResponse.StatusCode} {nsResponse.StatusCode}");
            Output.WriteLine(await nsResponse.Content.ReadAsStringAsync(cancellationToken));

            Output.WriteLine("--- Nocturne Response ---");
            Output.WriteLine($"Status: {(int)nocResponse.StatusCode} {nocResponse.StatusCode}");
            Output.WriteLine(await nocResponse.Content.ReadAsStringAsync(cancellationToken));
        }

        result.IsMatch.Should().BeTrue(result.ToString());
    }

    /// <summary>
    /// Asserts what Nocturne answers on a request <see cref="ParityDivergences"/> exempts from the
    /// comparison with Nightscout.
    /// </summary>
    private async Task AssertDivergenceAsync(
        HttpResponseMessage nocResponse,
        string context,
        ParityDivergences.Divergence divergence,
        CancellationToken cancellationToken)
    {
        Output.WriteLine($"{context}: not compared with Nightscout. {divergence.Reason}");

        var body = await nocResponse.Content.ReadAsStringAsync(cancellationToken);
        ((int)nocResponse.StatusCode).Should().Be(divergence.Status, $"{context} answered {body}");
        nocResponse.Content.Headers.ContentType?.MediaType.Should().EndWith("json", context);
        using var document = JsonDocument.Parse(body);
        document.RootElement.ValueKind.Should().Be(divergence.Body, $"{context} answered {body}");
    }

    #endregion

    #region Utility Methods

    /// <summary>
    /// Logs a message to the test output
    /// </summary>
    protected void Log(string message) => Output.WriteLine(message);

    /// <summary>
    /// Gets a response from both systems for manual inspection
    /// </summary>
    protected async Task<(HttpResponseMessage Nightscout, HttpResponseMessage Nocturne)> GetBothResponsesAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var nsTask = NightscoutClient.GetAsync(path, cancellationToken);
        var nocTask = NocturneClient.GetAsync(path, cancellationToken);

        await Task.WhenAll(nsTask, nocTask);

        return (await nsTask, await nocTask);
    }

    #endregion
}
