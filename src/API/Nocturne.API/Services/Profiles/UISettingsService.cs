using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Persists a tenant's UI settings in its <see cref="UISettingsEntity"/> row, one JSON column per
/// <see cref="UISettingsSections"/> entry plus one for the alarm configuration.
/// </summary>
/// <remarks>
/// Every value has exactly one owning column. The alarm configuration lives only in
/// <see cref="UISettingsEntity.AlarmConfiguration"/>: the notifications column is written without its
/// <see cref="NotificationSettings.AlarmConfiguration"/> so no second copy can go stale.
/// Anything a read serves but no tenant owns is not stored at all, per
/// <see cref="UISettingsSection.OmittedProperties"/>, so a client that sends it back cannot persist
/// it.
/// </remarks>
/// <seealso cref="IUISettingsService"/>
public class UISettingsService : IUISettingsService
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<UISettingsService> _logger;
    private readonly ISensorSessionInferenceRunner _sensorSessions;
    private readonly ITenantAccessor _tenants;

    /// <summary>First key of the advisory lock that serialises writes of one tenant's UI settings.</summary>
    private const int UISettingsLockClass = 0x5549_5350;

    private sealed record Column(Func<UISettingsEntity, string?> Get, Action<UISettingsEntity, string?> Set);

    /// <summary>The column owning each section of <see cref="UISettingsSections.All"/>, by section name.</summary>
    private static readonly IReadOnlyDictionary<string, Column> SectionColumns = new Dictionary<string, Column>
    {
        ["devices"] = new(r => r.Devices, (r, v) => r.Devices = v),
        ["algorithm"] = new(r => r.Algorithm, (r, v) => r.Algorithm = v),
        [UISettingsSections.Features] = new(r => r.Features, (r, v) => r.Features = v),
        [UISettingsSections.Notifications] = new(r => r.Notifications, (r, v) => r.Notifications = v),
        ["services"] = new(r => r.Services, (r, v) => r.Services = v),
        [UISettingsSections.DataQuality] = new(r => r.DataQuality, (r, v) => r.DataQuality = v),
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public UISettingsService(
        INocturneDbContextFactory contexts,
        ILogger<UISettingsService> logger,
        ISensorSessionInferenceRunner sensorSessions,
        ITenantAccessor tenants)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger;
        _sensorSessions = sensorSessions;
        _tenants = tenants;
    }

    /// <inheritdoc />
    public async Task<UISettingsConfiguration> GetSettingsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var stored = await ReadRowAsync(cancellationToken);
        var settings = new UISettingsConfiguration();

        foreach (var section in UISettingsSections.All)
        {
            ReadSection(settings, section, stored);
        }

        return settings;
    }

    /// <summary>
    /// Reads <paramref name="section"/> from the stored row into <paramref name="settings"/>, which keeps the
    /// section's defaults when the row holds none. The notifications section carries the alarm configuration
    /// its own column holds, and the features section its widgets as the catalog serves them.
    /// </summary>
    private static void ReadSection(UISettingsConfiguration settings, UISettingsSection section, UISettingsEntity? stored)
    {
        var value = Deserialize(stored == null ? null : SectionColumns[section.Name].Get(stored), section.Type);
        if (value != null)
        {
            section.Set(settings, value);
        }

        if (section.Name == UISettingsSections.Notifications)
        {
            (settings.Notifications ??= new NotificationSettings()).AlarmConfiguration = AlarmConfigurationOf(stored);
        }
        else if (section.Name == UISettingsSections.Features)
        {
            settings.Features.Widgets = WidgetCatalog.MainSectionsOf(settings.Features.Widgets);
        }
    }

    /// <inheritdoc />
    public async Task<UISettingsConfiguration> SaveSettingsAsync(
        UISettingsConfiguration settings,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var marked = 0;
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                var row = await LockedRowAsync(db, token);
                foreach (var section in UISettingsSections.All)
                {
                    var value = section.Get(settings);
                    if (value != null)
                    {
                        WriteSection(row, section.Name, value);
                    }
                }

                await db.SaveChangesAsync(token);
                marked = await MarkInferredSessionsAsync(db, row, UISettingsSections.DataQuality, settings.DataQuality, token);
            },
            cancellationToken
        );
        _logger.LogInformation("UI settings saved successfully");

        await FollowMarkAsync(marked);
        return settings;
    }

    /// <inheritdoc />
    public async Task<T?> GetSectionAsync<T>(
        string sectionName,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        if (IsAlarmConfigurationName(sectionName))
        {
            return await GetAlarmConfigurationAsync(cancellationToken) as T;
        }

        if (UISettingsSections.Find(sectionName) is not { } section)
        {
            return null;
        }

        var settings = new UISettingsConfiguration();
        ReadSection(settings, section, await ReadRowAsync(cancellationToken));
        return section.Get(settings) as T;
    }

    /// <inheritdoc />
    public async Task<T> PatchSectionAsync<T>(
        string sectionName,
        JsonElement patch,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        var section = PatchableSection<T>(sectionName, patch);
        EnsureFits(section, patch);

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var marked = 0;
        var patched = await db.ExecuteInTransactionAsync<object>(
            async token =>
            {
                var row = await LockedRowAsync(db, token);

                var stored = SectionColumns[section.Name].Get(row);
                var current = stored == null ? null : JsonNode.Parse(stored);
                if (section.Type == typeof(NotificationSettings))
                {
                    current = WithAlarmConfiguration(current, row.AlarmConfiguration);
                }

                var value = ApplyPatch(section, current, patch);

                WriteSection(row, section.Name, value);
                await db.SaveChangesAsync(token);
                marked = await MarkInferredSessionsAsync(db, row, section.Name, value, token);

                return value;
            },
            ct: cancellationToken
        );

        _logger.LogInformation("Settings section {Section} patched successfully", section.Name);

        await FollowMarkAsync(marked);
        return (T)patched;
    }

    /// <inheritdoc />
    public T PreviewPatch<T>(string sectionName, T? current, JsonElement patch)
        where T : class
    {
        var section = PatchableSection<T>(sectionName, patch);
        EnsureFits(section, patch);

        return (T)ApplyPatch(section, current == null ? null : JsonSerializer.SerializeToNode(current, JsonOptions), patch);
    }

    private static UISettingsSection PatchableSection<T>(string sectionName, JsonElement patch)
    {
        var section =
            UISettingsSections.Find(sectionName)
            ?? throw new ArgumentException(
                $"Unknown UI settings section: {sectionName}",
                nameof(sectionName)
            );
        if (section.Type != typeof(T))
        {
            throw new ArgumentException(
                $"Section {section.Name} is a {section.Type.Name}, not a {typeof(T).Name}",
                nameof(sectionName)
            );
        }

        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new InputRefusedException("A section patch is a JSON object.");
        }

        return section;
    }

    /// <summary>
    /// Refuses a patch the section cannot hold, before any row is read, so a fault found later is
    /// the stored row's and not the caller's. A patch that reads as the section's type over an
    /// empty row reads as it over any row whose own properties read.
    /// </summary>
    /// <exception cref="InputRefusedException">The patch names a key the section has no property for, or gives one a value of the wrong type.</exception>
    private static void EnsureFits(UISettingsSection section, JsonElement patch)
    {
        JsonMergePatch.EnsureNamesOf(section.Type, patch, JsonOptions);
        try
        {
            ApplyPatch(section, null, patch);
        }
        catch (JsonException ex)
        {
            throw new InputRefusedException($"{LogText.Quote(ex.Path?.TrimStart('$', '.'))} has a value of the wrong type.", ex);
        }
    }

    /// <summary>
    /// <paramref name="current"/> with <paramref name="patch"/> merged over it, as the section's own
    /// type. Properties neither names take the type's defaults.
    /// </summary>
    /// <exception cref="JsonException">The merged section does not fit the section's type.</exception>
    private static object ApplyPatch(UISettingsSection section, JsonNode? current, JsonElement patch)
    {
        return JsonMergePatch.Merge(current, patch).Deserialize(section.Type, JsonOptions)!;
    }

    /// <summary>
    /// The notifications section with the alarm configuration its own column holds, which a patch of
    /// the notifications section merges into.
    /// </summary>
    private static JsonNode? WithAlarmConfiguration(JsonNode? notifications, string? alarmConfiguration)
    {
        if (alarmConfiguration == null)
        {
            return notifications;
        }

        var node = notifications as JsonObject ?? new JsonObject();
        node["alarmConfiguration"] = JsonNode.Parse(alarmConfiguration);
        return node;
    }

    /// <inheritdoc />
    public async Task<UserAlarmConfiguration> GetAlarmConfigurationAsync(
        CancellationToken cancellationToken = default
    )
    {
        return AlarmConfigurationOf(await ReadRowAsync(cancellationToken));
    }

    /// <inheritdoc />
    public async Task<UserAlarmConfiguration> SaveAlarmConfigurationAsync(
        UserAlarmConfiguration config,
        CancellationToken cancellationToken = default
    )
    {
        var saved = (await ChangeAlarmConfigurationAsync(_ => config, cancellationToken))!;
        _logger.LogInformation(
            "Alarm configuration saved with {ProfileCount} profiles",
            saved.Profiles?.Count ?? 0
        );

        return saved;
    }

    /// <inheritdoc />
    public async Task<UserAlarmConfiguration> AddOrUpdateAlarmProfileAsync(
        AlarmProfileConfiguration profile,
        CancellationToken cancellationToken = default
    )
    {
        // A blank id would match every other blank-id profile on the next upsert, so the
        // list could never hold more than one of them.
        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            profile.Id = Guid.CreateVersion7().ToString();
        }

        return (await ChangeAlarmConfigurationAsync(
            config =>
            {
                config.Profiles ??= [];

                var existing = config.Profiles.FindIndex(p => p.Id == profile.Id);
                if (existing >= 0)
                {
                    config.Profiles[existing] = profile;
                }
                else
                {
                    config.Profiles.Add(profile);
                }

                return config;
            },
            cancellationToken
        ))!;
    }

    /// <inheritdoc />
    public Task<UserAlarmConfiguration?> DeleteAlarmProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default
    )
    {
        return ChangeAlarmConfigurationAsync(
            config =>
            {
                config.Profiles ??= [];
                return config.Profiles.RemoveAll(p => p.Id == profileId) == 0 ? null : config;
            },
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<Guid?> GetPendingSensorDetectionStepAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.UISettings.Select(r => r.SensorDetectionStepPending).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task ClearPendingSensorDetectionStepAsync(Guid step, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        await db.UISettings
            .Where(r => r.SensorDetectionStepPending == step)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SensorDetectionStepPending, (Guid?)null), cancellationToken);
    }

    /// <inheritdoc />
    public async Task PendSensorDetectionStepIfOnAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                var row = await LockedRowAsync(db, token);
                var settings = new UISettingsConfiguration();
                ReadSection(settings, UISettingsSections.Find(UISettingsSections.DataQuality)!, row);
                if (!settings.DataQuality.SensorChangeDetection.Enabled)
                {
                    return;
                }

                row.SensorDetectionStepPending = Guid.CreateVersion7();
                await db.SaveChangesAsync(token);
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Reads the alarm configuration, applies <paramref name="change"/> and writes the result, with
    /// the tenant's UI settings locked from the read to the commit, so concurrent changes and patches
    /// of the notifications section apply one after another.
    /// </summary>
    /// <param name="change">The configuration to write, or null to write nothing.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What <paramref name="change"/> returned.</returns>
    private async Task<UserAlarmConfiguration?> ChangeAlarmConfigurationAsync(
        Func<UserAlarmConfiguration, UserAlarmConfiguration?> change,
        CancellationToken cancellationToken
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var row = await LockedRowAsync(db, token);

                var changed = change(AlarmConfigurationOf(row));
                if (changed == null)
                {
                    return null;
                }

                row.AlarmConfiguration = SerializeAlarmConfiguration(changed);
                await db.SaveChangesAsync(token);

                return changed;
            },
            ct: cancellationToken
        );
    }

    /// <summary>
    /// Brings the hidden mark of the tenant's inferred sensor starts
    /// (<see cref="InferredSensorSessionVisibility"/>) in line with the data quality section just
    /// written, in the same transaction. Every write of the section passes through here, so no reader
    /// sees the setting and the rows disagree.
    /// </summary>
    /// <returns>
    /// The rows whose mark changed: none unless this write turned sensor change detection on or off,
    /// as read under the settings lock, so a write of the same value, or the loser of two concurrent
    /// writes of one value, changes none. A write that turned it on also leaves the tracker step owed
    /// (<see cref="GetPendingSensorDetectionStepAsync"/>); a replay of a commit that landed changes
    /// no row, so it keeps the step the landed commit left.
    /// </returns>
    private static async Task<int> MarkInferredSessionsAsync(
        NocturneDbContext db, UISettingsEntity row, string sectionName, object? value, CancellationToken cancellationToken)
    {
        if (sectionName != UISettingsSections.DataQuality || value is not DataQualitySettings dataQuality)
        {
            return 0;
        }

        var enabled = dataQuality.SensorChangeDetection.Enabled;
        var marked = await db.SetInferredSensorSessionsHiddenAsync(!enabled, cancellationToken);
        if (marked > 0 && enabled)
        {
            row.SensorDetectionStepPending = Guid.CreateVersion7();
            await db.SaveChangesAsync(cancellationToken);
        }

        return marked;
    }

    /// <summary>
    /// Puts the trackers in step with a write whose mark changed rows
    /// (<see cref="Nocturne.Core.Contracts.Devices.ISensorSessionInferenceService.ApplyDetectionSettingAsync"/>).
    /// It runs through <see cref="ISensorSessionInferenceRunner"/>, which reads as no one, so a writer's
    /// history clamp narrows nothing, and with no token a caller can cancel: the setting is already
    /// committed.
    /// </summary>
    private Task FollowMarkAsync(int marked)
        => marked > 0 && _tenants.Context is { } tenant
            ? _sensorSessions.RunAsync(tenant, (inference, token) => inference.ApplyDetectionSettingAsync(token), CancellationToken.None)
            : Task.CompletedTask;

    /// <summary>
    /// The tenant's row, tracked, after taking the lock that serialises its writes; a new row when the
    /// tenant has none. An advisory lock, not a row lock, because a row nobody has saved yet has
    /// nothing to lock.
    /// </summary>
    internal static async Task<UISettingsEntity> LockedRowAsync(NocturneDbContext db, CancellationToken cancellationToken)
    {
        await db.LockForTransactionAsync(UISettingsLockClass, db.TenantId, cancellationToken);

        var row = await db.UISettings.FirstOrDefaultAsync(cancellationToken);
        if (row == null)
        {
            row = new UISettingsEntity { TenantId = db.TenantId };
            db.UISettings.Add(row);
        }

        return row;
    }

    private async Task<UISettingsEntity?> ReadRowAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.UISettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The stored alarm configuration, else an empty one. A column carrying an explicit JSON null
    /// binds over the property initialiser, so a read that succeeded can still find nothing.
    /// </summary>
    private static UserAlarmConfiguration AlarmConfigurationOf(UISettingsEntity? row)
    {
        return Deserialize(row?.AlarmConfiguration, typeof(UserAlarmConfiguration)) as UserAlarmConfiguration
            ?? new UserAlarmConfiguration();
    }

    /// <summary>
    /// The JSON the alarm column stores. A blank sound id is cleared to null first, so the alarm plays
    /// the default of its urgency.
    /// </summary>
    private static string SerializeAlarmConfiguration(UserAlarmConfiguration? config)
    {
        foreach (var audio in (config?.Profiles ?? []).Select(p => p.Audio))
        {
            if (audio is not null && string.IsNullOrWhiteSpace(audio.SoundId))
            {
                audio.SoundId = null;
            }
        }

        return JsonSerializer.Serialize(config, JsonOptions);
    }

    private static bool IsAlarmConfigurationName(string sectionName)
    {
        return sectionName.ToLowerInvariant() is "alarms" or "alarmconfiguration";
    }

    private static object? Deserialize(string? value, Type type)
    {
        return value == null ? null : JsonSerializer.Deserialize(value, type, JsonOptions);
    }

    /// <summary>
    /// Sets the column owning <paramref name="sectionSettings"/>, minus whatever the section's
    /// <see cref="UISettingsSection.OmittedProperties"/> keeps off it. The notifications section
    /// splits in two, so its alarm configuration is additionally set on the column that owns it.
    /// </summary>
    private static void WriteSection(UISettingsEntity row, string sectionName, object sectionSettings)
    {
        if (sectionSettings is NotificationSettings notifications)
        {
            row.AlarmConfiguration = SerializeAlarmConfiguration(notifications.AlarmConfiguration);
        }

        SectionColumns[sectionName].Set(row, SerializeForRow(sectionName, sectionSettings));
    }

    /// <summary>
    /// The JSON a section's column stores: the section as serialized, less the properties no column
    /// of this section carries.
    /// </summary>
    private static string SerializeForRow(string sectionName, object sectionSettings)
    {
        var omitted = UISettingsSections.Find(sectionName)?.OmittedProperties ?? [];

        if (omitted.Count == 0)
        {
            return JsonSerializer.Serialize(sectionSettings, JsonOptions);
        }

        var node = JsonSerializer.SerializeToNode(sectionSettings, JsonOptions)!.AsObject();

        foreach (var property in omitted)
        {
            node.Remove(property);
        }

        return node.ToJsonString();
    }
}
