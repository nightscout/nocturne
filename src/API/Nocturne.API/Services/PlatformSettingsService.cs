using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services;

/// <param name="Name">The key the field is stored and saved under.</param>
/// <param name="Label">The name people see for the field.</param>
/// <param name="Required">Whether the category works only with this field set.</param>
/// <param name="Plain">
/// The field holds no secret: a summary returns its value, and saving it blank clears it. A field
/// not marked is a secret: a summary only names it, and saving it blank keeps the stored value.
/// </param>
/// <param name="Value">
/// In a summary, a plain field's stored value, or the default in force while none is stored. Always
/// null for a secret.
/// </param>
public record FieldDefinition(string Name, string Label, bool Required, bool Plain = false, string? Value = null);

public class PlatformSettingsSummary
{
    public string Category { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public List<string> ConfiguredFields { get; init; } = [];
    public List<FieldDefinition> Fields { get; init; } = [];
}

public class PlatformCredentials
{
    public string Category { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public Dictionary<string, string> Fields { get; init; } = new();
}

public class PlatformSettingsService
{
    /// <summary>Saves of one category run one at a time, so each merges over the fields the one before it stored.</summary>
    private const int SaveLockClass = 0x4E50_5345;

    private readonly INocturneDbContextFactory _contexts;
    private readonly ISecretEncryptionService _encryption;
    private readonly IOptions<BaseDomainOptions> _baseDomain;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Per-category field definitions.
    /// </summary>
    private static readonly Dictionary<string, List<FieldDefinition>> CategorySchemas = new()
    {
        [GoogleHealthPlatformSettings.Category] =
        [
            new("clientId", "Client ID", true, Plain: true),
            new("clientSecret", "Client secret", true),
            new("redirectUri", "Callback URL", true, Plain: true),
        ],
        ["discord"] =
        [
            new("botToken", "Bot Token", true),
            new("publicKey", "Public Key", true, Plain: true),
            new("applicationId", "Application ID", true, Plain: true),
            // Optional: only needed for the in-app "Link my Discord account"
            // OAuth2 flow. The bot itself works without it (users link via
            // the /connect command). Application ID doubles as the client ID.
            new("clientSecret", "Client Secret", false),
        ],
        ["slack"] =
        [
            new("botToken", "Bot Token", true),
            new("signingSecret", "Signing Secret", true),
        ],
        ["telegram"] =
        [
            new("botToken", "Bot Token", true),
            // Must match the secret_token passed to Telegram's setWebhook.
            new("webhookSecretToken", "Webhook Secret Token", true),
        ],
        ["whatsapp"] =
        [
            new("accessToken", "Access Token", true),
            new("appSecret", "App Secret", true),
            new("phoneNumberId", "Phone Number ID", true, Plain: true),
            new("verifyToken", "Verify Token", true),
            // The approved utility template alerts are sent as outside the 24-hour customer service
            // window. Without one, such alerts are recorded failed.
            new("alertTemplateName", "Alert Template Name", false, Plain: true),
            new("alertTemplateLanguage", "Alert Template Language", false, Plain: true),
        ],
        ["resend"] =
        [
            new("apiKey", "API Key", true),
            new("fromAddress", "From Address", true, Plain: true),
            new("fromName", "From Name", false, Plain: true),
            new("webhookSecret", "Webhook Secret", false),
        ],
    };

    /// <summary>Formats a field's value must match when one is supplied, with the message shown otherwise.</summary>
    private static readonly Dictionary<(string Category, string Field), (Regex Pattern, string Message)> FieldFormats = new()
    {
        // Telegram's setWebhook accepts only this alphabet and length for secret_token.
        [("telegram", "webhookSecretToken")] = (
            new Regex("^[A-Za-z0-9_-]{1,256}$", RegexOptions.CultureInvariant),
            "Webhook Secret Token must be 1-256 characters of letters, digits, '_' or '-'"),
        // WhatsApp Manager allows only these characters in a template name.
        [("whatsapp", "alertTemplateName")] = (
            new Regex("^[a-z0-9_]{1,512}$", RegexOptions.CultureInvariant),
            "Alert Template Name must be lowercase letters, digits or '_', as in WhatsApp Manager"),
        [("whatsapp", "alertTemplateLanguage")] = (
            new Regex("^[a-z]{2,3}(_[A-Z]{2})?$", RegexOptions.CultureInvariant),
            "Alert Template Language must be a WhatsApp language code, such as en or en_US"),
    };

    public PlatformSettingsService(INocturneDbContextFactory contexts, ISecretEncryptionService encryption, IOptions<BaseDomainOptions> baseDomain)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _encryption = encryption;
        _baseDomain = baseDomain;
    }

    public static IReadOnlyDictionary<string, List<FieldDefinition>> GetSchemas() => CategorySchemas;

    public static bool IsValidCategory(string category) => CategorySchemas.ContainsKey(category);

    /// <summary>Errors for supplied values that do not match their field's format; blank values are skipped.</summary>
    public static Dictionary<string, string> ValidateFormats(string category, IReadOnlyDictionary<string, string> fields)
    {
        var errors = new Dictionary<string, string>();
        foreach (var (key, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (FieldFormats.TryGetValue((category, key), out var format) && !format.Pattern.IsMatch(value))
                errors[key] = format.Message;
        }
        if (category == GoogleHealthPlatformSettings.Category)
        {
            if (fields.TryGetValue("clientId", out var clientId) && !string.IsNullOrWhiteSpace(clientId) &&
                !GoogleHealthPlatformOptions.IsValidClientId(clientId))
                errors["clientId"] = "invalid_client_id";
            if (fields.TryGetValue("redirectUri", out var redirectUri) && !string.IsNullOrWhiteSpace(redirectUri) &&
                !GoogleHealthPlatformOptions.IsValidRedirectUri(redirectUri))
                errors["redirectUri"] = "invalid_redirect_uri";
        }
        return errors;
    }

    private List<FieldDefinition> SummaryFields(string category, PlatformSettingsEntity? entity)
    {
        var stored = entity is null ? [] : SecretMap.Parse(entity.EncryptedJson);
        return CategorySchemas[category]
            .Select(field => field.Plain ? field with { Value = PlainValue(category, field.Name, stored) } : field)
            .ToList();
    }

    private string? PlainValue(string category, string field, Dictionary<string, string> stored)
    {
        if (_encryption.TryDecrypt(stored.GetValueOrDefault(field), out var value) && !string.IsNullOrWhiteSpace(value))
            return value;
        return DefaultOf(category, field);
    }

    /// <summary>The value a blank field takes, or null when it has none.</summary>
    private string? DefaultOf(string category, string field) =>
        (category, field) == (GoogleHealthPlatformSettings.Category, "redirectUri") &&
        GoogleHealthPlatformSettings.DefaultRedirectUri(_baseDomain.Value) is { Length: > 0 } callback
            ? callback
            : null;

    private PlatformSettingsSummary Summarize(string category, PlatformSettingsEntity? entity) => new()
    {
        Category = category,
        Enabled = entity?.Enabled ?? false,
        ConfiguredFields = entity?.ConfiguredFields ?? [],
        Fields = SummaryFields(category, entity),
    };

    public async Task<List<PlatformSettingsSummary>> GetAllAsync()
    {
        await using var db = await _contexts.CreateAsync();
        var entities = await db.PlatformSettings.AsNoTracking().ToListAsync();
        return CategorySchemas.Keys
            .Select(category => Summarize(category, entities.FirstOrDefault(e => e.Category == category)))
            .ToList();
    }

    public async Task<PlatformSettingsSummary?> GetAsync(string category)
    {
        await using var db = await _contexts.CreateAsync();
        if (!IsValidCategory(category)) return null;
        var entity = await db.PlatformSettings.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Category == category);
        return Summarize(category, entity);
    }

    /// <summary>Decrypted credentials for one category, or null when absent or encryption is off.</summary>
    public async Task<PlatformCredentials?> GetCredentialsAsync(string category, CancellationToken ct = default)
    {
        if (!_encryption.IsConfigured) return null;
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var entity = await db.PlatformSettings.AsNoTracking().SingleOrDefaultAsync(e => e.Category == category, ct);
        if (entity is null) return null;
        var encrypted = SecretMap.Parse(entity.EncryptedJson);
        return new PlatformCredentials
        {
            Category = category,
            Enabled = entity.Enabled,
            Fields = _encryption.DecryptSecrets(encrypted),
        };
    }

    /// <summary>
    /// Returns all decrypted platform credentials for bot initialization, excluding Google Health and the
    /// switches that keep a row of their own.
    /// Only callable via instance-key auth (server-to-server).
    /// </summary>
    public async Task<List<PlatformCredentials>> GetAllDecryptedAsync()
    {
        await using var db = await _contexts.CreateAsync();
        if (!_encryption.IsConfigured)
            return [];

        var categories = CategorySchemas.Keys.Where(c => c != GoogleHealthPlatformSettings.Category).ToArray();
        var entities = await db.PlatformSettings.AsNoTracking()
            .Where(e => categories.Contains(e.Category))
            .ToListAsync();
        var results = new List<PlatformCredentials>();
        foreach (var entity in entities)
        {
            results.Add(new PlatformCredentials
            {
                Category = entity.Category,
                Enabled = entity.Enabled,
                Fields = _encryption.DecryptSecrets(SecretMap.Parse(entity.EncryptedJson)),
            });
        }
        return results;
    }

    /// <summary>
    /// Saves the supplied fields over the stored ones; a field left out keeps its stored value. What a
    /// blank value does depends on <see cref="FieldDefinition.Plain"/>; a required plain field with no
    /// default cannot be cleared, whether or not the category is enabled.
    /// </summary>
    public async Task<(bool Success, Dictionary<string, string>? Errors)> UpsertAsync(
        string category, bool enabled, Dictionary<string, string> fields)
    {
        if (!IsValidCategory(category))
            return (false, new() { ["category"] = "Unknown category" });

        if (!_encryption.IsConfigured)
            throw new SecretEncryptionNotConfiguredException();

        await using var db = await _contexts.CreateAsync();
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockForTransactionAsync(SaveLockClass, category, token);
                return await SaveOverStoredAsync(db, category, enabled, fields, token);
            });
    }

    private async Task<(bool Success, Dictionary<string, string>? Errors)> SaveOverStoredAsync(
        NocturneDbContext db, string category, bool enabled, Dictionary<string, string> fields, CancellationToken ct)
    {
        var schema = CategorySchemas[category];

        var entity = await db.PlatformSettings
            .FirstOrDefaultAsync(e => e.Category == category, ct);

        var merged = entity is null
            ? new Dictionary<string, string>()
            : _encryption.DecryptSecrets(SecretMap.Parse(entity.EncryptedJson));
        var cleared = new HashSet<string>();
        foreach (var field in schema)
        {
            if (!fields.TryGetValue(field.Name, out var value)) continue;

            if (!string.IsNullOrWhiteSpace(value))
                merged[field.Name] = field.Plain || category == GoogleHealthPlatformSettings.Category ? value.Trim() : value;
            else if (field.Plain)
            {
                merged.Remove(field.Name);
                cleared.Add(field.Name);
            }
        }

        foreach (var field in schema)
        {
            if (string.IsNullOrWhiteSpace(merged.GetValueOrDefault(field.Name)) &&
                DefaultOf(category, field.Name) is { } byDefault)
                merged[field.Name] = byDefault;
        }

        var formatErrors = ValidateFormats(category, merged);
        if (formatErrors.Count > 0)
            return (false, formatErrors);

        var errors = new Dictionary<string, string>();
        foreach (var field in schema.Where(f => f.Required && (enabled || cleared.Contains(f.Name))))
        {
            if (string.IsNullOrWhiteSpace(merged.GetValueOrDefault(field.Name)))
                errors[field.Name] = $"{field.Label} is required";
        }

        if (errors.Count > 0)
            return (false, errors);

        // Encrypt all fields
        var encrypted = _encryption.EncryptSecrets(merged);
        var encryptedJson = JsonSerializer.Serialize(encrypted, JsonOptions);
        var configuredFields = merged
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => kv.Key)
            .ToList();

        if (entity is null)
        {
            entity = new PlatformSettingsEntity
            {
                Category = category,
                Enabled = enabled,
                EncryptedJson = encryptedJson,
                ConfiguredFields = configuredFields,
            };
            db.PlatformSettings.Add(entity);
        }
        else
        {
            entity.Enabled = enabled;
            entity.EncryptedJson = encryptedJson;
            entity.ConfiguredFields = configuredFields;
        }

        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    public async Task<bool> DeleteAsync(string category)
    {
        await using var db = await _contexts.CreateAsync();
        if (!IsValidCategory(category))
            return false;

        var entity = await db.PlatformSettings
            .FirstOrDefaultAsync(e => e.Category == category);

        if (entity is null)
            return false;

        db.PlatformSettings.Remove(entity);
        await db.SaveChangesAsync();
        return true;
    }
}
