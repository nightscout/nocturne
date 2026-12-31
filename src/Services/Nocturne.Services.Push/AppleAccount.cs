using Nocturne.Infrastructure.Apns;

namespace Nocturne.Services.Push;

/// <summary>The key of the app's publisher and the apps that it may be used for, as the operator set them.</summary>
internal sealed class AppleAccount
{
    private readonly HashSet<string> _appIds;

    public AppleAccount(PushOptions options, ILogger<AppleAccount> log)
    {
        _appIds = options.Apple.AppIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim())
            .ToHashSet(StringComparer.Ordinal);
        Key = ReadKey(options.Apple, log);

        if (Key is null)
            log.LogWarning("There is no Apple key to send with, so every push is refused");
        if (_appIds.Count == 0)
            log.LogWarning("No app is allowed (Push:Apple:AppIds), so every push is refused");
        if (Key is not null && _appIds.Count > 0)
            log.LogInformation("Sending with {Key} for {AppIds}", Key, string.Join(", ", _appIds));
    }

    /// <summary>Null when the operator set none, or one that cannot sign.</summary>
    public ApnsKey? Key { get; }

    public bool Allows(string appId) => _appIds.Contains(appId);

    private static ApnsKey? ReadKey(AppleOptions apple, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(apple.TeamId) || string.IsNullOrWhiteSpace(apple.KeyId))
            return null;

        byte[] content;
        if (!string.IsNullOrWhiteSpace(apple.PrivateKeyFile))
        {
            try
            {
                content = File.ReadAllBytes(apple.PrivateKeyFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                log.LogError("The file in Push:Apple:PrivateKeyFile cannot be read ({Error})", e.GetType().Name);
                return null;
            }
        }
        else if (!string.IsNullOrWhiteSpace(apple.PrivateKey))
        {
            content = System.Text.Encoding.UTF8.GetBytes(apple.PrivateKey);
        }
        else
        {
            return null;
        }

        var key = new ApnsKey(apple.TeamId.Trim(), apple.KeyId.Trim(), content);
        if (key.CanSign())
            return key;
        log.LogError("The private key of Apple is not the content of a .p8 file");
        return null;
    }
}
