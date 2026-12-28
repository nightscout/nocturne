using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Nocturne.Core.Alerts.Native;

/// <summary>
/// P/Invoke bindings for the nocturne_alerts Rust library
/// (<c>crates/nocturne-alerts-ffi</c>). The C ABI is JSON-in/JSON-out: every
/// argument is a NUL-terminated UTF-8 string and every returned pointer is a
/// NUL-terminated UTF-8 string allocated in Rust.
/// </summary>
/// <remarks>
/// All functions that return strings allocate memory in Rust. Call
/// <see cref="FreeString"/> exactly once per returned pointer to prevent
/// memory leaks — the public wrappers here do that in a try/finally.
/// The library never throws across the boundary: failures come back as
/// <c>{"ok": false, "error": "…"}</c> envelopes (see crates/nocturne-alerts-ffi/README.md).
/// </remarks>
public static partial class AlertsInterop
{
    private const string LibraryName = "nocturne_alerts";

    private const string FreeStringExport = "nocturne_alerts_free_string";
    private const string VersionExport = "nocturne_alerts_version";
    private const string TzdbVersionExport = "nocturne_alerts_tzdb_version";
    private const string ClockToleranceExport = "nocturne_alerts_clock_tolerance_ms";
    private const string HoldBoundExport = "nocturne_alerts_hold_bound_ms";
    private const string LongGapExport = "nocturne_alerts_long_gap_ms";
    private const string SnoozeTrendHistoryExport = "nocturne_alerts_snooze_trend_history_ms";
    private const string RenotifyLimitsExport = "nocturne_alerts_renotify_limits";
    private const string EvaluateExport = "nocturne_alerts_evaluate";
    private const string EvaluateNodeExport = "nocturne_alerts_evaluate_node";
    private const string LeafPathsExport = "nocturne_alerts_leaf_paths";
    private const string ClassifyExport = "nocturne_alerts_classify";
    private const string ValidateExport = "nocturne_alerts_validate";
    private const string ReplayExport = "nocturne_alerts_replay";
    private const string DescribeExport = "nocturne_alerts_describe";
    private const string ReferencesWallClockExport = "nocturne_alerts_references_wall_clock";
    private const string RuleReadsExport = "nocturne_alerts_rule_reads";
    private const string MigrateExport = "nocturne_alerts_migrate";

    /// <summary>Every export bound below; <see cref="Probe"/> resolves each one.</summary>
    private static readonly string[] BoundExports =
    [
        FreeStringExport, VersionExport, TzdbVersionExport, ClockToleranceExport, HoldBoundExport, LongGapExport, SnoozeTrendHistoryExport, RenotifyLimitsExport,
        EvaluateExport, EvaluateNodeExport,
        LeafPathsExport, ClassifyExport, ValidateExport, ReplayExport, DescribeExport,
        ReferencesWallClockExport, RuleReadsExport, MigrateExport,
        TrackerProcessExport, TrackerForceCloseExport, TrackerCloseElapsedHysteresisExport, TrackerActExport, SnoozePolicyExport,
    ];

    /// <summary>
    /// The <c>nocturne-alerts-ffi</c> package version this assembly was built against, stamped
    /// from the crate's Cargo.toml by the csproj.
    /// </summary>
    public static string ExpectedVersion { get; } =
        typeof(AlertsInterop).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "NocturneAlertsExpectedVersion")?.Value ?? string.Empty;

    private static IntPtr _resolvedHandle;

    static AlertsInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(AlertsInterop).Assembly, ResolveLibrary);
    }

    /// <summary>
    /// Probes, in order: <c>NOCTURNE_ALERTS_NATIVE_DIR</c> (set by CI after a fresh
    /// cargo build), <c>runtimes/{rid}/native</c> under the application base directory
    /// (the csproj packing layout), and the application base directory itself; then
    /// falls back to the default loader search.
    /// </summary>
    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName)
            return IntPtr.Zero;

        foreach (var candidate in CandidatePaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return _resolvedHandle = handle;
        }

        return IntPtr.Zero; // fall back to the default loader search
    }

    private static IEnumerable<string> CandidatePaths()
    {
        var fileName = PlatformFileName();

        var overrideDir = Environment.GetEnvironmentVariable("NOCTURNE_ALERTS_NATIVE_DIR");
        if (!string.IsNullOrEmpty(overrideDir))
            yield return Path.Combine(overrideDir, fileName);

        var rid = RuntimeInformation.RuntimeIdentifier;
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", fileName);

        // The csproj packs into the portable x64 RIDs; probe them when the
        // runtime RID is more specific (e.g. win-x64 vs win10-x64).
        var packedRid = OperatingSystem.IsWindows() ? "win-x64"
            : OperatingSystem.IsMacOS() ? "osx-x64"
            : "linux-x64";
        if (packedRid != rid)
            yield return Path.Combine(AppContext.BaseDirectory, "runtimes", packedRid, "native", fileName);

        yield return Path.Combine(AppContext.BaseDirectory, fileName);
    }

    private static string PlatformFileName() =>
        OperatingSystem.IsWindows() ? "nocturne_alerts.dll"
        : OperatingSystem.IsMacOS() ? "libnocturne_alerts.dylib"
        : "libnocturne_alerts.so";

    /// <summary>
    /// Free a string that was returned by a nocturne_alerts function.
    /// </summary>
    /// <param name="ptr">Pointer returned by one of the nocturne_alerts functions.</param>
    [LibraryImport(LibraryName, EntryPoint = FreeStringExport)]
    public static partial void FreeString(IntPtr ptr);

    /// <summary>Crate version as a plain string. Must be freed with FreeString.</summary>
    [LibraryImport(LibraryName, EntryPoint = VersionExport)]
    private static partial IntPtr VersionNative();

    /// <summary>
    /// The IANA time zone database release compiled into the library (e.g. <c>2025b</c>). Must be
    /// freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = TzdbVersionExport)]
    private static partial IntPtr TzdbVersionNative();

    /// <summary>
    /// How far ahead of now an anchor may be and still read as now, in milliseconds
    /// (docs/alerts/engine-semantics.md §5.4). A plain integer, not freed.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = ClockToleranceExport)]
    private static partial long ClockToleranceNative();

    /// <summary>
    /// How long a rule may hold before its hold is reported, in milliseconds
    /// (docs/alerts/engine-semantics.md §6.4). A plain integer, not freed.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = HoldBoundExport)]
    private static partial long HoldBoundNative();

    /// <summary>
    /// The longest gap in what a rule is judged on that an acknowledgement outlasts, in milliseconds
    /// (docs/alerts/engine-semantics.md §6.5.8). A plain integer, not freed.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = LongGapExport)]
    private static partial long LongGapNative();

    /// <summary>
    /// How far before now a lapsed snooze's trend gate reads readings, in milliseconds
    /// (docs/alerts/engine-semantics.md §6.5). A plain integer, not freed.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = SnoozeTrendHistoryExport)]
    private static partial long SnoozeTrendHistoryNative();

    /// <summary>
    /// The limits a rule's repeat is held to, as a JSON object. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = RenotifyLimitsExport)]
    private static partial IntPtr RenotifyLimitsNative();

    /// <summary>
    /// Evaluates one rule for one tick. Request/response are the JSON envelopes
    /// documented in crates/nocturne-alerts-ffi/README.md. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = EvaluateExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr EvaluateNative(string requestJson);

    /// <summary>
    /// Evaluates one condition node for one instant outside the per-rule driver
    /// (auxiliary scopes: snooze conditions, sweep auto-resolve). Request/response
    /// are the JSON envelopes documented in crates/nocturne-alerts-ffi/README.md.
    /// Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = EvaluateNodeExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr EvaluateNodeNative(string requestJson);

    /// <summary>
    /// Enumerates the canonical condition paths and leaf ids of a condition tree
    /// (for timer-pruning hosts). Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = LeafPathsExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr LeafPathsNative(string conditionNodeJson);

    /// <summary>
    /// Derives a rule's scope class (low/high/composite/undirected) for scoped Do
    /// Not Disturb. Request/response are the JSON envelopes documented in
    /// crates/nocturne-alerts-ffi/README.md. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = ClassifyExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr ClassifyNative(string requestJson);

    /// <summary>
    /// Checks a rule's condition trees for everything a save should reject. Request/response
    /// are the JSON envelopes documented in crates/nocturne-alerts-ffi/README.md. Must be
    /// freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = ValidateExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr ValidateNative(string requestJson);

    /// <summary>
    /// Replays a rule set over a series of ticks. Request/response are the JSON envelopes
    /// documented in crates/nocturne-alerts-ffi/README.md. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = ReplayExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr ReplayNative(string requestJson);

    /// <summary>
    /// Decodes a rule's condition trees into leaf-id-tagged descriptions. Request/response are
    /// the JSON envelopes documented in crates/nocturne-alerts-ffi/README.md. Must be freed with
    /// FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = DescribeExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr DescribeNative(string requestJson);

    /// <summary>
    /// Whether a rule must also be evaluated on the wall clock. Request/response are the JSON
    /// envelopes documented in crates/nocturne-alerts-ffi/README.md. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = ReferencesWallClockExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr ReferencesWallClockNative(string requestJson);

    /// <summary>
    /// The context facts a rule reads. Request/response are the JSON envelopes documented in
    /// crates/nocturne-alerts-ffi/README.md. Must be freed with FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = RuleReadsExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr RuleReadsNative(string requestJson);

    /// <summary>
    /// Rewrites one stored condition tree from condition schema 1 to schema 2. Request/response are
    /// the JSON envelopes documented in crates/nocturne-alerts-ffi/README.md. Must be freed with
    /// FreeString.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = MigrateExport, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr MigrateNative(string requestJson);

    /// <summary>Get the nocturne_alerts library version as a managed string.</summary>
    public static string GetVersion() => ConsumeString(VersionNative(), string.Empty);

    /// <summary>The IANA time zone database release the library evaluates zones with.</summary>
    public static string GetTzdbVersion() => ConsumeString(TzdbVersionNative(), string.Empty);

    /// <summary>The engine's clock tolerance (docs/alerts/engine-semantics.md §5.4).</summary>
    public static TimeSpan GetClockTolerance() => TimeSpan.FromMilliseconds(ClockToleranceNative());

    /// <summary>The engine's hold bound (docs/alerts/engine-semantics.md §6.4).</summary>
    public static TimeSpan GetHoldBound() => TimeSpan.FromMilliseconds(HoldBoundNative());

    /// <inheritdoc cref="LongGapNative"/>
    public static TimeSpan GetLongGap() => TimeSpan.FromMilliseconds(LongGapNative());

    /// <summary>The trend gate's reading history (docs/alerts/engine-semantics.md §6.5).</summary>
    public static TimeSpan GetSnoozeTrendHistory() => TimeSpan.FromMilliseconds(SnoozeTrendHistoryNative());

    /// <summary>
    /// The limits a rule's repeat is held to. Every field must be present, so a library whose object
    /// has drifted from <see cref="RenotifyLimits"/> throws <see cref="JsonException"/> rather than
    /// reading as zero.
    /// </summary>
    public static RenotifyLimits GetRenotifyLimits() => ParseRenotifyLimits(ConsumeString(RenotifyLimitsNative(), "{}"));

    internal static RenotifyLimits ParseRenotifyLimits(string json) =>
        JsonSerializer.Deserialize<RenotifyLimits>(json, AlertEnvelopeJson.Options)
        ?? throw new JsonException("The alert engine reported no renotify limits.");

    /// <summary>Raw evaluate call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Evaluate(string requestJson) => ConsumeString(EvaluateNative(requestJson), "{}");

    /// <summary>Raw evaluate-node call: request envelope JSON in, response envelope JSON out.</summary>
    public static string EvaluateNode(string requestJson) => ConsumeString(EvaluateNodeNative(requestJson), "{}");

    /// <summary>Raw leaf-paths call: condition node JSON in, response envelope JSON out.</summary>
    public static string LeafPaths(string conditionNodeJson) => ConsumeString(LeafPathsNative(conditionNodeJson), "{}");

    /// <summary>Raw classify call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Classify(string requestJson) => ConsumeString(ClassifyNative(requestJson), "{}");

    /// <summary>Raw validate call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Validate(string requestJson) => ConsumeString(ValidateNative(requestJson), "{}");

    /// <summary>Raw replay call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Replay(string requestJson) => ConsumeString(ReplayNative(requestJson), "{}");

    /// <summary>Raw describe call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Describe(string requestJson) => ConsumeString(DescribeNative(requestJson), "{}");

    /// <summary>Raw references-wall-clock call: request envelope JSON in, response envelope JSON out.</summary>
    public static string ReferencesWallClock(string requestJson) =>
        ConsumeString(ReferencesWallClockNative(requestJson), "{}");

    /// <summary>Raw rule-reads call: request envelope JSON in, response envelope JSON out.</summary>
    public static string RuleReads(string requestJson) => ConsumeString(RuleReadsNative(requestJson), "{}");

    /// <summary>Raw migrate call: request envelope JSON in, response envelope JSON out.</summary>
    public static string Migrate(string requestJson) => ConsumeString(MigrateNative(requestJson), "{}");

    private static string ConsumeString(IntPtr ptr, string fallback)
    {
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? fallback;
        }
        finally
        {
            FreeString(ptr);
        }
    }

    /// <summary>Whether the native nocturne_alerts library loads and passes <see cref="Probe"/>.</summary>
    public static bool IsAvailable() => Probe().IsAvailable;

    /// <summary>
    /// Loads the native library and checks it is the build this binding expects: its version
    /// equals <see cref="ExpectedVersion"/>, every bound export resolves and it reports a tzdb
    /// release, so a stale library fails here rather than on the first rule it evaluates.
    /// </summary>
    public static NativeProbeResult Probe()
    {
        try
        {
            var version = GetVersion();
            var handle = _resolvedHandle;
            if (handle == IntPtr.Zero
                && !NativeLibrary.TryLoad(LibraryName, typeof(AlertsInterop).Assembly, null, out handle))
                return NativeProbeResult.Unavailable("the library answered but its handle could not be obtained");

            var verified = Verify(version, ExpectedVersion, export => NativeLibrary.TryGetExport(handle, export, out _));
            if (!verified.IsAvailable)
                return verified;

            var tzdb = GetTzdbVersion();
            if (string.IsNullOrEmpty(tzdb))
                return NativeProbeResult.Unavailable("the library reports no tzdb release");

            GetRenotifyLimits();
            return verified with { Version = version, TzdbVersion = tzdb };
        }
        catch (DllNotFoundException ex)
        {
            return NativeProbeResult.Unavailable(ex.Message);
        }
        catch (JsonException ex)
        {
            return NativeProbeResult.Unavailable($"the library reports malformed renotify limits: {ex.Message}");
        }
        catch (EntryPointNotFoundException ex)
        {
            return NativeProbeResult.Unavailable(ex.Message);
        }
        catch (BadImageFormatException ex)
        {
            // A cdylib built for the wrong architecture (an arm64 .so on an amd64 host)
            // loads far enough to fail here rather than to not be found at all.
            return NativeProbeResult.Unavailable(ex.Message);
        }
    }

    internal static NativeProbeResult Verify(string reportedVersion, string expectedVersion, Func<string, bool> exportResolves)
    {
        if (string.IsNullOrEmpty(expectedVersion))
            return NativeProbeResult.Unavailable("this build carries no expected library version");
        if (reportedVersion != expectedVersion)
            return NativeProbeResult.Unavailable(
                $"the library reports version '{reportedVersion}' but this build expects '{expectedVersion}'");

        var missing = BoundExports.Where(e => !exportResolves(e)).ToList();
        return missing.Count == 0
            ? NativeProbeResult.Available
            : NativeProbeResult.Unavailable($"the library does not export {string.Join(", ", missing)}");
    }
}

/// <summary>The outcome of <see cref="AlertsInterop.Probe"/>.</summary>
/// <param name="Failure">Why the library is unusable, or <see langword="null"/> when it is usable.</param>
/// <param name="Version">The library version, when it is usable.</param>
/// <param name="TzdbVersion">The IANA time zone database release it evaluates with, when it is usable.</param>
public readonly record struct NativeProbeResult(string? Failure, string? Version = null, string? TzdbVersion = null)
{
    public static NativeProbeResult Available => default;

    public bool IsAvailable => Failure is null;

    public static NativeProbeResult Unavailable(string failure) => new(failure);
}
